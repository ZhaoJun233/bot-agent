#!/usr/bin/env python3
"""云端 TTS 旁路服务（替代原来的 Piper 容器）：文本 → 音频，一个 URL 搞定。

为什么要这层：机器人要的是「给一段文本、拿一段音频」的 HTTP 调用，而各家云 TTS 的
proto 各不相同（MiniMax 走 /v1/t2a_v2 且返回 **hex**、OpenAI 系走 /v1/audio/speech
且直接吐二进制）。包一层之后：
  • 机器人/协议端只依赖 /speak?text=…&voice=…&speed=… 这一个稳定契约（老 Piper 那套原样保留）；
  • 换厂商 = 改环境变量，不动机器人一行代码；
  • 同一句话第二次要，直接吃磁盘缓存，不重复花钱、也不重复等。

为什么不用 Piper（本地 ONNX）了：1 核 1G 的机器上，Piper 那 490MB 镜像 + 常驻 200MB 内存
＋ 每句话几百毫秒到几秒的 CPU 推理，性价比远不如云端（音色也更自然）。
本服务常驻内存 ~20MB，且**不加载任何模型**。

契约（与 tools/tts-server.py 的 Piper 版一致，机器人/面板按这个写死）：
  GET /speak?text=…&voice=…&speed=1.0&format=wav   → 音频字节
  GET /health                                       → {"voices":[…],"default":…}
  GET /healthz                                      → 200 OK（给 docker healthcheck）
参数：
  text    要合成的文本（上限 MAX_CHARS，超了回 400 —— 长文本该由机器人拒绝发语音）
  voice   音色；不认得的名字（比如老配置里的 zh_CN-huayan-medium）回落到 DEFAULT_VOICE
  speed   语速倍数，1.0 = 原速（云厂商的取值范围不同，这里会 clamp）
  format  wav（默认，兼容老面板的试听）/ mp3（小）/ pcm（裸流，喂 silk 编码器）/ silk
"""

import binascii
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

# ─────────────────────────── 配置（全部环境变量） ───────────────────────────

PORT = int(os.environ.get("PORT", "5000"))
PROVIDER = os.environ.get("TTS_PROVIDER", "minimax").strip().lower()
DEFAULT_VOICE = os.environ.get("DEFAULT_VOICE", "male-qn-qingse").strip()
MAX_CHARS = int(os.environ.get("MAX_CHARS", "300"))
TIMEOUT = float(os.environ.get("TTS_TIMEOUT", "30"))
MAX_CONCURRENCY = int(os.environ.get("MAX_CONCURRENCY", "2"))
DEFAULT_FORMAT = os.environ.get("DEFAULT_FORMAT", "wav").strip().lower()

CACHE_DIR = os.environ.get("CACHE_DIR", "/cache")
CACHE_MAX_MB = int(os.environ.get("CACHE_MAX_MB", "80"))
CACHE_ENABLED = os.environ.get("CACHE", "1") not in ("0", "false", "no")

# MiniMax（国内站 / 国际站二选一；key 与站点要配对，配错会报 1004/2049）
MINIMAX_KEY = os.environ.get("MINIMAX_API_KEY", "").strip()
MINIMAX_BASE = os.environ.get("MINIMAX_API_BASE", "https://api.minimaxi.com").rstrip("/")
MINIMAX_MODEL = os.environ.get("MINIMAX_MODEL", "speech-2.8-hd").strip()
MINIMAX_GROUP_ID = os.environ.get("MINIMAX_GROUP_ID", "").strip()

# OpenAI 兼容后端（任何 /v1/audio/speech 都能接：OpenAI、SiliconFlow、本地 TTS 网关…）
OPENAI_KEY = os.environ.get("OPENAI_TTS_API_KEY", os.environ.get("OPENAI_API_KEY", "")).strip()
OPENAI_BASE = os.environ.get("OPENAI_TTS_BASE_URL", "https://api.openai.com/v1").rstrip("/")
OPENAI_MODEL = os.environ.get("OPENAI_TTS_MODEL", "gpt-4o-mini-tts").strip()
OPENAI_VOICE = os.environ.get("OPENAI_TTS_VOICE", "alloy").strip()

# silk 编码器（官方通道发语音要 silk；NapCat 那条路不需要，它自己转）
SILK_CMD = os.environ.get("SILK_ENCODER", "silk_v3_encoder")

