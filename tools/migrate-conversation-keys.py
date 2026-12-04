#!/usr/bin/env python3
"""Offline CLI to migrate legacy integer-alias source_key/tenant_id values to native ConversationId keys."""

from __future__ import annotations

import argparse
import hashlib
import json
import sqlite3
import sys
import urllib.parse
from datetime import datetime, timezone
from pathlib import Path

KEY_COLUMNS: tuple[tuple[str, str], ...] = (
    ("conversations", "source_key"),
    ("messages", "source_key"),
    ("agent_tasks", "source_key"),
    ("own_messages_scoped", "conversation_key"),
    ("jargons", "scope"),
    ("episodes", "scope"),
    ("stickers", "scope_tenant_id"),
    ("trace_archive", "tenant_id"),
    ("token_usage", "tenant_id"),
    ("tenant_quotas", "tenant_id"),
)

CONFLICT_CHECK_TABLES: tuple[tuple[str, str], ...] = (
    ("conversations", "source_key"),
    ("messages", "source_key"),
    ("token_usage", "tenant_id"),
    ("tenant_quotas", "tenant_id"),
)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def encode_structured(platform: str, account: str, kind: str, target: str) -> str:
    return (
        f"v=1;platform={urllib.parse.quote(platform, safe='')}"
        f";account={urllib.parse.quote(account, safe='')}"
        f";kind={kind}"
        f";target={urllib.parse.quote(target, safe='')}"
        f";thread="
    )


def encode_official_key(is_group: bool, native_id: str) -> str:
    if any(ch in native_id for ch in (":", ";", " ")):
        return encode_structured("qq.official", "legacy", "group" if is_group else "direct", native_id)
    kind_tag = "group" if is_group else "private"
    return f"official:{kind_tag}:{native_id}"


def load_feishu_rewrites(path: Path) -> dict[str, str]:
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    raw_map = data.get("map")
    if not isinstance(raw_map, dict):
        raise ValueError("feishu map must contain object 'map'")

    rewrites: dict[str, str] = {}
    for encoded, alias in raw_map.items():
        if not isinstance(alias, int) or alias <= 0:
            continue
        try:
            parts = json.loads(encoded)
        except json.JSONDecodeError:
            continue
        if not (isinstance(parts, list) and len(parts) == 5 and parts[0] == "v2" and parts[1] == "feishu"):
            continue
        kind, native_id = parts[3], parts[4]
        if not isinstance(native_id, str) or not native_id:
            continue
        if kind == "group":
            old_key = f"feishu:group:{alias}"
            new_key = encode_structured("feishu", "default", "group", native_id)
        elif kind == "participant":
            old_key = f"feishu:private:{alias}"
            new_key = encode_structured("feishu", "default", "direct", native_id)
        else:
            continue
        if old_key in rewrites and rewrites[old_key] != new_key:
            raise ValueError(f"ambiguous feishu alias mapping for {old_key}")
        rewrites[old_key] = new_key
    return rewrites


def load_official_rewrites(path: Path, app_id_filter: str | None) -> dict[str, str]:
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    raw_map = data.get("map")
    if not isinstance(raw_map, dict):
        raise ValueError("official map must contain object 'map'")

    rewrites: dict[str, str] = {}
    for encoded, alias in raw_map.items():
        if not isinstance(alias, int) or alias <= 0:
            continue
        try:
            parts = json.loads(encoded)
        except json.JSONDecodeError:
            continue
        if not (isinstance(parts, list) and len(parts) in (7, 8) and parts[0] in ("1", "2")):
            continue
        entry_app, kind_str, native_id = parts[1], parts[2], parts[6]
        if app_id_filter and entry_app != app_id_filter:
            continue
        if not isinstance(native_id, str) or not native_id:
            continue
        if kind_str == "Group":
            old_key = f"official:group:{alias}"
            new_key = encode_official_key(True, native_id)
        elif kind_str == "C2cUser":
            old_key = f"official:private:{alias}"
            new_key = encode_official_key(False, native_id)
        else:
            continue
        if old_key in rewrites and rewrites[old_key] != new_key:
            raise ValueError(f"ambiguous official alias mapping for {old_key}")
        rewrites[old_key] = new_key
    return rewrites


def existing_tables(conn: sqlite3.Connection) -> set[str]:
    rows = conn.execute("SELECT name FROM sqlite_master WHERE type='table'").fetchall()
    return {row[0] for row in rows}


def check_integrity(conn: sqlite3.Connection) -> bool:
    row = conn.execute("PRAGMA integrity_check;").fetchone()
    return row is not None and row[0] == "ok"


