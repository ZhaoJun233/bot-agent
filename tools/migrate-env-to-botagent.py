#!/usr/bin/env python3
"""Deterministic .env migration and DB/log preflight CLI for legacy QQCHAT_* retirement."""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from datetime import datetime, timezone
import json
import os
import re
import stat
import sys
from pathlib import Path
from types import MappingProxyType

# §3.1 Already-existing BOTAGENT_* canonical equivalents (39)
CANONICAL_ALIAS_MAP: MappingProxyType[str, str] = MappingProxyType({
    "QQCHAT_DATA_DIR": "BOTAGENT_DATA_DIR",
    "QQCHAT_LOG_FILE": "BOTAGENT_LOG_FILE",
    "QQCHAT_VERBOSE": "BOTAGENT_VERBOSE",
    "QQCHAT_API_KEY": "BOTAGENT_API_KEY",
    "QQCHAT_BASE_URL": "BOTAGENT_BASE_URL",
    "QQCHAT_MODEL": "BOTAGENT_MODEL",
    "QQCHAT_MODEL_TIMEOUT_SECONDS": "BOTAGENT_MODEL_TIMEOUT_SECONDS",
    "QQCHAT_FAST_MODEL": "BOTAGENT_FAST_MODEL",
    "QQCHAT_FAST_REPLY": "BOTAGENT_FAST_REPLY",
    "QQCHAT_ALLOW_PRIVATE_IMAGE_HOSTS": "BOTAGENT_ALLOW_PRIVATE_IMAGE_HOSTS",
    "QQCHAT_HEALTH_PORT": "BOTAGENT_HEALTH_PORT",
    "QQCHAT_HEALTH_BIND": "BOTAGENT_HEALTH_BIND",
    "QQCHAT_PANEL_TOKEN": "BOTAGENT_PANEL_TOKEN",
    "QQCHAT_AGENT_TOKEN": "BOTAGENT_AGENT_TOKEN",
    "QQCHAT_AGENT_SERVER_KEY": "BOTAGENT_AGENT_SERVER_KEY",
    "QQCHAT_ONEBOT_PROTOCOL": "BOTAGENT_QQ_ONEBOT_PROTOCOL",
    "QQCHAT_ONEBOT_URL": "BOTAGENT_QQ_ONEBOT_URL",
    "QQCHAT_ONEBOT_TOKEN": "BOTAGENT_QQ_ONEBOT_TOKEN",
    "QQCHAT_UIN": "BOTAGENT_QQ_UIN",
    "QQCHAT_NAPCAT_WEBUI_URL": "BOTAGENT_NAPCAT_WEBUI_URL",
    "QQCHAT_NAPCAT_WEBUI_TOKEN": "BOTAGENT_NAPCAT_WEBUI_TOKEN",
    "QQCHAT_OFFICIAL": "BOTAGENT_OFFICIAL",
    "QQCHAT_OFFICIAL_APP_SECRET": "BOTAGENT_OFFICIAL_APP_SECRET",
    "QQCHAT_FEISHU": "BOTAGENT_FEISHU",
    "QQCHAT_FEISHU_APP_ID": "BOTAGENT_FEISHU_APP_ID",
    "QQCHAT_FEISHU_APP_SECRET": "BOTAGENT_FEISHU_APP_SECRET",
    "QQCHAT_FEISHU_ENCRYPT_KEY": "BOTAGENT_FEISHU_ENCRYPT_KEY",
    "QQCHAT_FEISHU_VERIFICATION_TOKEN": "BOTAGENT_FEISHU_VERIFICATION_TOKEN",
    "QQCHAT_FEISHU_WHITELIST": "BOTAGENT_FEISHU_WHITELIST",
    "QQCHAT_FEISHU_API_BASE": "BOTAGENT_FEISHU_API_BASE",
    "QQCHAT_VOICE_EMOTION": "BOTAGENT_VOICE_EMOTION",
    "QQCHAT_PLUGIN_CATALOG_URL": "BOTAGENT_PLUGIN_CATALOG_URL",
    "QQCHAT_PYTHON_EXECUTABLE": "BOTAGENT_PYTHON_EXECUTABLE",
    "QQCHAT_EXECUTION_NODES_ENABLED": "BOTAGENT_EXECUTION_NODES_ENABLED",
    "QQCHAT_EXECUTION_NODE_SERVER_PIN": "BOTAGENT_EXECUTION_NODE_SERVER_PIN",
    "QQCHAT_ZBA_TOKEN": "BOTAGENT_ZBA_TOKEN",
    "QQCHAT_ZBA_READ_TOKEN": "BOTAGENT_ZBA_READ_TOKEN",
    "QQCHAT_ZBA_ALLOW_LOOPBACK": "BOTAGENT_ZBA_ALLOW_LOOPBACK",
    "QQCHAT_ZBA_URL": "BOTAGENT_ZBA_URL",
})