# 情绪/音调/音量不再使用全局变量（Bug #2 修复：并发请求会互相覆盖全局字典）。
# 现由 do_GET 解析后以局部 voice_opts dict 传入 minimax_audio，彻底隔离。

_SEM = threading.Semaphore(MAX_CONCURRENCY)
_lock = threading.Lock()
_cache_lock = threading.Lock()


class SafeTtsError(RuntimeError):
    """Sanitized local/status-code diagnostic safe to return to callers without leaking raw upstream bodies."""

# 面板里给用户选的中文音色（MiniMax 系统音色；要更多就调 /v1/get_voice）
MINIMAX_VOICES = [
    "male-qn-qingse", "male-qn-jingying", "male-qn-badao", "male-qn-daxuesheng",
    "female-shaonv", "female-yujie", "female-chengshu", "female-tianmei",
    "Chinese (Mandarin)_Reliable_Executive", "Chinese (Mandarin)_News_Anchor",
    "Chinese (Mandarin)_Mature_Woman", "Arrogant_Miss",
]

MIME = {"wav": "audio/wav", "mp3": "audio/mpeg", "pcm": "audio/L16", "silk": "audio/silk"}
EXT = {"wav": ".wav", "mp3": ".mp3", "pcm": ".pcm", "silk": ".silk"}


def log(msg: str) -> None:
    """日志：只打形状与配置状态，绝不打 key。"""
    print(f"[tts] {msg}", flush=True)


# ── 面板写过来的密钥（机器人存自己的库，同时落一份文件给我们读）──
# 为什么不用环境变量：改面板就得重建容器；读文件 + mtime 缓存 = 改完立即生效。
CONF_PATH = os.environ.get("TTS_CONF", "/conf/tts.env")
_conf_cache: tuple[float, dict[str, str]] = (0.0, {})


def conf_values() -> dict[str, str]:
    """读 tts.env（不存在就空），mtime 变了才重读（线程安全原子切换快照）。"""
    global _conf_cache
    with _lock:
        cached_mtime, cached_values = _conf_cache
        try:
            st = os.stat(CONF_PATH)
            if st.st_mtime == cached_mtime:
                return cached_values
            values: dict[str, str] = {}
            with open(CONF_PATH, encoding="utf-8") as fh:
                for line in fh:
                    line = line.strip()
                    if not line or line.startswith("#") or "=" not in line:
                        continue
                    k, v = line.split("=", 1)
                    values[k.strip()] = v.strip()
            _conf_cache = (st.st_mtime, values)
            if values:
                log(f"读到了面板写来的 TTS 配置（{len(values)} 项，{CONF_PATH}）")
            return values
        except FileNotFoundError:
            _conf_cache = (0.0, {})
            return {}
        except Exception as exc:
            log(f"读 {CONF_PATH} 失败（忽略，继续用环境变量）：{type(exc).__name__}")
            return cached_values


def conf(name: str, snapshot: dict[str, str] | None = None) -> str:
    """面板写来的单项配置（空字符串不算，回落容器环境变量）。"""
    src = conf_values() if snapshot is None else snapshot
    return (src.get(name) or "").strip()


def provider(snapshot: dict[str, str] | None = None) -> str:
    return (conf("TTS_PROVIDER", snapshot) or PROVIDER).strip().lower()


def minimax_base(snapshot: dict[str, str] | None = None) -> str:
    return (conf("MINIMAX_API_BASE", snapshot) or MINIMAX_BASE).rstrip("/")


def minimax_model(snapshot: dict[str, str] | None = None) -> str:
    return conf("MINIMAX_MODEL", snapshot) or MINIMAX_MODEL


def openai_base(snapshot: dict[str, str] | None = None) -> str:
    return (conf("OPENAI_TTS_BASE_URL", snapshot) or OPENAI_BASE).rstrip("/")


def openai_model(snapshot: dict[str, str] | None = None) -> str:
    return conf("OPENAI_TTS_MODEL", snapshot) or OPENAI_MODEL or "gpt-4o-mini-tts"


def api_key(for_provider: str | None = None, snapshot: dict[str, str] | None = None) -> str:
    """按当前 provider 选择密钥（面板写来的优先，否则回落对应环境变量）。"""
    active = (for_provider or provider(snapshot)).strip().lower()
    if active == "openai":
        return conf("OPENAI_TTS_API_KEY", snapshot) or conf("OPENAI_API_KEY", snapshot) or OPENAI_KEY
    return conf("MINIMAX_API_KEY", snapshot) or MINIMAX_KEY


