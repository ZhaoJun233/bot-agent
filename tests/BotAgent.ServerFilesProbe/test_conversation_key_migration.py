import hashlib
import json
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
MIGRATE_SCRIPT = REPO_ROOT / "tools" / "migrate-conversation-keys.py"


def sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def create_fixture_db(db_path: Path, include_conflict: bool = False) -> None:
    conn = sqlite3.connect(str(db_path))
    try:
        conn.executescript(
            """
            CREATE TABLE conversations(id TEXT PRIMARY KEY, source_key TEXT UNIQUE, kind TEXT NOT NULL, name TEXT NOT NULL);
            CREATE TABLE messages(source_key TEXT NOT NULL, seq INTEGER NOT NULL, role TEXT NOT NULL, text TEXT NOT NULL, PRIMARY KEY(source_key, seq));
            CREATE TABLE agent_tasks(id TEXT PRIMARY KEY, source_key TEXT NOT NULL);
            CREATE TABLE jargons(id INTEGER PRIMARY KEY AUTOINCREMENT, scope TEXT NOT NULL, phrase TEXT NOT NULL);
            CREATE TABLE episodes(id INTEGER PRIMARY KEY AUTOINCREMENT, scope TEXT NOT NULL, summary TEXT NOT NULL);
            CREATE TABLE stickers(id TEXT PRIMARY KEY, scope_tenant_id TEXT NOT NULL);
            CREATE TABLE trace_archive(trace_id TEXT PRIMARY KEY, tenant_id TEXT NOT NULL);
            CREATE TABLE token_usage(tenant_id TEXT PRIMARY KEY, used INTEGER NOT NULL);
            CREATE TABLE tenant_quotas(tenant_id TEXT PRIMARY KEY, limit_val INTEGER NOT NULL);
            CREATE TABLE security_audit_log(seq INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, entry_hash TEXT NOT NULL);

            INSERT INTO conversations VALUES('c1', 'feishu:group:6001000000000001', 'GroupChat', 'Group A');
            INSERT INTO conversations VALUES('c2', 'official:group:8000000000000001', 'GroupChat', 'Group B');
            INSERT INTO messages VALUES('feishu:group:6001000000000001', 1, 'Peer', 'hello');
            INSERT INTO messages VALUES('official:group:8000000000000001', 1, 'Peer', 'hi');
            INSERT INTO agent_tasks VALUES('t1', 'feishu:group:6001000000000001');
            INSERT INTO jargons(scope, phrase) VALUES('feishu:group:6001000000000001', 'term');
            INSERT INTO episodes(scope, summary) VALUES('official:group:8000000000000001', 'ep');
            INSERT INTO stickers VALUES('s1', 'feishu:group:6001000000000001');
            INSERT INTO trace_archive VALUES('tr1', 'official:group:8000000000000001');
            INSERT INTO token_usage VALUES('feishu:group:6001000000000001', 42);
            INSERT INTO tenant_quotas VALUES('official:group:8000000000000001', 50000);
            INSERT INTO security_audit_log VALUES(1, 'feishu:group:6001000000000001', 'abc123');
            """
        )
        if include_conflict:
            conn.execute(
                "INSERT INTO conversations VALUES('c3', 'v=1;platform=feishu;account=default;kind=group;target=oc_native_1;thread=', 'GroupChat', 'Dup')"
            )
        conn.commit()
    finally:
        conn.close()


def create_maps(root: Path) -> tuple[Path, Path]:
    feishu_map = root / "feishu-ids-v2.json"
    feishu_map.write_text(
        json.dumps(
            {
                "aliasBase": 6001000000000000,
                "map": {
                    json.dumps(["v2", "feishu", "cli_app_1", "group", "oc_native_1"]): 6001000000000001,
                    json.dumps(["v2", "feishu", "cli_app_1", "participant", "ou_native_1"]): 6001000000000002,
                },
            }
        ),
        encoding="utf-8",
    )
    official_map = root / "official-ids.json"
    official_map.write_text(
        json.dumps(
            {
                "aliasBase": 8000000000000000,
                "map": {
                    json.dumps(["1", "10001", "Group", "", "", "Inbound", "official_group_openid_1"]): 8000000000000001,
                    json.dumps(["1", "10002", "Group", "", "", "Inbound", "official_group_openid_other"]): 8000000000000099,
                },
            }
        ),
        encoding="utf-8",
    )
    return feishu_map, official_map


class ConversationKeyMigrationTests(unittest.TestCase):
    def test_dry_run_apply_idempotent_and_audit_immutable(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            db_path = root / "synthetic.db"
            create_fixture_db(db_path)
            feishu_map, official_map = create_maps(root)
            initial_sha = sha256_file(db_path)

            dry = subprocess.run(
                [
                    sys.executable,
                    str(MIGRATE_SCRIPT),
                    "--db",
                    str(db_path),
                    "--feishu-map",
                    str(feishu_map),
                    "--official-map",
                    str(official_map),
                    "--official-app-id",
                    "10001",
                    "--dry-run",
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(dry.returncode, 0, dry.stderr)
            dry_json = json.loads(dry.stdout)
            self.assertEqual(dry_json["status"], "dry_run")
            self.assertEqual(sha256_file(db_path), initial_sha)
            self.assertEqual(dry_json["tableUpdates"]["conversations.source_key"], 2)

            applied = subprocess.run(
                [
                    sys.executable,
                    str(MIGRATE_SCRIPT),
                    "--db",
                    str(db_path),
                    "--feishu-map",
                    str(feishu_map),
                    "--official-map",
                    str(official_map),
                    "--official-app-id",
                    "10001",
                    "--apply",
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(applied.returncode, 0, applied.stderr)
            app_json = json.loads(applied.stdout)
            self.assertEqual(app_json["status"], "applied")
            self.assertTrue(Path(app_json["backupPath"]).is_file())

            conn = sqlite3.connect(str(db_path))
            try:
                keys = {r[0] for r in conn.execute("SELECT source_key FROM conversations").fetchall()}
                self.assertIn("v=1;platform=feishu;account=default;kind=group;target=oc_native_1;thread=", keys)
                self.assertIn("official:group:official_group_openid_1", keys)
                audit_tenant = conn.execute("SELECT tenant_id FROM security_audit_log WHERE seq=1").fetchone()[0]
                self.assertEqual(audit_tenant, "feishu:group:6001000000000001")
            finally:
                conn.close()

            rerun = subprocess.run(
                [
                    sys.executable,
                    str(MIGRATE_SCRIPT),
                    "--db",
                    str(db_path),
                    "--feishu-map",
                    str(feishu_map),
                    "--official-map",
                    str(official_map),
                    "--official-app-id",
                    "10001",
                    "--apply",
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(rerun.returncode, 0)
            self.assertEqual(json.loads(rerun.stdout)["status"], "noop")

    def test_conflict_fail_closed_preserves_bytes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            db_path = root / "conflict.db"
            create_fixture_db(db_path, include_conflict=True)
            feishu_map, official_map = create_maps(root)
            initial_sha = sha256_file(db_path)

            res = subprocess.run(
                [
                    sys.executable,
                    str(MIGRATE_SCRIPT),
                    "--db",
                    str(db_path),
                    "--feishu-map",
                    str(feishu_map),
                    "--official-map",
                    str(official_map),
                    "--apply",
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 2)
            payload = json.loads(res.stdout)
            self.assertEqual(payload["status"], "conflict")
            self.assertEqual(sha256_file(db_path), initial_sha)


if __name__ == "__main__":
    unittest.main()