# §3.2 Retired duplicate aliases merged into canonical keys (2)
DUPLICATE_ALIAS_MAP: MappingProxyType[str, str] = MappingProxyType({
    "QQCHAT_ONEBOT_ADDRESS": "BOTAGENT_QQ_ONEBOT_URL",
    "QQCHAT_QUICK_LOGIN_UIN": "BOTAGENT_QQ_UIN",
})

# §3.3 Newly added canonical BOTAGENT_* keys (108 across 10 domains: 4+3+28+7+8+14+7+10+7+20)
_NEW_CANONICAL_SUFFIXES: tuple[str, ...] = (
    # 1. Panel & deploy (4)
    "PANEL_PASSWORD",
    "PANEL_DEPLOY",
    "PANEL_DEPLOY_URL",
    "LOCAL_CHANNEL_IDS",
    # 2. Health report (3)
    "HEALTH_REPORT",
    "HEALTH_REPORT_TIME",
    "HEALTH_REPORT_TO",
    # 3. Model sampling & behavior core (28)
    "PERSONA",
    "AI_MODE",
    "MAX_TOKENS",
    "MAX_CONTEXT",
    "MAX_MESSAGES",
    "CONCURRENCY",
    "WHITELIST",
    "WHITELIST_GROUPS",
    "WHITELIST_PRIVATES",
    "GROUP_INTERJECTION_PROBABILITY",
    "GROUP_INTERJECTION_COOLDOWN",
    "GROUP_CONTINUATION_WAIT",
    "PRIVATE_CONTINUATION_WAIT",
    "SUITABILITY_THRESHOLD",
    "ADAPTIVE_SAMPLING",
    "RATIONAL_TEMP",
    "RATIONAL_TOP_P",
    "EMOTIONAL_TEMP",
    "EMOTIONAL_TOP_P",
    "DEFAULT_TEMP",
    "DEFAULT_TOP_P",
    "QUESTIONS",
    "SPLIT_REPLIES",
    "PROACTIVE",
    "PROACTIVE_QUIET",
    "IGNORE_BRACKETS",
    "FILTER_ACTION_NARRATION",
    "SEGMENT_DELAY_MS",
    # 4. Profile & summary (7)
    "PROFILE_LOOKUP",
    "PROFILE_LINES",
    "PROFILE_CHARS",
    "PROFILE_SUMMARY",
    "PROFILE_SUMMARY_THRESHOLD",
    "PROFILE_SUMMARY_CHARS",
    "PROFILE_SUMMARY_INTERVAL",
    # 5. Stickers / poke / mood (8)
    "STICKERS",
    "STICKER_MAX",
    "STICKER_CANDIDATES",
    "STICKER_CURATE_INTERVAL",
    "STICKER_COOLDOWN",
    "ENABLE_POKE",
    "POKE_COOLDOWN",
    "MOOD_TTL",
    # 6. Music / Netease (14)
    "ENABLE_MUSIC",
    "MUSIC_LISTEN_COOLDOWN",
    "MUSIC_MODEL",
    "MUSIC_SEND_AUDIO",
    "MUSIC_AUDIO_MAX_KB",
    "MUSIC_SOURCES",
    "MUSIC_BITRATE",
    "MUSIC_MAX_MB",
    "MUSIC_ANALYSIS_SECONDS",
    "MUSIC_LIBRARY_MAX",
    "MUSIC_NOTE_TTL_DAYS",
    "MUSIC_KEEP_AUDIO",
    "NETEASE_BASE_URL",
    "NETEASE_COOKIE",
    # 7. Voice TTS (7)
    "ENABLE_VOICE",
    "VOICE",
    "VOICE_SPEED",
    "VOICE_PITCH",
    "VOICE_VOL",
    "VOICE_MAX_CHARS",
    "TTS_URL",
    # 8. ResearchSettings (10, synced across both repos)
    "LINK_PREVIEW",
    "LINK_PREVIEW_TIMEOUT",
    "LINK_PREVIEW_MAX",
    "WEB_SEARCH",
    "SEARCH_USE_MODEL",
    "SEARCH_SOURCES",
    "SEARCH_MAX_RESULTS",
    "SEARCH_COOLDOWN",
    "SEARCH_TIMEOUT",
    "SEARCH_READ_CHARS",
    # 9. QQ Official & Feishu extras (7)
    "OFFICIAL_APP_ID",
    "OFFICIAL_SANDBOX",
    "OFFICIAL_WHITELIST_GROUPS",
    "OFFICIAL_WHITELIST_PRIVATES",
    "OFFICIAL_API_BASE",
    "OFFICIAL_TOKEN_URL",
    "FEISHU_WHITELIST_PRIVATES",
    # 10. Agent & ServerAgent runtime (20)
    "AGENT",
    "AGENT_PREFIX",
    "AGENT_USERS",
    "AGENT_REPLY_CHARS",
    "AGENT_PROGRESS",
    "AGENT_MASK",
    "AGENT_PROMPT",
    "NATURAL_AGENT",
    "MAX_AGENT_STEPS",
    "AGENT_SERVER",
    "AGENT_SERVER_TOOLS",
    "AGENT_SERVER_QQ_ACTIONS",
    "AGENT_SERVER_MODEL",
    "AGENT_SERVER_URL",
    "AGENT_SERVER_WORKDIR",
    "AGENT_SERVER_CONTEXT",
    "AGENT_SERVER_DOCKER",
    "AGENT_SERVER_STEPS",
    "AGENT_SERVER_GATE",
    "AGENT_SERVER_CMD_TIMEOUT",
)

