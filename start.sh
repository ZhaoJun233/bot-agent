#!/bin/sh
# Universal trampoline for standard Linux (Ubuntu, Debian, CentOS, etc.) and Termux
if [ -z "$BASH_VERSION" ]; then
    if command -v bash >/dev/null 2>&1; then
        exec bash "$0" "$@"
    else
        echo "Error: bash is required." >&2
        exit 1
    fi
fi
set -euo pipefail
umask 077

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PID_FILE="$DIR/runtime/bot-agent.pid"
LOG_DIR="$DIR/runtime/logs"
STARTUP_ERRORS="$LOG_DIR/botagent-startup.stderr"
ENV_FILE="$DIR/.env"

mkdir -p "$DIR/runtime" "$LOG_DIR"

# 检查是否已在运行
if [ -f "$PID_FILE" ]; then
    PID=$(cat "$PID_FILE" 2>/dev/null || true)
    if [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null; then
        echo "Bot Agent 已在运行中 (PID: $PID)"
        exit 0
    else
        rm -f "$PID_FILE"
    fi
fi

# 检查并载入 .env 文件
if [ -f "$ENV_FILE" ]; then
    echo "载入配置文件: $ENV_FILE"
    while IFS= read -r line || [ -n "$line" ]; do
        [[ "$line" =~ ^[[:space:]]*# ]] && continue
        [[ "$line" =~ ^[[:space:]]*$ ]] && continue
        if [[ "$line" =~ ^([A-Za-z_][A-Za-z0-9_]*)=(.*)$ ]]; then
            key="${BASH_REMATCH[1]}"
            val="${BASH_REMATCH[2]}"
            # 去除两端引号
            if [[ "$val" =~ ^\"(.*)\"$ ]]; then
                val="${BASH_REMATCH[1]}"
            elif [[ "$val" =~ ^\'(.*)\'$ ]]; then
                val="${BASH_REMATCH[1]}"
            fi
            export "$key"="$val"
        fi
    done < "$ENV_FILE"
else
    echo "[*] 未找到 .env 文件，正在从 .env.example 复制..."
    cp "$DIR/.env.example" "$ENV_FILE"
    echo "[!] 请先编辑 $ENV_FILE 填入必要参数（如 BOTAGENT_API_KEY）后重新启动。"
    exit 1
fi

export BOTAGENT_DATA_DIR="${BOTAGENT_DATA_DIR:-$DIR/runtime}"
export BOTAGENT_QQ_ONEBOT_PROTOCOL="${BOTAGENT_QQ_ONEBOT_PROTOCOL:-ForwardWebSocket}"
export BOTAGENT_QQ_ONEBOT_URL="${BOTAGENT_QQ_ONEBOT_URL:-ws://127.0.0.1:3001}"
port="${BOTAGENT_HEALTH_PORT:-${HEALTH_PORT:-18245}}"
LOG_FILE="$BOTAGENT_DATA_DIR/logs/botagent.log"

if [[ "${BOTAGENT_API_KEY:-}" == sk-xxxxxxxxxxxxxxxxxxxxxxxx ]]; then
    echo "[!] 请替换 $ENV_FILE 中的 BOTAGENT_API_KEY 示例值。" >&2
    exit 1
fi

# 自动检测与适配运行环境（标准 Linux / Termux）
IS_TERMUX=false
if [ -n "${TERMUX_VERSION:-}" ] || [ -d "/data/data/com.termux/files" ]; then
    IS_TERMUX=true
fi

if [ "$IS_TERMUX" = true ]; then
    export PREFIX="${PREFIX:-/data/data/com.termux/files/usr}"
    [ -d "$PREFIX/lib/dotnet" ] && export DOTNET_ROOT="$PREFIX/lib/dotnet"
    export LD_LIBRARY_PATH="$PREFIX/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
    # 针对 Android Bionic 环境补充原生 SQLite 符号链接
    if [ ! -f "$PREFIX/lib/libe_sqlite3.so" ] && [ -f "$PREFIX/lib/libsqlite3.so" ]; then
        ln -sf "$PREFIX/lib/libsqlite3.so" "$PREFIX/lib/libe_sqlite3.so" 2>/dev/null || true
    fi
else
    # 标准 Linux 发行版（Ubuntu, Debian, Fedora, Arch 等）
    if [ -z "${DOTNET_ROOT:-}" ]; then
        if [ -d "/usr/share/dotnet" ]; then
            export DOTNET_ROOT="/usr/share/dotnet"
        elif [ -d "/usr/lib/dotnet" ]; then
            export DOTNET_ROOT="/usr/lib/dotnet"
        fi
    fi
fi

if ! command -v dotnet >/dev/null 2>&1; then
    if [ -n "${DOTNET_ROOT:-}" ] && [ -x "$DOTNET_ROOT/dotnet" ]; then
        export PATH="$DOTNET_ROOT:$PATH"
    else
        echo "[!] 错误: 未检测到 dotnet 命令，请确保已安装 .NET 10.0 SDK 并加入 PATH。"
        echo "例如在 Ubuntu/Debian 上执行: sudo apt update && sudo apt install -y dotnet-sdk-10.0"
        exit 1
    fi
fi

PROJECT_FILE="$DIR/src/BotAgent.Headless/BotAgent.Headless.csproj"
DLL_FILE="$DIR/src/BotAgent.Headless/bin/Release/net10.0/BotAgent.Headless.dll"

# 如果产物不存在，先编译
if [ ! -f "$DLL_FILE" ]; then
    echo "首次运行，正在编译源码 (Release)..."
    dotnet build "$PROJECT_FILE" -c Release
fi

# 运行模式选择（直接从源码项目运行）
if [ "${1:-}" = "--foreground" ] || [ "${1:-}" = "-f" ]; then
    echo "正在以前台模式从源码运行 Bot Agent..."
    echo $$ > "$PID_FILE"
    trap 'rm -f "$PID_FILE"' EXIT INT TERM
    exec dotnet exec "$DLL_FILE"
fi

echo "正在以后台模式从源码运行 Bot Agent..."
# The host rotates the active log itself. A second writer would keep the renamed inode open.
nohup dotnet exec "$DLL_FILE" < /dev/null > /dev/null 2> "$STARTUP_ERRORS" &
BOT_PID=$!
disown "$BOT_PID" 2>/dev/null || true
echo $BOT_PID > "$PID_FILE"

echo "正在启动服务，请稍候..."
STARTED=false
for i in $(seq 1 20); do
    if ! kill -0 $BOT_PID 2>/dev/null; then
        break
    fi
    if [[ "$port" == 0 ]]; then break; fi
    if curl -s -m 1 "http://127.0.0.1:$port/healthz" 2>/dev/null | grep -q '"status":"ok"'; then
        STARTED=true
        break
    fi
    sleep 1
done

if [ "$STARTED" = true ]; then
    echo "[+] Bot Agent 启动成功 (PID: $BOT_PID)"
    echo "    健康检查: http://127.0.0.1:$port/healthz"
    echo "    运行日志: $LOG_FILE"
    echo "使用 './status.sh' 查看状态，'./stop.sh' 停止服务。"
else
    if kill -0 $BOT_PID 2>/dev/null; then
        echo "[!] 进程已启动 (PID: $BOT_PID)，正在后台初始化中..."
        echo "请稍后运行 './status.sh' 检查状态，或查看日志: $LOG_FILE"
    else
        echo "[!] Bot Agent 启动失败。启动诊断：$STARTUP_ERRORS；运行日志：$LOG_FILE。排障前请先过滤并脱敏。" >&2
        rm -f "$PID_FILE"
        exit 1
    fi
fi
