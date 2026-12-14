"""Unit, contract, and fail-closed negative tests for IntegrationHarness parallel runner."""
from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import signal
import stat
import subprocess
import sys
import tempfile
import textwrap
import time
import unittest
from unittest.mock import patch

import yaml

ROOT = Path(__file__).resolve().parents[2]
RUNNER_PATH = ROOT / "tests/BotAgent.IntegrationHarness/run_parallel.py"
MANIFEST_PATH = ROOT / "tests/BotAgent.ArchitectureProbe/scenario-functions.tsv"
WEIGHTS_PATH = ROOT / "tests/BotAgent.IntegrationHarness/scenario-weights.json"
CI_PATH = ROOT / ".github/workflows/ci.yml"


def load_runner():
    spec = importlib.util.spec_from_file_location("run_parallel", RUNNER_PATH)
    module = importlib.util.module_from_spec(spec)
    sys.modules["run_parallel"] = module
    spec.loader.exec_module(module)
    return module


runner = load_runner()


def make_worker_log(
    metrics: list[tuple[str, str, int, int, int]],
    port_probe_passed: int = 3,
    port_probe_failed: int = 0,
    extra_failed: int = 0,
    include_summary: bool = True,
    legacy_override: tuple[int, int] | None = None,
) -> str:
    lines: list[str] = []
    for sid, fn, ms, passed, failed in metrics:
        lines.append(f"[IT-METRIC] id={sid} fn={fn} elapsed_ms={ms} passed={passed} failed={failed}")
    total_passed = sum(m[3] for m in metrics) + port_probe_passed
    total_failed = sum(m[4] for m in metrics) + port_probe_failed + extra_failed
    lp, lf = legacy_override if legacy_override is not None else (total_passed, total_failed)
    lines.append(f"通过 {lp}，失败 {lf}")
    if include_summary:
        lines.append(
            f"[IT-SUMMARY] matched={len(metrics)} passed={total_passed} failed={total_failed} "
            f"port_probe_passed={port_probe_passed} port_probe_failed={port_probe_failed}"
        )
    return "\n".join(lines) + "\n"


def make_result(
    idx: int,
    count: int,
    assigned: list[str],
    log_text: str,
    returncode: int = 0,
    timed_out: bool = False,
) -> runner.WorkerResult:
    res = runner.WorkerResult(
        worker_index=idx,
        worker_count=count,
        assigned_scenarios=list(assigned),
        returncode=returncode,
        timed_out=timed_out,
        duration_seconds=1.5,
        log_text=log_text,
    )
    runner.parse_worker_output(res)
    return res


class ScenarioParsingAndPartitionTests(unittest.TestCase):
    def test_parse_scenarios_rejects_empty_malformed_and_duplicate(self):
        self.assertEqual(runner.parse_scenarios("s1, S3 ,s4"), ["s1", "s3", "s4"])
        for bad in ("", "   ", "s1,,s3", ",s1", "s1,", "s1,foo", "s", "s1,s1", "s1,S1"):
            with self.subTest(raw=bad):
                with self.assertRaises(ValueError):
                    runner.parse_scenarios(bad)

    def test_partition_preserves_completeness_uniqueness_order_and_balances_weights(self):
        ids = ["s1", "s3", "s4", "s5", "s6", "s7"]
        weights = {"s1": 50.0, "s3": 45.0, "s4": 25.0, "s5": 20.0, "s6": 10.0, "s7": 5.0}
        shards = runner.partition_scenarios(ids, workers=2, weights=weights)
        self.assertEqual(len(shards), 2)
        flattened = [s for shard in shards for s in shard]
        self.assertEqual(len(flattened), len(ids))
        self.assertEqual(set(flattened), set(ids))
        for shard in shards:
            # Declaration order inside each shard is preserved.
            positions = [ids.index(s) for s in shard]
            self.assertEqual(positions, sorted(positions))
        load0 = sum(weights[s] for s in shards[0])
        load1 = sum(weights[s] for s in shards[1])
        self.assertLessEqual(abs(load0 - load1), 10.0)

    def test_partition_serial_mode_and_clamping_and_invalid_workers(self):
        ids = ["s1", "s3", "s4"]
        self.assertEqual(runner.partition_scenarios(ids, workers=1), [ids])
        self.assertEqual(runner.partition_scenarios(["s1"], workers=2), [["s1"]])
        for bad_workers in (0, -1, 9, True, False, "2"):
            with self.subTest(workers=bad_workers):
                with self.assertRaises(ValueError):
                    runner.partition_scenarios(ids, workers=bad_workers)
        with self.assertRaises(ValueError):
            runner.partition_scenarios([], workers=2)
        with self.assertRaises(ValueError):
            runner.partition_scenarios(["s1", "s1"], workers=2)

    def test_manifest_handles_multi_function_s4_and_rejects_unknown(self):
        manifest = runner.load_manifest(MANIFEST_PATH)
        self.assertEqual(len(manifest["s4"]), 2)
        expected = runner.expected_functions(["s1", "s4"], manifest)
        self.assertEqual(len(expected), 3)
        with self.assertRaises(ValueError):
            runner.expected_functions(["s1", "s9999"], manifest)

    def test_weights_validation_rejects_non_positive_or_bad_keys(self):
        with tempfile.TemporaryDirectory() as tmp:
            p = Path(tmp) / "w.json"
            for bad in (
                {"s1": 0},
                {"s1": -2.5},
                {"s1": True},
                {"bad": 1.0},
                [1, 2, 3],
            ):
                p.write_text(json.dumps(bad), encoding="utf-8")
                with self.assertRaises(ValueError):
                    runner.load_weights(p)
            p.write_text(json.dumps({"weights": {"s1": 12.5, "s4": 3.0}}), encoding="utf-8")
            self.assertEqual(runner.load_weights(p), {"s1": 12.5, "s4": 3.0})