NEW_CANONICAL_MAP: MappingProxyType[str, str] = MappingProxyType(
    {f"QQCHAT_{suffix}": f"BOTAGENT_{suffix}" for suffix in _NEW_CANONICAL_SUFFIXES}
)

# §3.4 Test / probe / tool environment variables (4)
TOOL_ENV_MAP: MappingProxyType[str, str] = MappingProxyType({
    "QQCHAT_BOT_DLL": "BOTAGENT_HEADLESS_DLL",
    "QQCHAT_IT_ONLY": "BOTAGENT_IT_ONLY",
    "QQCHAT_SRC_ROOT": "BOTAGENT_SRC_ROOT",
    "QQCHAT_EVAL_OUTPUT_DIR": "BOTAGENT_EVAL_OUTPUT_DIR",
})

# Combined runtime map: 39 + 2 + 108 = 149 unique runtime variables
RUNTIME_ENV_MAP: MappingProxyType[str, str] = MappingProxyType({
    **CANONICAL_ALIAS_MAP,
    **DUPLICATE_ALIAS_MAP,
    **NEW_CANONICAL_MAP,
})

# All known QQCHAT_* keys (runtime 149 + tool 4 = 153)
LEGACY_ENV_MAP: MappingProxyType[str, str] = MappingProxyType({
    **RUNTIME_ENV_MAP,
    **TOOL_ENV_MAP,
})

# Q8: Dead variables with zero runtime references in src/
DEAD_ENV_VARS: frozenset[str] = frozenset({
    "DISABLE_PANEL_AUTH",
    "QQCHAT_DISABLE_PANEL_AUTH",
    "TLS_CERT",
    "QQCHAT_TLS_CERT",
    "TLS_KEY",
    "QQCHAT_TLS_KEY",
    "AGENT_TARGET",
    "QQCHAT_AGENT_TARGET",
    "QQCHAT_AGENT_HOST",
    "QQCHAT_AGENT_MODEL",
    "QQCHAT_AGENT_TIMEOUT",
    "QQCHAT_AGENT_WORKDIR",
})