def mask(secret: str) -> str:
    return "(未配置)" if not secret else secret[:3] + "***" + secret[-2:] if len(secret) > 8 else "***"


# ─────────────────────────── 缓存 ───────────────────────────


def cache_path(key: str, fmt: str):
    os.makedirs(CACHE_DIR, exist_ok=True)
    return os.path.join(CACHE_DIR, key + EXT.get(fmt, ".bin"))


def cache_get(key: str, fmt: str):
    if not CACHE_ENABLED:
        return None
    try:
        path = cache_path(key, fmt)
        with open(path, "rb") as fh:
            data = fh.read()
        if not data:
            return None
        try:
            os.utime(path, None)  # 摸一下，LRU 用访问时间
        except OSError:
            pass
        return data
    except OSError:
        return None


def cache_put(key: str, fmt: str, data: bytes) -> None:
    if not CACHE_ENABLED or not data:
        return
    fd = -1
    tmp: str | None = None
    try:
        path = cache_path(key, fmt)
        fd, tmp = tempfile.mkstemp(prefix=".tts_", suffix=".tmp", dir=CACHE_DIR)
        f = os.fdopen(fd, "wb")
        fd = -1
        with f:
            f.write(data)
        os.replace(tmp, path)
        tmp = None
        with _cache_lock:
            prune()
    except OSError as exc:
        log(f"缓存写入失败（已忽略，仍返回音频）：{type(exc).__name__}")
    finally:
        if fd >= 0:
            try:
                os.close(fd)
            except OSError:
                pass
        if tmp is not None:
            try:
                os.unlink(tmp)
            except OSError:
                pass


def prune() -> None:
    """容量超过 CACHE_MAX_MB 就按访问时间删最老的（绝不删除活跃中的 .tmp 写入文件）。"""
    try:
        files = []
        total = 0
        now = time.time()
        for name in os.listdir(CACHE_DIR):
            p = os.path.join(CACHE_DIR, name)
            if not os.path.isfile(p):
                continue
            try:
                st = os.stat(p)
            except OSError:
                continue
            if name.endswith(".tmp"):
                # 跳过正在写入的活跃临时文件；仅清理超过 10 分钟的孤立残留
                if now - st.st_mtime > 600:
                    try:
                        os.remove(p)
                    except OSError:
                        pass
                continue
            files.append((st.st_atime, st.st_size, p))
            total += st.st_size
        limit = CACHE_MAX_MB * 1024 * 1024
        if total <= limit:
            return
        files.sort()
        for _, size, p in files:
            if total <= limit * 0.8:
                break
            try:
                os.remove(p)
                total -= size
            except OSError:
                pass
    except Exception as exc:  # 缓存清理永远不该让请求失败
        log(f"缓存清理失败（忽略）：{type(exc).__name__}")


# ─────────────────────────── 云端后端 ───────────────────────────


def http_json(url: str, payload: dict, headers: dict, timeout: float) -> dict:
    body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(url, data=body, headers=headers, method="POST")
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8", "replace"))


def http_bytes(url: str, payload: dict, headers: dict, timeout: float) -> bytes:
    body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(url, data=body, headers=headers, method="POST")
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.read()