def detect_conflicts(
    conn: sqlite3.Connection,
    tables: set[str],
    rewrites: dict[str, str],
) -> list[dict[str, str]]:
    if not rewrites:
        return []
    new_keys = set(rewrites.values())
    if len(new_keys) != len(rewrites):
        seen: dict[str, str] = {}
        dups: list[dict[str, str]] = []
        for old_k, new_k in sorted(rewrites.items()):
            if new_k in seen:
                dups.append({"table": "mapping", "oldKey": old_k, "newKey": new_k, "reason": "duplicate_target"})
            seen[new_k] = old_k
        return dups

    conflicts: list[dict[str, str]] = []
    for table, col in CONFLICT_CHECK_TABLES:
        if table not in tables:
            continue
        rows = conn.execute(f"SELECT DISTINCT {col} FROM {table}").fetchall()
        present = {r[0] for r in rows if r[0] is not None}
        for old_k, new_k in sorted(rewrites.items()):
            if old_k in present and new_k in present and old_k != new_k:
                conflicts.append({"table": table, "column": col, "oldKey": old_k, "newKey": new_k})
    return conflicts


def plan_counts(
    conn: sqlite3.Connection,
    tables: set[str],
    rewrites: dict[str, str],
) -> dict[str, int]:
    counts: dict[str, int] = {}
    for table, col in KEY_COLUMNS:
        if table not in tables:
            continue
        matched = 0
        for old_k in rewrites:
            row = conn.execute(f"SELECT COUNT(1) FROM {table} WHERE {col} = ?", (old_k,)).fetchone()
            matched += int(row[0]) if row else 0
        if matched > 0:
            counts[f"{table}.{col}"] = matched
    return counts


def run_migration(args: argparse.Namespace) -> tuple[int, dict[str, object]]:
    db_path = Path(args.db)
    if not db_path.is_file():
        return 2, {"status": "rejected", "reason": "database_not_found"}

    rewrites: dict[str, str] = {}
    if args.feishu_map:
        rewrites.update(load_feishu_rewrites(Path(args.feishu_map)))
    if args.official_map:
        rewrites.update(load_official_rewrites(Path(args.official_map), args.official_app_id))

    before_sha = sha256_file(db_path)
    conn = sqlite3.connect(str(db_path))
    try:
        if not check_integrity(conn):
            return 3, {"status": "rejected", "reason": "integrity_check_failed"}
        tables = existing_tables(conn)
        conflicts = detect_conflicts(conn, tables, rewrites)
        if conflicts:
            return 2, {"status": "conflict", "reason": "target_key_exists", "conflicts": conflicts}

        counts = plan_counts(conn, tables, rewrites)
        if not args.apply or not counts:
            return 0, {
                "status": "dry_run" if not args.apply else "noop",
                "mappingCount": len(rewrites),
                "tableUpdates": counts,
                "sha256Before": before_sha,
                "sha256After": before_sha,
            }

        stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
        backup_path = db_path.with_name(f"{db_path.name}.bak.{stamp}")
        backup_conn = sqlite3.connect(str(backup_path))
        try:
            conn.backup(backup_conn)
        finally:
            backup_conn.close()

        applied: dict[str, int] = {}
        try:
            conn.execute("BEGIN IMMEDIATE;")
            for table, col in KEY_COLUMNS:
                if table not in tables:
                    continue
                total_changed = 0
                for old_k, new_k in rewrites.items():
                    if old_k == new_k:
                        continue
                    cur = conn.execute(f"UPDATE {table} SET {col} = ? WHERE {col} = ?", (new_k, old_k))
                    total_changed += cur.rowcount if cur.rowcount and cur.rowcount > 0 else 0
                if total_changed > 0:
                    applied[f"{table}.{col}"] = total_changed
            conn.commit()
        except Exception:
            conn.rollback()
            raise

        if not check_integrity(conn):
            return 3, {"status": "rejected", "reason": "post_migration_integrity_failed"}
    finally:
        conn.close()

    after_sha = sha256_file(db_path)
    return 0, {
        "status": "applied",
        "backupPath": str(backup_path),
        "mappingCount": len(rewrites),
        "tableUpdates": applied,
        "sha256Before": before_sha,
        "sha256After": after_sha,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Offline SQLite source_key/tenant_id migration tool.")
    parser.add_argument("--db", required=True, help="Path to botagent.db / qqchat.db")
    parser.add_argument("--feishu-map", help="Path to feishu-ids-v2.json")
    parser.add_argument("--official-map", help="Path to official-ids.json")
    parser.add_argument("--official-app-id", help="Optional OfficialAppId filter for official-ids.json")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--dry-run", action="store_true", help="Inspect only without modifying the database (default)")
    mode.add_argument("--apply", action="store_true", help="Create backup and apply updates atomically")
    args = parser.parse_args(argv)

    try:
        code, report = run_migration(args)
    except (ValueError, json.JSONDecodeError, sqlite3.Error) as exc:
        print(json.dumps({"status": "rejected", "reason": type(exc).__name__}, ensure_ascii=False))
        return 2
    print(json.dumps(report, ensure_ascii=False))
    return code


if __name__ == "__main__":
    sys.exit(main())