# Q8: Ecosystem variables intentionally preserved as-is
PRESERVED_ECOSYSTEM_VARS: frozenset[str] = frozenset({
    "OPENAI_API_KEY",
    "OPENAI_BASE_URL",
    "OPENAI_MODEL",
    "HEALTH_PORT",
})

_ASSIGNMENT_RE = re.compile(
    r"^([ \t]*(?:export[ \t]+)?)([A-Za-z_][A-Za-z0-9_]*)([ \t]*=.*)$"
)


@dataclass(frozen=True)
class _ParsedAssignment:
    line_no: int
    raw_line: str
    eol: str
    prefix: str
    key: str
    rhs_with_eq: str
    normalized_value: str


def _validate_mapping_invariants() -> None:
    assert len(CANONICAL_ALIAS_MAP) == 39
    assert len(DUPLICATE_ALIAS_MAP) == 2
    assert len(NEW_CANONICAL_MAP) == 108
    assert len(RUNTIME_ENV_MAP) == 149
    assert len(TOOL_ENV_MAP) == 4
    assert len(LEGACY_ENV_MAP) == 153


_validate_mapping_invariants()


def resolve_legacy_key(key: str) -> str | None:
    """Resolve a legacy QQCHAT_* key (including *_FILE secret variants) to BOTAGENT_*."""
    key = key.upper()
    if key in LEGACY_ENV_MAP:
        return LEGACY_ENV_MAP[key]
    if key.endswith("_FILE"):
        base = key[:-5]
        if base in LEGACY_ENV_MAP:
            return f"{LEGACY_ENV_MAP[base]}_FILE"
    return None


def _split_line_and_eol(raw_line: str) -> tuple[str, str]:
    if raw_line.endswith("\r\n"):
        return raw_line[:-2], "\r\n"
    if raw_line.endswith("\n"):
        return raw_line[:-1], "\n"
    return raw_line, ""


def _normalize_value_for_compare(rhs_with_eq: str) -> str:
    # Only used in memory for duplicate-alias equality comparison; never written or echoed.
    eq_idx = rhs_with_eq.find("=")
    val = rhs_with_eq[eq_idx + 1 :].strip()
    if len(val) >= 2 and val[0] == val[-1] and val[0] in ("'", '"'):
        return val[1:-1]
    return val


def _next_backup_path(env_path: Path) -> Path:
    stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    candidate = Path(f"{env_path}.bak-{stamp}")
    if not candidate.exists():
        return candidate
    suffix = 1
    while True:
        alt = Path(f"{env_path}.bak-{stamp}-{suffix}")
        if not alt.exists():
            return alt
        suffix += 1


def _write_secure_bytes(path: Path, data: bytes, preserve_mode: int | None) -> None:
    # Restrict POSIX permissions before content hits disk so .env/.bak files are never world-readable.
    flags = os.O_WRONLY | os.O_CREAT | os.O_TRUNC
    if hasattr(os, "O_BINARY"):
        flags |= os.O_BINARY
    fd = os.open(path, flags, 0o600)
    try:
        view = memoryview(data)
        while view:
            written = os.write(fd, view)
            view = view[written:]
    finally:
        os.close(fd)
    if os.name == "posix":
        mode = stat.S_IMODE(preserve_mode) if preserve_mode is not None else 0o600
        # Enforce at most 0600 on secret-bearing files unless caller already restricted tighter.
        target_mode = mode & 0o600 if (mode & 0o600) else 0o600
        os.chmod(path, target_mode)