def minimax_audio(text: str, voice: str, speed: float, fmt: str,
                  voice_opts: dict | None = None,
                  snapshot: dict[str, str] | None = None) -> bytes:
    """MiniMax T2A v2：返回的音频在 data.audio 里，是 **hex**（不是 base64）。

    voice_opts 由调用方（do_GET）以局部变量形式传入，不再读全局状态，
    彻底消除多线程并发时的参数串音问题（Bug #2 修复）。
    """
    key = api_key("minimax", snapshot)
    if not key:
        raise SafeTtsError("云端 TTS 还没配密钥：面板「语音消息」卡片里填一个（或给容器 MINIMAX_API_KEY）")

    vo = voice_opts or {}
    # silk 要的是 16k 单声道 PCM，直接让云端吐 pcm，省掉一次重采样
    want = {"silk": "pcm", "wav": "wav", "mp3": "mp3", "pcm": "pcm"}[fmt]
    payload = {
        "model": minimax_model(snapshot),
        "text": text,
        "stream": False,
        "output_format": "hex",
        "voice_setting": {
            "voice_id": voice,
            "speed": round(max(0.5, min(2.0, speed)), 2),
            "vol": round(float(vo.get("vol", 1.0)), 2),
            "pitch": int(vo.get("pitch", 0)),
            **({"emotion": vo["emotion"]} if vo.get("emotion") else {}),
        },
        "audio_setting": {
            "format": want,
            "sample_rate": 16000 if want in ("wav", "pcm") else 32000,
            "bitrate": 128000,
            "channel": 1,
        },
    }
    url = f"{minimax_base(snapshot)}/v1/t2a_v2"
    if MINIMAX_GROUP_ID:
        url += "?GroupId=" + urllib.parse.quote(MINIMAX_GROUP_ID)

    data = http_json(url, payload, {
        "Authorization": "Bearer " + key,
        "Content-Type": "application/json",
    }, TIMEOUT)

    base = (data or {}).get("base_resp") or {}
    status_code = base.get("status_code")
    if status_code not in (0, None):
        code_text = str(status_code) if isinstance(status_code, int) else "unknown"
        raise SafeTtsError(f"MiniMax 报错 status_code={code_text}")

    node = (data or {}).get("data") or {}
    audio_hex = node.get("audio")
    if not audio_hex:
        raise SafeTtsError("MiniMax 没返回音频（data.audio 为空）")
    return binascii.unhexlify(audio_hex)


def openai_audio(text: str, voice: str, speed: float, fmt: str,
                 snapshot: dict[str, str] | None = None) -> bytes:
    """OpenAI 兼容 /v1/audio/speech：直接返回二进制音频。"""
    key = api_key("openai", snapshot)
    if not key:
        raise SafeTtsError("云端 TTS 还没配密钥：面板「语音消息」卡片里填一个（或给容器 OPENAI_TTS_API_KEY）")
    want = {"silk": "pcm", "wav": "wav", "mp3": "mp3", "pcm": "pcm"}[fmt]
    payload = {
        "model": openai_model(snapshot),
        "input": text,
        "voice": voice or OPENAI_VOICE,
        "response_format": want,
        "speed": round(max(0.25, min(4.0, speed)), 2),
    }
    return http_bytes(f"{openai_base(snapshot)}/audio/speech", payload, {
        "Authorization": "Bearer " + key,
        "Content-Type": "application/json",
        "Accept": "application/octet-stream",
    }, TIMEOUT)


def synth_raw(text: str, voice: str, speed: float, fmt: str,
              voice_opts: dict | None = None,
              snapshot: dict[str, str] | None = None) -> bytes:
    if provider(snapshot) == "openai":
        return openai_audio(text, voice, speed, fmt, snapshot)
    return minimax_audio(text, voice, speed, fmt, voice_opts, snapshot)


def _close_fd(fd: int) -> None:
    if fd >= 0:
        try:
            os.close(fd)
        except OSError:
            pass


