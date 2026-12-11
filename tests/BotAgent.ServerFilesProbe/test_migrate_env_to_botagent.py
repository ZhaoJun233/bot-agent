import hashlib
import importlib.util
import json
import os
import stat
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = REPO_ROOT / "tools" / "migrate-env-to-botagent.py"


def load_module():
    spec = importlib.util.spec_from_file_location("migrate_env_to_botagent", SCRIPT_PATH)
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = mod
    spec.loader.exec_module(mod)
    return mod


def sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


class MigrateEnvToBotAgentTests(unittest.TestCase):
    def test_mixed_case_agrees_with_startup_and_rejects_conflicts(self):
        mod = load_module()
        for old, canonical in mod.LEGACY_ENV_MAP.items():
            self.assertEqual(mod.resolve_legacy_key(old.lower()), canonical)
            self.assertEqual(mod.resolve_legacy_key(old.lower() + '_fILe'), canonical + '_FILE')
        for old in mod.DEAD_ENV_VARS:
            self.assertEqual(mod._plan_env_transform(old.lower() + '=synthetic\n')['newText'], '')
        for text in ('QqChat_Unknown=synthetic', 'qqchat_api_key=a\nBOTAGENT_API_KEY=b'):
            plan = mod._plan_env_transform(text)
            self.assertFalse(plan['ok'])
            self.assertEqual(plan['newText'], text)

    def test_mapping_table_completeness_and_integrity(self) -> None:
        mod = load_module()
        self.assertEqual(len(mod.CANONICAL_ALIAS_MAP), 39)
        self.assertEqual(len(mod.DUPLICATE_ALIAS_MAP), 2)
        self.assertEqual(len(mod.NEW_CANONICAL_MAP), 108)
        self.assertEqual(len(mod.RUNTIME_ENV_MAP), 149)
        self.assertEqual(len(mod.TOOL_ENV_MAP), 4)
        self.assertEqual(len(mod.LEGACY_ENV_MAP), 153)

        self.assertEqual(set(mod.CANONICAL_ALIAS_MAP) & set(mod.DUPLICATE_ALIAS_MAP), set())
        self.assertEqual(set(mod.CANONICAL_ALIAS_MAP) & set(mod.NEW_CANONICAL_MAP), set())
        self.assertEqual(set(mod.DUPLICATE_ALIAS_MAP) & set(mod.NEW_CANONICAL_MAP), set())
        self.assertEqual(set(mod.RUNTIME_ENV_MAP) & set(mod.TOOL_ENV_MAP), set())

        for legacy_key, canonical_key in mod.LEGACY_ENV_MAP.items():
            self.assertTrue(legacy_key.startswith("QQCHAT_"), legacy_key)
            self.assertTrue(canonical_key.startswith("BOTAGENT_"), canonical_key)

        self.assertEqual(mod.resolve_legacy_key("QQCHAT_API_KEY_FILE"), "BOTAGENT_API_KEY_FILE")
        self.assertEqual(mod.resolve_legacy_key("QQCHAT_ONEBOT_TOKEN_FILE"), "BOTAGENT_QQ_ONEBOT_TOKEN_FILE")
        self.assertEqual(mod.resolve_legacy_key("QQCHAT_ONEBOT_ADDRESS"), "BOTAGENT_QQ_ONEBOT_URL")
        self.assertEqual(mod.resolve_legacy_key("QQCHAT_QUICK_LOGIN_UIN"), "BOTAGENT_QQ_UIN")
        self.assertEqual(mod.resolve_legacy_key("QQCHAT_BOT_DLL"), "BOTAGENT_HEADLESS_DLL")
        self.assertIsNone(mod.resolve_legacy_key("QQCHAT_DOES_NOT_EXIST"))

    def test_dry_run_and_in_place_conversion_and_idempotency(self) -> None:
        secret_api = "sk-synthetic-super-secret-value"
        secret_pw = "pw synthetic=123"
        secret_openai = "sk-openai-synthetic-secret"
        original_content = "\n".join([
            "# Synthetic header comment",
            f"QQCHAT_API_KEY={secret_api}",
            "QQCHAT_API_KEY_FILE=/run/secrets/synthetic",
            "QQCHAT_ONEBOT_URL=ws://127.0.0.1:3001",
            "QQCHAT_UIN=10001",
            f'export QQCHAT_PANEL_PASSWORD="{secret_pw}"',
            "QQCHAT_WEB_SEARCH=1",
            "DISABLE_PANEL_AUTH=1",
            "# TLS_CERT=/keep/commented/line",
            "TLS_CERT=/tmp/cert.pem",
            "TLS_KEY=/tmp/key.pem",
            "AGENT_TARGET=local",
            "QQCHAT_TLS_CERT=/tmp/c2",
            f"OPENAI_API_KEY={secret_openai}",
            "HEALTH_PORT=18245",
            "",
        ])

        with tempfile.TemporaryDirectory() as tmp:
            env_path = Path(tmp) / ".env"
            env_path.write_text(original_content, encoding="utf-8")
            initial_sha = sha256_file(env_path)

            dry = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--env", str(env_path), "--dry-run", "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(dry.returncode, 0, dry.stderr)
            self.assertEqual(sha256_file(env_path), initial_sha)
            for s in (secret_api, secret_pw, secret_openai):
                self.assertNotIn(s, dry.stdout)
                self.assertNotIn(s, dry.stderr)
            dry_json = json.loads(dry.stdout)
            self.assertEqual(dry_json["status"], "dry_run")
            self.assertEqual(len(dry_json["renamed"]), 6)
            self.assertEqual(len(dry_json["removedDeadVars"]), 5)
            self.assertEqual(dry_json["preservedEcosystemVars"], ["OPENAI_API_KEY", "HEALTH_PORT"])

            applied = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--env", str(env_path), "--in-place", "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(applied.returncode, 0, applied.stderr)
            for s in (secret_api, secret_pw, secret_openai):
                self.assertNotIn(s, applied.stdout)
                self.assertNotIn(s, applied.stderr)
            app_json = json.loads(applied.stdout)
            self.assertEqual(app_json["status"], "applied")
            backup_path = Path(app_json["backupPath"])
            self.assertTrue(backup_path.is_file())
            self.assertEqual(sha256_file(backup_path), initial_sha)
            if os.name == "posix":
                self.assertEqual(stat.S_IMODE(env_path.stat().st_mode) & 0o077, 0)
                self.assertEqual(stat.S_IMODE(backup_path.stat().st_mode) & 0o077, 0)

            migrated = env_path.read_text(encoding="utf-8")
            self.assertIn(f"BOTAGENT_API_KEY={secret_api}", migrated)
            self.assertIn("BOTAGENT_API_KEY_FILE=/run/secrets/synthetic", migrated)
            self.assertIn("BOTAGENT_QQ_ONEBOT_URL=ws://127.0.0.1:3001", migrated)
            self.assertIn("BOTAGENT_QQ_UIN=10001", migrated)
            self.assertIn(f'export BOTAGENT_PANEL_PASSWORD="{secret_pw}"', migrated)
            self.assertIn("BOTAGENT_WEB_SEARCH=1", migrated)
            self.assertIn(f"OPENAI_API_KEY={secret_openai}", migrated)
            self.assertIn("HEALTH_PORT=18245", migrated)
            self.assertIn("# TLS_CERT=/keep/commented/line", migrated)
            for dead in ("DISABLE_PANEL_AUTH=", "TLS_CERT=/tmp", "TLS_KEY=", "AGENT_TARGET=", "QQCHAT_TLS_CERT="):
                self.assertNotIn(dead, migrated)
            for line in migrated.splitlines():
                self.assertFalse(line.lstrip().startswith(("QQCHAT_", "export QQCHAT_")), line)

            rerun = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--env", str(env_path), "--in-place", "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(rerun.returncode, 0, rerun.stderr)
            rerun_json = json.loads(rerun.stdout)
            self.assertEqual(rerun_json["status"], "noop")
            self.assertIsNone(rerun_json["backupPath"])
            self.assertEqual(len(list(Path(tmp).glob(".env.bak-*"))), 1)

    def test_deduplicates_identical_or_empty_legacy_and_fails_closed_on_conflict(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dedup_env = root / "dedup.env"
            dedup_env.write_text(
                "\n".join([
                    "BOTAGENT_MODEL=gpt-4o-mini",
                    "QQCHAT_MODEL=gpt-4o-mini",
                    "BOTAGENT_QQ_UIN=10001",
                    "QQCHAT_UIN=",
                    "",
                ]),
                encoding="utf-8",
            )
            res = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--env", str(dedup_env), "--in-place", "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            payload = json.loads(res.stdout)
            self.assertEqual(payload["status"], "applied")
            self.assertEqual(len(payload["deduplicated"]), 2)
            self.assertEqual(
                dedup_env.read_text(encoding="utf-8").splitlines(),
                ["BOTAGENT_MODEL=gpt-4o-mini", "BOTAGENT_QQ_UIN=10001"],
            )

            conflict_env = root / "conflict.env"
            conflict_env.write_text(
                "\n".join([
                    "BOTAGENT_API_KEY=sk-synth-a",
                    "QQCHAT_API_KEY=sk-synth-b",
                    "QQCHAT_ONEBOT_URL=ws://127.0.0.1:3001",
                    "QQCHAT_ONEBOT_ADDRESS=ws://127.0.0.1:3002",
                    "",
                ]),
                encoding="utf-8",
            )
            initial_sha = sha256_file(conflict_env)
            bad = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--env", str(conflict_env), "--in-place", "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(bad.returncode, 2)
            self.assertEqual(sha256_file(conflict_env), initial_sha)
            self.assertNotIn("sk-synth-a", bad.stdout)
            self.assertNotIn("sk-synth-b", bad.stdout)
            bad_json = json.loads(bad.stdout)
            self.assertEqual(bad_json["status"], "rejected")
            self.assertEqual(len(bad_json["conflicts"]), 2)

    def test_unknown_qqchat_var_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            env_path = Path(tmp) / ".env"
            env_path.write_text("QQCHAT_UNKNOWN_CUSTOM_FLAG=secret-val-999\n", encoding="utf-8")
            initial_sha = sha256_file(env_path)
            res = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--env", str(env_path), "--in-place", "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(res.returncode, 2)
            self.assertEqual(sha256_file(env_path), initial_sha)
            self.assertNotIn("secret-val-999", res.stdout)
            payload = json.loads(res.stdout)
            self.assertEqual(payload["status"], "rejected")
            self.assertEqual(payload["unknownLegacyKeys"][0]["key"], "QQCHAT_UNKNOWN_CUSTOM_FLAG")

    def test_preflight_orphan_qqchat_db_and_legacy_log(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / ".env").write_text("BOTAGENT_MODEL=gpt-4o-mini\n", encoding="utf-8")
            (root / "data").mkdir()
            (root / "data" / "qqchat.db").write_bytes(b"SQLite format 3\x00")
            (root / "data" / "logs").mkdir()
            (root / "data" / "logs" / "qqchat.log").write_text("log\n", encoding="utf-8")
            (root / "data" / "logs" / "qqchat-2026-12-01.log.gz").write_bytes(b"gz")

            res = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT_PATH),
                    "--root",
                    str(root),
                    "--dry-run",
                    "--fail-on-orphan-db",
                    "--json",
                ],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(res.returncode, 3)
            payload = json.loads(res.stdout)
            self.assertTrue(payload["preflight"]["hasOrphanLegacyDb"])
            self.assertEqual(payload["preflight"]["databases"][0]["state"], "orphan_legacy_db")
            self.assertTrue(payload["preflight"]["logs"][0]["hasLegacyActiveLog"])
            self.assertEqual(payload["preflight"]["logs"][0]["legacyArchivesCount"], 1)

            # Docker host layout: data/data/botagent.db + data/logs/qqchat.log
            docker_root = root / "docker_host"
            (docker_root / "data" / "data").mkdir(parents=True)
            (docker_root / "data" / "logs").mkdir(parents=True)
            (docker_root / ".env").write_text("BOTAGENT_MODEL=gpt-4o-mini\n", encoding="utf-8")
            (docker_root / "data" / "data" / "botagent.db").write_bytes(b"SQLite format 3\x00")
            (docker_root / "data" / "logs" / "qqchat.log").write_text("log\n", encoding="utf-8")

            ok = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT_PATH),
                    "--root",
                    str(docker_root),
                    "--dry-run",
                    "--fail-on-orphan-db",
                    "--json",
                ],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(ok.returncode, 0, ok.stderr)
            ok_json = json.loads(ok.stdout)
            self.assertFalse(ok_json["preflight"]["hasOrphanLegacyDb"])
            self.assertEqual(ok_json["preflight"]["databases"][0]["state"], "botagent_db_ok")

    def test_missing_env_file_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            missing = Path(tmp) / "missing.env"
            res = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--env", str(missing), "--json"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(res.returncode, 2)
            self.assertEqual(json.loads(res.stdout)["reason"], "env_file_not_found")

    def test_default_cwd_invocation(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / ".env").write_text("QQCHAT_HEALTH_PORT=18245\n", encoding="utf-8")
            res = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--in-place", "--json"],
                cwd=str(root),
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            self.assertEqual(json.loads(res.stdout)["status"], "applied")
            self.assertEqual((root / ".env").read_text(encoding="utf-8"), "BOTAGENT_HEALTH_PORT=18245\n")


if __name__ == "__main__":
    unittest.main()