def _atomic_write_text_preserve_secret_mode(
    env_path: Path, text: str, create_backup: bool
) -> str | None:
    original_bytes = env_path.read_bytes()
    existing_mode: int | None = None
    if os.name == "posix":
        existing_mode = stat.S_IMODE(env_path.stat().st_mode)

    backup_path: str | None = None
    if create_backup:
        bak = _next_backup_path(env_path)
        _write_secure_bytes(bak, original_bytes, existing_mode)
        backup_path = str(bak)

    tmp_path = Path(f"{env_path}.tmp-{os.getpid()}")
    encoded = text.encode("utf-8")
    try:
        _write_secure_bytes(tmp_path, encoded, existing_mode)
        os.replace(tmp_path, env_path)
        if os.name == "posix":
            os.chmod(env_path, 0o600 if existing_mode is None else (existing_mode & 0o600 or 0o600))
    finally:
        if tmp_path.exists():
            try:
                tmp_path.unlink()
            except OSError:
                pass

    return backup_path


def _plan_env_transform(
    raw_text: str,
) -> dict[str, object]:
    lines = raw_text.splitlines(keepends=True)
    parsed_by_line: dict[int, _ParsedAssignment] = {}
    target_sources: dict[str, list[_ParsedAssignment]] = {}
    unknown_legacy_keys: list[dict[str, object]] = []
    dead_var_entries: list[dict[str, object]] = []
    preserved_ecosystem: list[str] = []

    for idx, raw_line in enumerate(lines, start=1):
        body, eol = _split_line_and_eol(raw_line)
        match = _ASSIGNMENT_RE.match(body)
        if not match:
            bare = re.match(r'^\s*(?:export\s+)?(QQCHAT_\w+)\b', body, re.IGNORECASE)
            if bare:
                unknown_legacy_keys.append({'key': bare[1], 'line': idx})
            continue
        prefix, key, rhs_with_eq = match.group(1), match.group(2), match.group(3)
        entry = _ParsedAssignment(
            line_no=idx,
            raw_line=raw_line,
            eol=eol,
            prefix=prefix,
            key=key,
            rhs_with_eq=rhs_with_eq,
            normalized_value=_normalize_value_for_compare(rhs_with_eq),
        )
        parsed_by_line[idx] = entry

        if key in PRESERVED_ECOSYSTEM_VARS and key not in preserved_ecosystem:
            preserved_ecosystem.append(key)

        if key.upper() in DEAD_ENV_VARS:
            dead_var_entries.append({"key": key, "line": idx})
            continue

        mapped = resolve_legacy_key(key)
        if mapped is not None:
            target_sources.setdefault(mapped, []).append(entry)
            continue

        if key.upper().startswith("QQCHAT_"):
            unknown_legacy_keys.append({"key": key, "line": idx})
            continue

        target_sources.setdefault(key, []).append(entry)

    # Detect conflicts & deduplication choices without ever exposing raw values
    conflicts: list[dict[str, object]] = []
    drop_line_numbers: set[int] = {int(item["line"]) for item in dead_var_entries}
    rename_targets_by_line: dict[int, str] = {}
    renamed: list[dict[str, object]] = []
    deduplicated: list[dict[str, object]] = []

    for target, entries in sorted(target_sources.items()):
        if len(entries) == 1:
            e = entries[0]
            if e.key != target:
                rename_targets_by_line[e.line_no] = target
                renamed.append({"oldKey": e.key, "newKey": target, "line": e.line_no})
            continue

        canonical_entries = [e for e in entries if e.key == target]
        legacy_entries = [e for e in entries if e.key != target]

        non_empty_values = {e.normalized_value for e in entries if e.normalized_value != ""}
        distinct_values = {e.normalized_value for e in entries}

        if canonical_entries:
            keeper = canonical_entries[0]
            canonical_val = keeper.normalized_value
            # Allow dropping redundant duplicate/empty legacy lines if canonical already holds the active value
            # (or if all non-empty values are identical).
            can_dedup = True
            for e in entries:
                if e.line_no == keeper.line_no:
                    continue
                if canonical_val != "" and e.normalized_value in (canonical_val, ""):
                    continue
                if len(non_empty_values) <= 1 and (canonical_val != "" or e.normalized_value == ""):
                    continue
                can_dedup = False
                break
            if not can_dedup:
                conflicts.append({
                    "targetKey": target,
                    "keys": [e.key for e in entries],
                    "lines": [e.line_no for e in entries],
                    "reason": "conflicting_values_for_same_canonical_key",
                })
                continue

            for e in entries:
                if e.line_no == keeper.line_no:
                    continue
                drop_line_numbers.add(e.line_no)
                deduplicated.append({
                    "droppedKey": e.key,
                    "keptKey": keeper.key,
                    "line": e.line_no,
                    "keptLine": keeper.line_no,
                })
        else:
            # Multiple legacy keys (e.g. QQCHAT_ONEBOT_URL + QQCHAT_ONEBOT_ADDRESS)
            if len(distinct_values) > 1 and len(non_empty_values) > 1:
                conflicts.append({
                    "targetKey": target,
                    "keys": [e.key for e in legacy_entries],
                    "lines": [e.line_no for e in legacy_entries],
                    "reason": "conflicting_legacy_aliases",
                })
                continue

            keeper = next(
                (e for e in legacy_entries if e.normalized_value != ""),
                legacy_entries[0],
            )
            rename_targets_by_line[keeper.line_no] = target
            renamed.append({"oldKey": keeper.key, "newKey": target, "line": keeper.line_no})
            for e in legacy_entries:
                if e.line_no == keeper.line_no:
                    continue
                drop_line_numbers.add(e.line_no)
                deduplicated.append({
                    "droppedKey": e.key,
                    "keptKey": target,
                    "line": e.line_no,
                    "keptLine": keeper.line_no,
                })

    if conflicts or unknown_legacy_keys:
        return {
            "ok": False,
            "renamed": renamed,
            "removedDeadVars": dead_var_entries,
            "deduplicated": deduplicated,
            "preservedEcosystemVars": preserved_ecosystem,
            "conflicts": conflicts,
            "unknownLegacyKeys": unknown_legacy_keys,
            "newText": raw_text,
            "changed": False,
        }

    out_lines: list[str] = []
    for idx, raw_line in enumerate(lines, start=1):
        if idx in drop_line_numbers:
            continue
        if idx in rename_targets_by_line:
            entry = parsed_by_line[idx]
            new_key = rename_targets_by_line[idx]
            out_lines.append(f"{entry.prefix}{new_key}{entry.rhs_with_eq}{entry.eol}")
        else:
            out_lines.append(raw_line)

    new_text = "".join(out_lines)
    changed = bool(renamed or dead_var_entries or deduplicated) and new_text != raw_text

    # Re-scan post-transform text to guarantee zero active QQCHAT_* keys remain
    remaining_legacy: list[str] = []
    for raw_line in new_text.splitlines():
        match = _ASSIGNMENT_RE.match(raw_line)
        if match and match.group(2).upper().startswith("QQCHAT_"):
            remaining_legacy.append(match.group(2))

    return {
        "ok": len(remaining_legacy) == 0,
        "renamed": renamed,
        "removedDeadVars": dead_var_entries,
        "deduplicated": deduplicated,
        "preservedEcosystemVars": preserved_ecosystem,
        "conflicts": conflicts,
        "unknownLegacyKeys": unknown_legacy_keys,
        "remainingLegacyKeysAfterTransform": remaining_legacy,
        "newText": new_text,
        "changed": changed,
    }