def to_silk(pcm: bytes) -> bytes:
    """PCM(16k/mono/s16le) → 腾讯 SILK v3（严格关闭并清理所有 mkstemp fd 与临时文件）。"""
    exe = shutil.which(SILK_CMD)
    if exe:
        fd_pcm = -1
        fd_dst = -1
        src: str | None = None
        dst: str | None = None
        try:
            fd_pcm, src = tempfile.mkstemp(suffix=".pcm", prefix="_tts_")
            fd_dst, dst = tempfile.mkstemp(suffix=".silk", prefix="_tts_")
            _close_fd(fd_dst)
            fd_dst = -1
            f = os.fdopen(fd_pcm, "wb")
            fd_pcm = -1
            with f:
                f.write(pcm)
            proc = subprocess.run([exe, src, dst, "-tencent", "-rate", "16000"],
                                  capture_output=True, timeout=60)
            if proc.returncode != 0 or not os.path.exists(dst):
                raise SafeTtsError(f"silk 编码失败 exit_code={proc.returncode}")
            with open(dst, "rb") as fh:
                return fh.read()
        finally:
            _close_fd(fd_pcm)
            _close_fd(fd_dst)
            for p in (src, dst):
                if p:
                    try:
                        os.unlink(p)
                    except OSError:
                        pass

    try:
        import pilk  # type: ignore  # 纯 Python SILK v3 编码器（带 C 扩展：装的时候要编译器）
    except ImportError as exc:
        raise SafeTtsError(
            "这台机器上没有 silk 编码器（官方通道发语音才需要它；NapCat 那条路用 mp3/wav 即可）。"
            f"想启用：pip install pilk，或用 SILK_ENCODER 指定 silk_v3_encoder（缺 {SILK_CMD})") from exc

    fd_pcm = -1
    fd_dst = -1
    src = None
    dst = None
    try:
        fd_pcm, src = tempfile.mkstemp(suffix=".pcm", prefix="_tts_")
        fd_dst, dst = tempfile.mkstemp(suffix=".silk", prefix="_tts_")
        _close_fd(fd_dst)
        fd_dst = -1
        f = os.fdopen(fd_pcm, "wb")
        fd_pcm = -1
        with f:
            f.write(pcm)

        def _pilk_call() -> None:
            try:
                pilk.encode(src, dst, pcm_rate=16000, tencent=True)
            except TypeError:
                pilk.encode(src, dst)

        try:
            _pilk_call()
        except Exception as exc:  # noqa: BLE001
            raise SafeTtsError(f"pilk 编码 silk 失败（{type(exc).__name__}）") from exc
        if not os.path.exists(dst):
            raise SafeTtsError("pilk 没有产出 silk 文件")
        with open(dst, "rb") as fh:
            data = fh.read()
        log(f"silk 编码完成（pilk，{len(pcm)} → {len(data)} 字节）")
        return data
    finally:
        _close_fd(fd_pcm)
        _close_fd(fd_dst)
        for p in (src, dst):
            if p:
                try:
                    os.unlink(p)
                except OSError:
                    pass



# ─────────────────────────── HTTP 层 ───────────────────────────