class ResultValidationTests(unittest.TestCase):
    def setUp(self):
        self.requested = ["s1", "s4", "s5"]
        self.expected_fns = [
            ("s1", "RunReverseWsScenarioAsync"),
            ("s4", "RunSilenceScenarioAsync"),
            ("s4", "RunSilencePlaceholderChecksAsync"),
            ("s5", "RunSplitReplyScenarioAsync"),
        ]
        self.ok_w0 = make_result(
            0, 2, ["s1", "s5"],
            make_worker_log([
                ("s1", "RunReverseWsScenarioAsync", 1000, 20, 0),
                ("s5", "RunSplitReplyScenarioAsync", 800, 10, 0),
            ]),
        )
        self.ok_w1 = make_result(
            1, 2, ["s4"],
            make_worker_log([
                ("s4", "RunSilenceScenarioAsync", 500, 2, 0),
                ("s4", "RunSilencePlaceholderChecksAsync", 400, 5, 0),
            ]),
        )

    def test_valid_two_worker_aggregation_passes(self):
        self.assertEqual(runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, self.ok_w1]), [])

    def test_single_worker_nonzero_exit_fails_closed(self):
        bad_w1 = make_result(1, 2, ["s4"], self.ok_w1.log_text, returncode=1)
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, bad_w1])
        self.assertTrue(any("non-zero exit code 1" in e for e in errors), errors)

    def test_single_worker_timeout_fails_closed(self):
        bad_w1 = make_result(1, 2, ["s4"], "", returncode=-9, timed_out=True)
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, bad_w1])
        self.assertTrue(any("timed out" in e for e in errors), errors)

    def test_single_assertion_failure_fails_closed(self):
        bad_log = make_worker_log([
            ("s4", "RunSilenceScenarioAsync", 500, 1, 1),
            ("s4", "RunSilencePlaceholderChecksAsync", 400, 5, 0),
        ])
        bad_w1 = make_result(1, 2, ["s4"], bad_log, returncode=0)
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, bad_w1])
        self.assertTrue(any("failed=1" in e for e in errors), errors)

    def test_missing_second_s4_function_fails_closed(self):
        incomplete_log = make_worker_log([("s4", "RunSilenceScenarioAsync", 500, 2, 0)])
        bad_w1 = make_result(1, 2, ["s4"], incomplete_log, returncode=0)
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, bad_w1])
        self.assertTrue(any("manifest function coverage mismatch" in e for e in errors), errors)

    def test_duplicate_execution_across_workers_fails_closed(self):
        dup_w0 = make_result(
            0, 2, ["s1", "s5"],
            make_worker_log([
                ("s1", "RunReverseWsScenarioAsync", 1000, 20, 0),
                ("s5", "RunSplitReplyScenarioAsync", 800, 10, 0),
                ("s4", "RunSilenceScenarioAsync", 500, 2, 0),
            ]),
        )
        errors = runner.validate_results(self.requested, self.expected_fns, [dup_w0, self.ok_w1])
        self.assertTrue(any("duplicate scenario function execution" in e for e in errors), errors)

    def test_missing_summary_and_legacy_mismatch_and_zero_pass_fail_closed(self):
        no_sum = make_result(
            1, 2, ["s4"],
            make_worker_log([("s4", "RunSilenceScenarioAsync", 500, 2, 0)], include_summary=False),
        )
        self.assertTrue(runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, no_sum]))

        bad_legacy = make_result(
            1, 2, ["s4"],
            make_worker_log(
                [("s4", "RunSilenceScenarioAsync", 500, 2, 0), ("s4", "RunSilencePlaceholderChecksAsync", 400, 5, 0)],
                legacy_override=(999, 0),
            ),
        )
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, bad_legacy])
        self.assertTrue(any("summary mismatch" in e for e in errors), errors)

    def test_duplicate_summary_masking_failure_fails_closed(self):
        # First summary reports failed=1, second summary attempts to mask with failed=0 and exit=0.
        forged_log = (
            "[IT-METRIC] id=s4 fn=RunSilenceScenarioAsync elapsed_ms=500 passed=1 failed=1\n"
            "[IT-METRIC] id=s4 fn=RunSilencePlaceholderChecksAsync elapsed_ms=400 passed=5 failed=0\n"
            "通过 9，失败 1\n"
            "[IT-SUMMARY] matched=2 passed=9 failed=1 port_probe_passed=3 port_probe_failed=0\n"
            "通过 9，失败 0\n"
            "[IT-SUMMARY] matched=2 passed=9 failed=0 port_probe_passed=3 port_probe_failed=0\n"
        )
        bad_w1 = make_result(1, 2, ["s4"], forged_log, returncode=0)
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, bad_w1])
        self.assertTrue(any("duplicate [IT-SUMMARY] lines" in e for e in errors), errors)
        self.assertTrue(any("duplicate legacy summary lines" in e for e in errors), errors)
        self.assertTrue(any("reported failed=1" in e for e in errors), errors)

    def test_duplicate_legacy_summary_only_fails_closed(self):
        log = (
            make_worker_log([
                ("s4", "RunSilenceScenarioAsync", 500, 2, 0),
                ("s4", "RunSilencePlaceholderChecksAsync", 400, 5, 0),
            ])
            + "通过 10，失败 0\n"
        )
        bad_w1 = make_result(1, 2, ["s4"], log, returncode=0)
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, bad_w1])
        self.assertTrue(any("duplicate legacy summary lines" in e for e in errors), errors)

    def test_indented_telemetry_lines_are_ignored(self):
        # Leading spaces/tabs in business or scenario log output must never be parsed as control telemetry.
        indented_only = (
            "      [IT-METRIC] id=s4 fn=RunSilenceScenarioAsync elapsed_ms=500 passed=2 failed=0\n"
            "\t[IT-METRIC] id=s4 fn=RunSilencePlaceholderChecksAsync elapsed_ms=400 passed=5 failed=0\n"
            "  通过 10，失败 0\n"
            "      [IT-SUMMARY] matched=2 passed=10 failed=0 port_probe_passed=3 port_probe_failed=0\n"
        )
        res = make_result(1, 2, ["s4"], indented_only, returncode=0)
        self.assertEqual(res.metrics, [])
        self.assertEqual(res.summary_count, 0)
        self.assertEqual(res.legacy_summary_count, 0)
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, res])
        self.assertTrue(any("missing [IT-SUMMARY] line" in e for e in errors), errors)

        # Indented lines alongside real column-0 lines must not trigger false duplicates.
        with_indented_noise = (
            "  [IT-METRIC] id=s4 fn=FakeScenario elapsed_ms=1 passed=99 failed=0\n"
            "  通过 999，失败 0\n"
            "  [IT-SUMMARY] matched=9 passed=999 failed=0 port_probe_passed=3 port_probe_failed=0\n"
            + make_worker_log([
                ("s4", "RunSilenceScenarioAsync", 500, 2, 0),
                ("s4", "RunSilencePlaceholderChecksAsync", 400, 5, 0),
            ])
        )
        clean_w1 = make_result(1, 2, ["s4"], with_indented_noise, returncode=0)
        self.assertEqual(runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, clean_w1]), [])

    def test_zero_assertion_scenario_fails_closed(self):
        zero_fn_log = make_worker_log(
            [
                ("s4", "RunSilenceScenarioAsync", 500, 0, 0),
                ("s4", "RunSilencePlaceholderChecksAsync", 400, 0, 0),
            ],
            port_probe_passed=3,
        )
        bad_w1 = make_result(1, 2, ["s4"], zero_fn_log, returncode=0)
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, bad_w1])
        self.assertTrue(any("zero-assertion guard triggered" in e for e in errors), errors)

    def test_zero_port_probe_assertions_fails_closed(self):
        zero_probe_log = make_worker_log(
            [
                ("s4", "RunSilenceScenarioAsync", 500, 2, 0),
                ("s4", "RunSilencePlaceholderChecksAsync", 400, 5, 0),
            ],
            port_probe_passed=0,
        )
        bad_w1 = make_result(1, 2, ["s4"], zero_probe_log, returncode=0)
        errors = runner.validate_results(self.requested, self.expected_fns, [self.ok_w0, bad_w1])
        self.assertTrue(any("zero port-probe assertions guard triggered" in e for e in errors), errors)