def _collect_preflight(root: Path, data_dir: Path | None) -> dict[str, object]:
    db_dirs_raw = (
        [data_dir / "data", data_dir]
        if data_dir is not None
        else [root / "data" / "data", root / "data"]
    )
    log_dirs_raw = (
        [data_dir / "logs"]
        if data_dir is not None
        else [root / "data" / "logs", root / "logs"]
    )

    seen_db_dirs: list[Path] = []
    for p in db_dirs_raw:
        resolved = p.resolve()
        if resolved not in seen_db_dirs:
            seen_db_dirs.append(resolved)

    seen_log_dirs: list[Path] = []
    for p in log_dirs_raw:
        resolved = p.resolve()
        if resolved not in seen_log_dirs:
            seen_log_dirs.append(resolved)

    db_findings: list[dict[str, object]] = []
    has_orphan_legacy_db = False

    for d in seen_db_dirs:
        if not d.is_dir():
            continue
        legacy_db = d / "qqchat.db"
        canonical_db = d / "botagent.db"
        legacy_exists = legacy_db.is_file()
        canonical_exists = canonical_db.is_file()
        if not legacy_exists and not canonical_exists:
            continue

        wal_exists = (d / "qqchat.db-wal").is_file()
        shm_exists = (d / "qqchat.db-shm").is_file()
        legacy_daily = sorted(p.name for p in d.glob("qqchat_daily_*.db") if p.is_file())

        if legacy_exists and not canonical_exists:
            has_orphan_legacy_db = True
            db_findings.append({
                "directory": str(d),
                "state": "orphan_legacy_db",
                "actionRequired": True,
                "hasLegacyWalOrShm": wal_exists or shm_exists,
                "legacyDailyBackupsCount": len(legacy_daily),
                "remediation": (
                    "Stop BotAgent before modifying SQLite files, create a cold backup, "
                    f"checkpoint/move '{legacy_db}' (plus -wal/-shm if present) to '{canonical_db}', "
                    "and start BotAgent to run Schema v19->v20 migration."
                ),
            })
        elif legacy_exists and canonical_exists:
            db_findings.append({
                "directory": str(d),
                "state": "coexisting_legacy_db",
                "actionRequired": False,
                "legacyDailyBackupsCount": len(legacy_daily),
                "notice": (
                    "Both botagent.db and legacy qqchat.db exist; BotAgent uses botagent.db only. "
                    "Verify qqchat.db is obsolete before archiving."
                ),
            })
        else:
            db_findings.append({
                "directory": str(d),
                "state": "botagent_db_ok",
                "actionRequired": False,
                "legacyDailyBackupsCount": len(legacy_daily),
            })

    log_findings: list[dict[str, object]] = []
    for d in seen_log_dirs:
        if not d.is_dir():
            continue
        legacy_log = d / "qqchat.log"
        canonical_log = d / "botagent.log"
        legacy_archives = sorted(p.name for p in d.glob("qqchat-*.log*") if p.is_file())
        if legacy_log.is_file() or canonical_log.is_file() or legacy_archives:
            log_findings.append({
                "directory": str(d),
                "hasLegacyActiveLog": legacy_log.is_file(),
                "hasCanonicalActiveLog": canonical_log.is_file(),
                "legacyArchivesCount": len(legacy_archives),
                "notice": (
                    "BotAgent writes active logs to botagent.log and rotates botagent-YYYY-MM-DD.log(.gz); "
                    "expired legacy qqchat-*.log* archives are swept automatically."
                    if (legacy_log.is_file() or legacy_archives)
                    else "Canonical logging layout ready."
                ),
            })

    return {
        "hasOrphanLegacyDb": has_orphan_legacy_db,
        "databases": db_findings,
        "logs": log_findings,
    }