class Handler(BaseHTTPRequestHandler):
    server_version = "botagent-tts/2.0"

    def log_message(self, fmt, *args):  # 默认会打访问日志，噪音太大；只留我们的
        return

    def _send(self, code: int, body: bytes, ctype: str, cache: bool = False) -> None:
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "public, max-age=86400" if cache else "no-store")
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def _json(self, code: int, obj: dict) -> None:
        self._send(code, json.dumps(obj, ensure_ascii=False).encode("utf-8"), "application/json; charset=utf-8")

    def do_HEAD(self):
        self.do_GET()

    def do_GET(self):
        parsed = urllib.parse.urlparse(self.path)
        path = parsed.path.rstrip("/") or "/"
        qs = urllib.parse.parse_qs(parsed.query)

        if path == "/healthz":
            return self._json(200, {"ok": True})
        if path in ("/health", "/voices"):
            return self._json(200, {
                "voices": MINIMAX_VOICES if provider() != "openai" else [OPENAI_VOICE],
                "default": DEFAULT_VOICE,
                "provider": provider(),
                "model": minimax_model() if provider() != "openai" else openai_model(),
                "apiBase": minimax_base() if provider() != "openai" else openai_base(),
                "fromPanel": bool(conf_values()),
                "format": DEFAULT_FORMAT,
                "cache": CACHE_ENABLED,
                "key": mask(api_key()),
                "silk": bool(shutil.which(SILK_CMD)),
            })
        if path != "/speak":
            return self._json(404, {"error": "用法：GET /speak?text=…&voice=…&speed=1.0&format=wav（或 /health）"})

        text = (qs.get("text", [""])[0] or "").strip()
        if not text:
            return self._json(400, {"error": "text 不能为空"})
        if len(text) > MAX_CHARS:
            return self._json(400, {"error": f"文本 {len(text)} 字，超过上限 {MAX_CHARS} 字（长文本不该发语音）"})

        fmt = (qs.get("format", [DEFAULT_FORMAT])[0] or DEFAULT_FORMAT).lower()
        if fmt not in MIME:
            return self._json(400, {"error": f"format 只支持 {'/'.join(MIME)}"})

        voice = (qs.get("voice", [""])[0] or "").strip()
        if not voice or normalize_voice(voice) is None:
            # 老配置里是 Piper 音色名（zh_CN-huayan-medium）——那是本服务的家常便饭，直接回落
            log(f"音色 {voice!r} 不是云端音色 → 用默认 {DEFAULT_VOICE}")
            voice = DEFAULT_VOICE

        try:
            speed = float(qs.get("speed", ["1.0"])[0] or 1.0)
        except ValueError:
            speed = 1.0
        speed = max(0.5, min(2.0, speed))
        # 情绪/音调/音量（面板可配；**不传 = 用云端默认**，与老行为一致）
        emotion = (qs.get("emotion", [""])[0] or "").strip()
        try:
            pitch = int(float(qs.get("pitch", ["0"])[0] or 0))
        except ValueError:
            pitch = 0
        try:
            vol = float(qs.get("vol", ["1.0"])[0] or 1.0)
        except ValueError:
            vol = 1.0
        pitch = max(-12, min(12, pitch))
        vol = max(0.1, min(10.0, vol))
        # Bug #2 修复：不再写全局 VOICE_OPTS，改用请求本地的局部字典，并发安全。
        voice_opts = {"emotion": emotion, "pitch": pitch, "vol": vol}

        # 单次请求只取一份一致的配置快照，避免并发改写 tts.env 时混用旧 provider 与新 key。
        cfg = conf_values()
        cur_provider = provider(cfg)
        cur_model = openai_model(cfg) if cur_provider == "openai" else minimax_model(cfg)
        key = hashlib.sha256(
            f"{cur_provider}|{cur_model}|{voice}|{speed}|{fmt}|{text}"
            f"|emo={emotion}|pi={pitch}|vo={vol}".encode("utf-8")).hexdigest()[:40]

        hit = cache_get(key, fmt)
        if hit is not None:
            log(f"缓存命中（{len(hit)} 字节，{fmt}，{len(text)} 字）")
            return self._send(200, hit, MIME[fmt], cache=True)

        started = time.time()
        try:
            with _SEM:
                raw = synth_raw(text, voice, speed, fmt, voice_opts, cfg)
                if fmt == "silk":
                    raw = to_silk(raw)
        except urllib.error.HTTPError as exc:
            body_len = 0
            try:
                body_len = len(exc.read() or b"")
            except Exception:
                pass
            finally:
                try:
                    exc.close()
                except Exception:
                    pass
            log(f"上游 HTTP {exc.code}（body_bytes={body_len}）")
            return self._json(502, {"error": f"云端 TTS 返回 HTTP {exc.code}"})
        except urllib.error.URLError as exc:
            log(f"上游连不上（{type(exc.reason).__name__}）")
            return self._json(502, {"error": "云端 TTS 连接失败"})
        except SafeTtsError as exc:
            log(f"合成失败：{exc}")
            return self._json(502, {"error": str(exc)})
        except Exception as exc:
            log(f"合成失败（{type(exc).__name__}）")
            return self._json(502, {"error": "云端 TTS 合成失败"})

        if not raw:
            return self._json(502, {"error": "云端返回了空音频"})

        cache_put(key, fmt, raw)
        log(f"合成完成 {len(raw)} 字节 / {fmt} / {len(text)} 字 / {time.time() - started:.2f}s")
        return self._send(200, raw, MIME[fmt], cache=True)


def normalize_voice(voice: str):
    """云端认识的音色名就原样返回；本地的 Piper 名（zh_CN-…）返回 None（调用方回落默认音色）。"""
    v = voice.strip()
    if not v:
        return None
    if v.lower().startswith(("zh_cn", "zh-cn", "en_us", "en-us")) and "-" in v:
        return None
    if re.fullmatch(r"[A-Za-z0-9_\-\.\(\) ]{2,64}", v):
        return v
    return None


def main() -> None:
    os.makedirs(CACHE_DIR, exist_ok=True)
    log(f"启动：provider={provider()} model={(minimax_model() if provider() != 'openai' else openai_model())} "
        f"voice={DEFAULT_VOICE} key={mask(api_key())} "
        f"format={DEFAULT_FORMAT} 端口={PORT} 缓存={CACHE_DIR}({CACHE_MAX_MB}MB) "
        f"silk编码器={'有' if shutil.which(SILK_CMD) else '无'}")
    if provider() == "openai" and not api_key("openai"):
        log("警告：TTS_PROVIDER=openai 但 OPENAI_TTS_API_KEY 没配，/speak 会失败")
    if provider() != "openai" and not api_key("minimax"):
        log("警告：还没配 TTS 密钥，/speak 会失败（面板「语音消息」里填，或给容器 MINIMAX_API_KEY）")
    ThreadingHTTPServer(("0.0.0.0", PORT), Handler).serve_forever()


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        sys.exit(0)