class RunnerEndToEndAndIsolationTests(unittest.TestCase):
    def test_build_worker_env_strips_ambient_and_isolates_temp_and_partition(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "w1"
            base = {
                "PATH": os.environ.get("PATH", ""),
                "BOTAGENT_API_KEY": "should-strip",
                "OPENAI_API_KEY": "should-strip",
                "HEALTH_PORT": "18080",
                "BOTAGENT_OFFICIAL_PLUGINS_DIR": "/synthetic/plugins",
                "BOTAGENT_OFFICIAL_RELEASES_ROOT": "/synthetic/releases",
            }
            env = runner.build_worker_env(base, Path("/fake/Headless.dll"), ["s1", "s5"], 1, 2, root)
            self.assertNotIn("BOTAGENT_API_KEY", env)
            self.assertNotIn("OPENAI_API_KEY", env)
            self.assertNotIn("HEALTH_PORT", env)
            self.assertEqual(env["BOTAGENT_OFFICIAL_PLUGINS_DIR"], "/synthetic/plugins")
            self.assertEqual(env["BOTAGENT_OFFICIAL_RELEASES_ROOT"], "/synthetic/releases")
            self.assertEqual(env["BOTAGENT_IT_ONLY"], "s1,s5")
            self.assertEqual(env["BOTAGENT_IT_WORKER_INDEX"], "1")
            self.assertEqual(env["BOTAGENT_IT_WORKER_COUNT"], "2")
            self.assertEqual(Path(env["BOTAGENT_IT_TEMP_ROOT"]), root / "it-data")
            self.assertEqual(Path(env["TEMP"]), root / "os-tmp")
            self.assertEqual(Path(env["TMPDIR"]), root / "os-tmp")

    def test_cli_fail_closed_on_invalid_arguments(self):
        with tempfile.TemporaryDirectory() as tmp:
            fake_harness = Path(tmp) / "harness.dll"
            fake_headless = Path(tmp) / "headless.dll"
            fake_harness.write_bytes(b"")
            fake_headless.write_bytes(b"")
            for bad_args in (
                ["--harness-dll", str(fake_harness), "--headless-dll", str(fake_headless), "--scenarios", "", "--workers", "2"],
                ["--harness-dll", str(fake_harness), "--headless-dll", str(fake_headless), "--scenarios", "s1", "--workers", "0"],
                ["--harness-dll", str(fake_harness), "--headless-dll", str(fake_headless), "--scenarios", "s1", "--timeout-seconds", "0"],
                ["--harness-dll", str(fake_harness), "--headless-dll", str(fake_headless), "--scenarios", "s1,s1", "--workers", "2"],
                ["--harness-dll", str(Path(tmp) / "missing.dll"), "--headless-dll", str(fake_headless), "--scenarios", "s1"],
            ):
                with self.subTest(args=bad_args), contextlib.redirect_stderr(io.StringIO()):
                    self.assertEqual(runner.main(bad_args), 2)

    def test_main_propagates_worker_failure_and_cleans_temp_root(self):
        with tempfile.TemporaryDirectory() as tmp:
            fake_harness = Path(tmp) / "harness.dll"
            fake_headless = Path(tmp) / "headless.dll"
            manifest = Path(tmp) / "manifest.tsv"
            fake_harness.write_bytes(b"")
            fake_headless.write_bytes(b"")
            manifest.write_text("s1\tRunS1\ns3\tRunS3\n", encoding="utf-8")

            seen_roots: list[Path] = []

            def fake_run_worker(h_dll, hd_dll, shard, idx, count, run_root, timeout, base_env, registry=None):
                seen_roots.append(run_root)
                if idx == 0:
                    return make_result(idx, count, shard, make_worker_log([(shard[0], "RunS1" if shard[0] == "s1" else "RunS3", 50, 4, 0)]), 0)
                return make_result(idx, count, shard, "simulated crash\n", returncode=137)

            with patch.object(runner, "run_worker", side_effect=fake_run_worker), \
                 contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                rc = runner.main([
                    "--harness-dll", str(fake_harness),
                    "--headless-dll", str(fake_headless),
                    "--manifest", str(manifest),
                    "--scenarios", "s1,s3",
                    "--workers", "2",
                ])
            self.assertEqual(rc, 1)
            self.assertTrue(seen_roots)
            self.assertFalse(seen_roots[0].exists(), "run temp root should be cleaned after exit")

    def test_ci_workflow_preserves_13_names_3_group_mapping_and_weights_coverage(self):
        ci = yaml.safe_load(CI_PATH.read_text(encoding="utf-8"))
        manifest = runner.load_manifest(MANIFEST_PATH)
        matrix_rows = ci["jobs"]["integration"]["strategy"]["matrix"]["include"]
        self.assertEqual(
            [row["name"] for row in matrix_rows],
            [
                "Core & Chat (S1-S17)",
                "Media & Tools (S18-S31)",
                "Governance & Multi-Platform (S32-S55)",
            ],
        )
        counts = []
        all_ids: list[str] = []
        for row in matrix_rows:
            ids = runner.parse_scenarios(row["scenarios"])
            counts.append(len(ids))
            all_ids.extend(ids)
        self.assertEqual(counts, [24, 23, 53])
        self.assertEqual(len(set(all_ids)), 100)
        self.assertEqual(set(all_ids), set(manifest.keys()))
        self.assertEqual(sum(len(v) for v in manifest.values()), 101)

        self.assertTrue(WEIGHTS_PATH.is_file(), f"missing weights file: {WEIGHTS_PATH}")
        weights = runner.load_weights(WEIGHTS_PATH)
        self.assertEqual(set(weights.keys()), set(manifest.keys()))


def _pid_is_alive(pid: int) -> bool:
    if pid <= 0:
        return False
    if os.name == "nt":
        proc = subprocess.run(
            ["tasklist", "/FI", f"PID eq {pid}", "/NH"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
        return str(pid) in proc.stdout
    try:
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except PermissionError:
        return True


def _wait_for_pids(pid_dir: Path, expected_count: int, timeout: float = 10.0) -> dict[str, int]:
    deadline = time.monotonic() + timeout
    entries: dict[str, int] = {}
    while time.monotonic() < deadline:
        entries = {}
        for path in sorted(pid_dir.glob("*.pid")):
            for line in path.read_text(encoding="utf-8").splitlines():
                if "=" in line:
                    k, v = line.strip().split("=", 1)
                    if v.isdigit():
                        entries[k] = int(v)
        if len(entries) >= expected_count:
            return entries
        time.sleep(0.05)
    raise AssertionError(f"timed out waiting for {expected_count} PIDs in {pid_dir}; saw={entries}")


class SignalAndProcessTreeCleanupTests(unittest.TestCase):
    def test_active_process_registry_rejects_registration_after_abort(self):
        reg = runner._ActiveProcessRegistry()
        reg.abort_all(15)
        self.assertTrue(reg.is_aborted())
        self.assertIsNone(reg.register(object()))  # type: ignore[arg-type]

    def test_run_worker_cleans_child_when_interrupted_in_registration_window(self):
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            fake_harness = tmp_path / "harness.dll"
            fake_headless = tmp_path / "headless.dll"
            fake_harness.write_bytes(b"")
            fake_headless.write_bytes(b"")

            class _FakeProc:
                def __init__(self) -> None:
                    self.pid = 424242
                    self.returncode: int | None = None
                    self.killed = False

                def poll(self) -> int | None:
                    return self.returncode

                def wait(self, timeout: float | None = None) -> int:
                    self.returncode = -9
                    return -9

            fake_proc = _FakeProc()

            class _InterruptOnRegister(runner._ActiveProcessRegistry):
                def register(self, proc):  # type: ignore[override]
                    raise runner._SignalInterrupt(15)

            killed: list[object] = []

            def _fake_kill(p) -> None:
                killed.append(p)
                p.killed = True
                p.returncode = -9

            with patch.object(runner.subprocess, "Popen", return_value=fake_proc), \
                 patch.object(runner, "_kill_process_tree", side_effect=_fake_kill):
                with self.assertRaises(runner._SignalInterrupt):
                    runner.run_worker(
                        fake_harness,
                        fake_headless,
                        ["s1"],
                        0,
                        1,
                        tmp_path,
                        30.0,
                        {},
                        registry=_InterruptOnRegister(),
                    )
            self.assertEqual(killed, [fake_proc], "child spawned before register() must be killed on interrupt")

    def test_run_worker_keeps_alive_process_registered_if_kill_interrupted(self):
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            fake_harness = tmp_path / "harness.dll"
            fake_headless = tmp_path / "headless.dll"
            fake_harness.write_bytes(b"")
            fake_headless.write_bytes(b"")

            class _StubbornProc:
                def __init__(self) -> None:
                    self.pid = 515151
                    self.returncode: int | None = None

                def poll(self) -> int | None:
                    return self.returncode

            stubborn = _StubbornProc()
            reg = runner._ActiveProcessRegistry()

            def _interrupt_on_wait(_timeout: float) -> bool:
                raise runner._SignalInterrupt(15)

            def _interrupt_on_kill(_p) -> None:
                raise runner._SignalInterrupt(15)

            with patch.object(runner.subprocess, "Popen", return_value=stubborn), \
                 patch.object(reg, "wait_stop", side_effect=_interrupt_on_wait), \
                 patch.object(runner, "_kill_process_tree", side_effect=_interrupt_on_kill):
                with self.assertRaises(runner._SignalInterrupt):
                    runner.run_worker(
                        fake_harness,
                        fake_headless,
                        ["s1"],
                        0,
                        1,
                        tmp_path,
                        30.0,
                        {},
                        registry=reg,
                    )
            # Process is still alive, so it must stay registered for outer abort_all().
            self.assertIn(id(stubborn), reg._entries)

    @unittest.skipIf(os.name == "nt", "POSIX SIGTERM/SIGINT process-group signal semantics")
    def test_posix_sigterm_and_sigint_kill_worker_trees_and_clean_temp_root(self):
        for sig, workers in (
            (signal.SIGTERM, 2),
            (signal.SIGINT, 2),
            (signal.SIGTERM, 1),
            (signal.SIGINT, 1),
        ):
            with self.subTest(signal=sig.name, workers=workers):
                with tempfile.TemporaryDirectory() as tmp:
                    tmp_path = Path(tmp)
                    fake_bin = tmp_path / "bin"
                    fake_tmp = tmp_path / "runner-tmp"
                    pid_dir = tmp_path / "pids"
                    fake_bin.mkdir()
                    fake_tmp.mkdir()
                    pid_dir.mkdir()
                    fake_harness = tmp_path / "harness.dll"
                    fake_headless = tmp_path / "headless.dll"
                    fake_harness.write_bytes(b"")
                    fake_headless.write_bytes(b"")

                    fake_dotnet = fake_bin / "dotnet"
                    fake_dotnet.write_text(
                        textwrap.dedent(
                            f"""\
                            #!{sys.executable}
                            import os, pathlib, subprocess, sys, time
                            idx = os.environ.get("BOTAGENT_IT_WORKER_INDEX", "0")
                            grandchild = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)"])
                            target = pathlib.Path({str(pid_dir)!r}) / f"worker-{{idx}}.pid"
                            staging = target.with_suffix(".tmp")
                            staging.write_text(
                                f"worker-{{idx}}={{os.getpid()}}\\ngrandchild-{{idx}}={{grandchild.pid}}\\n",
                                encoding="utf-8",
                            )
                            os.replace(staging, target)
                            time.sleep(60)
                            """
                        ),
                        encoding="utf-8",
                    )
                    fake_dotnet.chmod(fake_dotnet.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)

                    env = dict(os.environ)
                    env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
                    env["TMPDIR"] = str(fake_tmp)
                    env["TEMP"] = str(fake_tmp)
                    env["TMP"] = str(fake_tmp)

                    pids: dict[str, int] = {}
                    with subprocess.Popen(
                        [
                            sys.executable,
                            str(RUNNER_PATH),
                            "--harness-dll", str(fake_harness),
                            "--headless-dll", str(fake_headless),
                            "--scenarios", "s1,s3",
                            "--workers", str(workers),
                            "--timeout-seconds", "60",
                        ],
                        env=env,
                        stdout=subprocess.PIPE,
                        stderr=subprocess.PIPE,
                    ) as proc:
                        try:
                            pids = _wait_for_pids(pid_dir, expected_count=workers * 2)
                            sent_at = time.monotonic()
                            proc.send_signal(sig)
                            rc = proc.wait(timeout=8.0)
                            elapsed = time.monotonic() - sent_at
                        finally:
                            if proc.poll() is None:
                                proc.kill()
                                proc.wait(timeout=5.0)
                            for p in pids.values():
                                if _pid_is_alive(p):
                                    try:
                                        os.kill(p, signal.SIGKILL)
                                    except OSError:
                                        pass

                    self.assertNotEqual(rc, 0, "interrupted runner must exit non-zero")
                    self.assertEqual(rc, 128 + int(sig))
                    self.assertLess(elapsed, 5.0, f"runner hung for {elapsed:.2f}s after {sig.name}")

                    deadline = time.monotonic() + 2.0
                    while time.monotonic() < deadline and any(_pid_is_alive(p) for p in pids.values()):
                        time.sleep(0.05)
                    survivors = {k: v for k, v in pids.items() if _pid_is_alive(v)}
                    self.assertEqual(survivors, {}, f"orphan processes survived {sig.name}: {survivors}")

                    leaked = [p.name for p in fake_tmp.iterdir() if p.name.startswith("botagent-it-parallel-")]
                    self.assertEqual(leaked, [], f"leaked temp dirs after {sig.name}: {leaked}")

    @unittest.skipIf(os.name == "nt", "POSIX double-signal rmtree and SIGTERM+SIGINT cleanup test")
    def test_posix_double_signal_during_rmtree_and_sigterm_sigint_clean_temp_root(self):
        cases = (
            ("rmtree-double-sigterm-w2", 2, 2500, signal.SIGTERM, signal.SIGTERM, 0.015),
            ("rmtree-double-sigterm-w1", 1, 2500, signal.SIGTERM, signal.SIGTERM, 0.015),
            ("sigterm-then-sigint-w1", 1, 0, signal.SIGTERM, signal.SIGINT, 0.010),
            ("sigterm-then-sigint-w2", 2, 0, signal.SIGTERM, signal.SIGINT, 0.010),
        )
        for label, workers, file_count, first_sig, second_sig, gap_s in cases:
            with self.subTest(case=label):
                with tempfile.TemporaryDirectory() as tmp:
                    tmp_path = Path(tmp)
                    fake_bin = tmp_path / "bin"
                    fake_tmp = tmp_path / "runner-tmp"
                    pid_dir = tmp_path / "pids"
                    fake_bin.mkdir()
                    fake_tmp.mkdir()
                    pid_dir.mkdir()
                    fake_harness = tmp_path / "harness.dll"
                    fake_headless = tmp_path / "headless.dll"
                    fake_harness.write_bytes(b"")
                    fake_headless.write_bytes(b"")

                    fake_dotnet = fake_bin / "dotnet"
                    fake_dotnet.write_text(
                        textwrap.dedent(
                            f"""\
                            #!{sys.executable}
                            import os, pathlib, subprocess, sys, time
                            idx = os.environ.get("BOTAGENT_IT_WORKER_INDEX", "0")
                            it_root = pathlib.Path(os.environ["BOTAGENT_IT_TEMP_ROOT"])
                            if {file_count} > 0:
                                bulk = it_root / f"bulk-{{idx}}"
                                bulk.mkdir(parents=True, exist_ok=True)
                                for i in range({file_count}):
                                    (bulk / f"f{{i}}.tmp").write_bytes(b"x")
                            grandchild = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)"])
                            target = pathlib.Path({str(pid_dir)!r}) / f"worker-{{idx}}.pid"
                            staging = target.with_suffix(".tmp")
                            staging.write_text(
                                f"worker-{{idx}}={{os.getpid()}}\\ngrandchild-{{idx}}={{grandchild.pid}}\\n",
                                encoding="utf-8",
                            )
                            os.replace(staging, target)
                            time.sleep(60)
                            """
                        ),
                        encoding="utf-8",
                    )
                    fake_dotnet.chmod(fake_dotnet.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)

                    env = dict(os.environ)
                    env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
                    env["TMPDIR"] = str(fake_tmp)
                    env["TEMP"] = str(fake_tmp)
                    env["TMP"] = str(fake_tmp)

                    pids: dict[str, int] = {}
                    with subprocess.Popen(
                        [
                            sys.executable,
                            str(RUNNER_PATH),
                            "--harness-dll", str(fake_harness),
                            "--headless-dll", str(fake_headless),
                            "--scenarios", "s1,s3",
                            "--workers", str(workers),
                            "--timeout-seconds", "60",
                        ],
                        env=env,
                        stdout=subprocess.PIPE,
                        stderr=subprocess.PIPE,
                    ) as proc:
                        try:
                            pids = _wait_for_pids(pid_dir, expected_count=workers * 2, timeout=20.0)
                            sent_at = time.monotonic()
                            proc.send_signal(first_sig)
                            time.sleep(gap_s)
                            if proc.poll() is None:
                                try:
                                    proc.send_signal(second_sig)
                                except ProcessLookupError:
                                    pass
                            rc = proc.wait(timeout=15.0)
                            elapsed = time.monotonic() - sent_at
                        finally:
                            if proc.poll() is None:
                                proc.kill()
                                proc.wait(timeout=5.0)
                            for p in pids.values():
                                if _pid_is_alive(p):
                                    try:
                                        os.kill(p, signal.SIGKILL)
                                    except OSError:
                                        pass

                    self.assertEqual(rc, 128 + int(first_sig), f"{label}: unexpected exit code {rc}")
                    self.assertLess(elapsed, 10.0, f"{label}: runner hung for {elapsed:.2f}s")
                    deadline = time.monotonic() + 2.0
                    while time.monotonic() < deadline and any(_pid_is_alive(p) for p in pids.values()):
                        time.sleep(0.05)
                    survivors = {k: v for k, v in pids.items() if _pid_is_alive(v)}
                    self.assertEqual(survivors, {}, f"{label}: orphan processes survived: {survivors}")
                    leaked = [p.name for p in fake_tmp.iterdir() if p.name.startswith("botagent-it-parallel-")]
                    self.assertEqual(leaked, [], f"{label}: leaked temp dirs: {leaked}")

    @unittest.skipUnless(os.name == "nt", "Windows CTRL_BREAK_EVENT process-tree cleanup test")
    def test_windows_ctrl_break_kills_worker_trees_and_cleans_temp_root(self):
        for workers in (2, 1):
            with self.subTest(workers=workers):
                with tempfile.TemporaryDirectory() as tmp:
                    tmp_path = Path(tmp)
                    fake_tmp = tmp_path / "runner-tmp"
                    pid_dir = tmp_path / "pids"
                    fake_tmp.mkdir()
                    pid_dir.mkdir()
                    fake_harness = tmp_path / "harness.dll"
                    fake_headless = tmp_path / "headless.dll"
                    fake_harness.write_bytes(b"")
                    fake_headless.write_bytes(b"")

                    fake_worker = tmp_path / "fake_worker.py"
                    fake_worker.write_text(
                        textwrap.dedent(
                            f"""\
                            import os, pathlib, subprocess, sys, time
                            idx = os.environ.get("BOTAGENT_IT_WORKER_INDEX", "0")
                            grandchild = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)"])
                            target = pathlib.Path({str(pid_dir)!r}) / f"worker-{{idx}}.pid"
                            staging = target.with_suffix(".tmp")
                            staging.write_text(
                                f"worker-{{idx}}={{os.getpid()}}\\ngrandchild-{{idx}}={{grandchild.pid}}\\n",
                                encoding="utf-8",
                            )
                            os.replace(staging, target)
                            time.sleep(60)
                            """
                        ),
                        encoding="utf-8",
                    )

                    driver = tmp_path / "driver.py"
                    driver.write_text(
                        textwrap.dedent(
                            f"""\
                            import importlib.util, subprocess, sys
                            spec = importlib.util.spec_from_file_location("run_parallel", {str(RUNNER_PATH)!r})
                            mod = importlib.util.module_from_spec(spec)
                            sys.modules["run_parallel"] = mod
                            spec.loader.exec_module(mod)
                            real_popen = subprocess.Popen
                            def patched_popen(cmd, *args, **kwargs):
                                if isinstance(cmd, list) and cmd and cmd[0] == "dotnet":
                                    return real_popen([sys.executable, {str(fake_worker)!r}], *args, **kwargs)
                                return real_popen(cmd, *args, **kwargs)
                            subprocess.Popen = patched_popen
                            raise SystemExit(mod.main(sys.argv[1:]))
                            """
                        ),
                        encoding="utf-8",
                    )

                    env = dict(os.environ)
                    env["TMPDIR"] = str(fake_tmp)
                    env["TEMP"] = str(fake_tmp)
                    env["TMP"] = str(fake_tmp)

                    pids: dict[str, int] = {}
                    with subprocess.Popen(
                        [
                            sys.executable,
                            str(driver),
                            "--harness-dll", str(fake_harness),
                            "--headless-dll", str(fake_headless),
                            "--scenarios", "s1,s3",
                            "--workers", str(workers),
                            "--timeout-seconds", "60",
                        ],
                        env=env,
                        stdout=subprocess.PIPE,
                        stderr=subprocess.PIPE,
                        creationflags=subprocess.CREATE_NEW_PROCESS_GROUP,
                    ) as proc:
                        try:
                            pids = _wait_for_pids(pid_dir, expected_count=workers * 2)
                            sent_at = time.monotonic()
                            os.kill(proc.pid, signal.CTRL_BREAK_EVENT)
                            rc = proc.wait(timeout=12.0)
                            elapsed = time.monotonic() - sent_at
                        finally:
                            if proc.poll() is None:
                                subprocess.run(
                                    ["taskkill", "/T", "/F", "/PID", str(proc.pid)],
                                    stdout=subprocess.DEVNULL,
                                    stderr=subprocess.DEVNULL,
                                    check=False,
                                )
                                proc.wait(timeout=5.0)
                            for p in pids.values():
                                if _pid_is_alive(p):
                                    subprocess.run(
                                        ["taskkill", "/T", "/F", "/PID", str(p)],
                                        stdout=subprocess.DEVNULL,
                                        stderr=subprocess.DEVNULL,
                                        check=False,
                                    )

                    self.assertNotEqual(rc, 0, "interrupted runner must exit non-zero")
                    self.assertLess(elapsed, 8.0, f"runner hung for {elapsed:.2f}s after CTRL_BREAK_EVENT")
                    survivors = {k: v for k, v in pids.items() if _pid_is_alive(v)}
                    self.assertEqual(survivors, {}, f"orphan processes survived CTRL_BREAK_EVENT: {survivors}")
                    leaked = [p.name for p in fake_tmp.iterdir() if p.name.startswith("botagent-it-parallel-")]
                    self.assertEqual(leaked, [], f"leaked temp dirs after CTRL_BREAK_EVENT: {leaked}")

    @unittest.skipUnless(os.name == "nt", "Windows consecutive CTRL_BREAK_EVENT cleanup test")
    def test_windows_double_ctrl_break_kills_worker_trees_and_cleans_temp_root(self):
        cases = (
            (1, 0.02),
            (1, 0.05),
            (1, 0.10),
            (2, 0.05),
        )
        expected_rc = 128 + int(getattr(signal, "SIGBREAK", 21))
        for workers, gap_s in cases:
            with self.subTest(workers=workers, gap_ms=int(gap_s * 1000)):
                with tempfile.TemporaryDirectory() as tmp:
                    tmp_path = Path(tmp)
                    fake_tmp = tmp_path / "runner-tmp"
                    pid_dir = tmp_path / "pids"
                    fake_tmp.mkdir()
                    pid_dir.mkdir()
                    fake_harness = tmp_path / "harness.dll"
                    fake_headless = tmp_path / "headless.dll"
                    fake_harness.write_bytes(b"")
                    fake_headless.write_bytes(b"")

                    fake_worker = tmp_path / "fake_worker.py"
                    fake_worker.write_text(
                        textwrap.dedent(
                            f"""\
                            import os, pathlib, subprocess, sys, time
                            idx = os.environ.get("BOTAGENT_IT_WORKER_INDEX", "0")
                            grandchild = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)"])
                            target = pathlib.Path({str(pid_dir)!r}) / f"worker-{{idx}}.pid"
                            staging = target.with_suffix(".tmp")
                            staging.write_text(
                                f"worker-{{idx}}={{os.getpid()}}\\ngrandchild-{{idx}}={{grandchild.pid}}\\n",
                                encoding="utf-8",
                            )
                            os.replace(staging, target)
                            time.sleep(60)
                            """
                        ),
                        encoding="utf-8",
                    )

                    driver = tmp_path / "driver.py"
                    driver.write_text(
                        textwrap.dedent(
                            f"""\
                            import importlib.util, subprocess, sys
                            spec = importlib.util.spec_from_file_location("run_parallel", {str(RUNNER_PATH)!r})
                            mod = importlib.util.module_from_spec(spec)
                            sys.modules["run_parallel"] = mod
                            spec.loader.exec_module(mod)
                            real_popen = subprocess.Popen
                            def patched_popen(cmd, *args, **kwargs):
                                if isinstance(cmd, list) and cmd and cmd[0] == "dotnet":
                                    return real_popen([sys.executable, {str(fake_worker)!r}], *args, **kwargs)
                                return real_popen(cmd, *args, **kwargs)
                            subprocess.Popen = patched_popen
                            raise SystemExit(mod.main(sys.argv[1:]))
                            """
                        ),
                        encoding="utf-8",
                    )

                    env = dict(os.environ)
                    env["TMPDIR"] = str(fake_tmp)
                    env["TEMP"] = str(fake_tmp)
                    env["TMP"] = str(fake_tmp)

                    pids: dict[str, int] = {}
                    stderr_text = ""
                    with subprocess.Popen(
                        [
                            sys.executable,
                            str(driver),
                            "--harness-dll", str(fake_harness),
                            "--headless-dll", str(fake_headless),
                            "--scenarios", "s1,s3",
                            "--workers", str(workers),
                            "--timeout-seconds", "60",
                        ],
                        env=env,
                        stdout=subprocess.PIPE,
                        stderr=subprocess.PIPE,
                        creationflags=subprocess.CREATE_NEW_PROCESS_GROUP,
                    ) as proc:
                        try:
                            pids = _wait_for_pids(pid_dir, expected_count=workers * 2)
                            sent_at = time.monotonic()
                            os.kill(proc.pid, signal.CTRL_BREAK_EVENT)
                            time.sleep(gap_s)
                            if proc.poll() is None:
                                try:
                                    os.kill(proc.pid, signal.CTRL_BREAK_EVENT)
                                except OSError:
                                    pass
                            rc = proc.wait(timeout=15.0)
                            elapsed = time.monotonic() - sent_at
                            stderr_text = (proc.stderr.read() if proc.stderr else b"").decode("utf-8", errors="replace")
                        finally:
                            if proc.poll() is None:
                                subprocess.run(
                                    ["taskkill", "/T", "/F", "/PID", str(proc.pid)],
                                    stdout=subprocess.DEVNULL,
                                    stderr=subprocess.DEVNULL,
                                    check=False,
                                )
                                proc.wait(timeout=5.0)
                            for p in pids.values():
                                if _pid_is_alive(p):
                                    subprocess.run(
                                        ["taskkill", "/T", "/F", "/PID", str(p)],
                                        stdout=subprocess.DEVNULL,
                                        stderr=subprocess.DEVNULL,
                                        check=False,
                                    )

                    self.assertEqual(rc, expected_rc, f"unexpected rc={rc}, stderr={stderr_text!r}")
                    self.assertLess(elapsed, 10.0, f"runner hung for {elapsed:.2f}s after double CTRL_BREAK_EVENT")
                    self.assertNotIn("WARNING:", stderr_text)
                    survivors = {k: v for k, v in pids.items() if _pid_is_alive(v)}
                    self.assertEqual(survivors, {}, f"orphan processes survived double CTRL_BREAK_EVENT: {survivors}")
                    leaked = [p.name for p in fake_tmp.iterdir() if p.name.startswith("botagent-it-parallel-")]
                    self.assertEqual(leaked, [], f"leaked temp dirs after double CTRL_BREAK_EVENT: {leaked}")

    def test_step_summary_diagnostics_and_outcome_classification(self) -> None:
        r_ok = runner.WorkerResult(0, 2, ["s1"], 0, False, 1.5, log_text="PRIVATE_CHAT_SHOULD_NEVER_APPEAR", matched=1, passed=10, failed=0, port_probe_passed=3, port_probe_failed=0)
        r_fail = runner.WorkerResult(1, 2, ["s3"], 1, False, 2.0, log_text="PRIVATE_TOKEN_SHOULD_NEVER_APPEAR", matched=1, passed=4, failed=1, port_probe_passed=3, port_probe_failed=0)
        r_timeout = runner.WorkerResult(1, 2, ["s3"], -9, True, 10.0, log_text="")

        self.assertEqual(runner.classify_outcome([r_ok], []), "passed")
        self.assertEqual(runner.classify_outcome([r_ok, r_fail], ["worker 1/2: reported failed=1"]), "test_failure")
        self.assertEqual(runner.classify_outcome([r_ok, r_timeout], ["worker 1/2: timed out"]), "timeout")
        self.assertEqual(runner.classify_outcome([r_ok], ["missing functions"]), "coverage_violation")
        self.assertEqual(runner.classify_outcome([], ["sig"], interrupted_signum=15), "signal_interrupt")

        with tempfile.TemporaryDirectory() as tmp:
            summary_path = Path(tmp) / "summary.md"
            env_patch = {
                "GITHUB_RUN_ID": "99999",
                "GITHUB_RUN_ATTEMPT": "1",
                "GITHUB_SHA": "abcdef0123456789abcdef0123456789abcdef01",
            }
            with patch.dict(os.environ, env_patch, clear=False):
                runner.write_step_summary(
                    str(summary_path),
                    group_name="Core & Chat (S1-S17)",
                    workers=2,
                    scenarios_count=2,
                    functions_count=2,
                    scenario_passed=14,
                    scenario_failed=1,
                    port_probe_passed=6,
                    total_passed=14,
                    total_failed=1,
                    wall_duration=2.1,
                    worker_sum_duration=3.5,
                    outcome="test_failure",
                    violations_count=2,
                    results=[r_ok, r_fail],
                )
            text = summary_path.read_text(encoding="utf-8")
            self.assertIn("Core & Chat (S1-S17)", text)
            self.assertIn("`99999` / `1`", text)
            self.assertIn("`abcdef012345`", text)
            self.assertIn("`test_failure` (`violations=2`)", text)
            self.assertIn("`0/2`", text)
            self.assertIn("`1/2`", text)
            # Anonymous summary must never leak raw worker stdout/chat content.
            self.assertNotIn("PRIVATE_CHAT_SHOULD_NEVER_APPEAR", text)
            self.assertNotIn("PRIVATE_TOKEN_SHOULD_NEVER_APPEAR", text)

            # Empty summary path is a safe no-op
            runner.write_step_summary(
                "",
                group_name="Core",
                workers=1,
                scenarios_count=1,
                functions_count=1,
                scenario_passed=1,
                scenario_failed=0,
                port_probe_passed=3,
                total_passed=4,
                total_failed=0,
                wall_duration=1.0,
                worker_sum_duration=1.0,
                outcome="passed",
                violations_count=0,
                results=[],
            )


if __name__ == "__main__":
    unittest.main(verbosity=2)