def _print_human_report(report: dict[str, object]) -> None:
    print(f"[migrate-env-to-botagent] status={report['status']} mode={report['mode']} env={report['envPath']}")
    if "reason" in report:
        print(f"  reason: {report['reason']}")
    renamed = report.get("renamed", [])
    removed = report.get("removedDeadVars", [])
    dedup = report.get("deduplicated", [])
    preserved = report.get("preservedEcosystemVars", [])
    print(
        f"  summary: renamed={len(renamed)} removed_dead={len(removed)} "
        f"deduplicated={len(dedup)} preserved_ecosystem={len(preserved)}"
    )
    for item in renamed:
        print(f"    rename L{item['line']}: {item['oldKey']} -> {item['newKey']}")
    for item in removed:
        print(f"    [WARN] removed dead var L{item['line']}: {item['key']} (0 references in src/)")
    for item in dedup:
        print(f"    dedup L{item['line']}: dropped {item['droppedKey']} (kept {item['keptKey']} at L{item['keptLine']})")
    for conflict in report.get("conflicts", []):
        print(
            f"    [ERROR] conflict for {conflict['targetKey']}: "
            f"keys={','.join(conflict['keys'])} lines={','.join(map(str, conflict['lines']))}"
        )
    for unknown in report.get("unknownLegacyKeys", []):
        print(f"    [ERROR] unknown QQCHAT_* key L{unknown['line']}: {unknown['key']}")
    if report.get("backupPath"):
        print(f"  backup: {report['backupPath']}")

    preflight = report.get("preflight", {})
    for db in preflight.get("databases", []):
        print(f"  db [{db['state']}]: {db['directory']}")
        if db.get("remediation"):
            print(f"    action required: {db['remediation']}")
        elif db.get("notice"):
            print(f"    note: {db['notice']}")
    for lg in preflight.get("logs", []):
        print(
            f"  logs: {lg['directory']} "
            f"(qqchat.log={lg['hasLegacyActiveLog']}, botagent.log={lg['hasCanonicalActiveLog']}, "
            f"legacy_archives={lg['legacyArchivesCount']})"
        )
        print(f"    note: {lg['notice']}")


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Migrate legacy QQCHAT_* entries in .env to BOTAGENT_* and preflight DB/log files (never echoes secret values)."
    )
    parser.add_argument("--env", type=Path, default=None, help="Path to .env file (default: <root>/.env)")
    parser.add_argument("--root", type=Path, default=None, help="Deployment root directory for DB/log preflight")
    parser.add_argument("--data-dir", type=Path, default=None, help="Explicit data directory override for DB/log preflight")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--dry-run", action="store_true", help="Inspect and report planned changes without modifying files (default)")
    mode.add_argument("--in-place", action="store_true", help="Write backup (.bak-<UTC>) and update .env atomically")
    parser.add_argument("--json", action="store_true", help="Emit JSON output (without secret values)")
    parser.add_argument(
        "--fail-on-orphan-db",
        action="store_true",
        help="Return exit code 3 if data/qqchat.db exists without botagent.db",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_arg_parser().parse_args(argv)
    mode_name = "in-place" if args.in_place else "dry-run"

    if args.env is not None:
        env_path = args.env.resolve()
        root = (args.root or env_path.parent).resolve()
    else:
        root = (args.root or Path.cwd()).resolve()
        env_path = root / ".env"

    preflight = _collect_preflight(root, args.data_dir.resolve() if args.data_dir else None)

    if not env_path.is_file():
        report = {
            "status": "rejected",
            "reason": "env_file_not_found",
            "mode": mode_name,
            "envPath": str(env_path),
            "preflight": preflight,
        }
        if args.json:
            print(json.dumps(report, ensure_ascii=False, indent=2))
        else:
            _print_human_report(report)
        return 2

    raw_text = env_path.read_text(encoding="utf-8-sig")
    plan = _plan_env_transform(raw_text)

    if not plan["ok"]:
        report = {
            "status": "rejected",
            "reason": "conflict_or_unknown_legacy_key",
            "mode": mode_name,
            "envPath": str(env_path),
            "renamed": plan["renamed"],
            "removedDeadVars": plan["removedDeadVars"],
            "deduplicated": plan["deduplicated"],
            "preservedEcosystemVars": plan["preservedEcosystemVars"],
            "conflicts": plan["conflicts"],
            "unknownLegacyKeys": plan["unknownLegacyKeys"],
            "preflight": preflight,
        }
        if args.json:
            print(json.dumps(report, ensure_ascii=False, indent=2))
        else:
            _print_human_report(report)
        return 2

    backup_path: str | None = None
    if not plan["changed"]:
        status = "noop"
    elif args.in_place:
        backup_path = _atomic_write_text_preserve_secret_mode(
            env_path, str(plan["newText"]), create_backup=True
        )
        status = "applied"
    else:
        status = "dry_run"

    report = {
        "status": status,
        "mode": mode_name,
        "envPath": str(env_path),
        "backupPath": backup_path,
        "renamed": plan["renamed"],
        "removedDeadVars": plan["removedDeadVars"],
        "deduplicated": plan["deduplicated"],
        "preservedEcosystemVars": plan["preservedEcosystemVars"],
        "conflicts": [],
        "unknownLegacyKeys": [],
        "preflight": preflight,
    }

    if args.json:
        print(json.dumps(report, ensure_ascii=False, indent=2))
    else:
        _print_human_report(report)

    if args.fail_on_orphan_db and preflight["hasOrphanLegacyDb"]:
        return 3
    return 0


if __name__ == "__main__":
    sys.exit(main())
