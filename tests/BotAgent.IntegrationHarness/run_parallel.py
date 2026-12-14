#!/usr/bin/env python3
"""Bounded multi-process runner for BotAgent.IntegrationHarness.

Splits a scenario list deterministically across isolated child Harness processes
(disjoint modulo port partitions, dedicated temp roots, non-interleaved logs) and
fails closed on any non-zero exit, timeout, count mismatch, or coverage drift.
"""
from __future__ import annotations

import argparse
from collections import Counter
import concurrent.futures
from dataclasses import dataclass, field
import json
import math
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
import uuid

SCENARIO_ID_RE = re.compile(r"^s[0-9]+$")
METRIC_RE = re.compile(
    r"^\[IT-METRIC\]\s+id=(s[0-9]+)\s+fn=([A-Za-z0-9_]+)\s+elapsed_ms=(\d+)\s+passed=(\d+)\s+failed=(\d+)\s*$"
)
SUMMARY_RE = re.compile(
    r"^\[IT-SUMMARY\]\s+matched=(\d+)\s+passed=(\d+)\s+failed=(\d+)\s+port_probe_passed=(\d+)\s+port_probe_failed=(\d+)\s*$"
)
LEGACY_SUMMARY_RE = re.compile(r"^通过\s+(\d+)，失败\s+(\d+)\s*$")

# BotAgent.IntegrationHarness itself scrubs retired legacy prefixes before spawning child host processes.
AMBIENT_STRIP_PREFIXES = ("BOTAGENT_", "OPENAI_", "MINIMAX_", "TTS_", "HARNESS_")
AMBIENT_KEEP_BOTAGENT = frozenset({"BOTAGENT_OFFICIAL_PLUGINS_DIR", "BOTAGENT_OFFICIAL_RELEASES_ROOT"})
MAX_WORKERS = 8


@dataclass(frozen=True)
class ScenarioMetric:
    scenario_id: str
    function_name: str
    elapsed_ms: int
    passed: int
    failed: int


@dataclass
class WorkerResult:
    worker_index: int
    worker_count: int
    assigned_scenarios: list[str]
    returncode: int
    timed_out: bool
    duration_seconds: float
    log_text: str
    metrics: list[ScenarioMetric] = field(default_factory=list)
    matched: int | None = None
    passed: int | None = None
    failed: int | None = None
    port_probe_passed: int | None = None
    port_probe_failed: int | None = None
    legacy_passed: int | None = None
    legacy_failed: int | None = None
    summary_count: int = 0
    legacy_summary_count: int = 0


class _SignalInterrupt(BaseException):
    def __init__(self, signum: int) -> None:
        super().__init__(f"interrupted by signal {signum}")
        self.signum = signum


class _ActiveProcessRegistry:
    """Tracks live worker subprocesses so signal/error teardown kills every process tree cleanly."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._stop_event = threading.Event()
        self._aborted = False
        self._abort_signal: int | None = None
        self._entries: dict[int, tuple[subprocess.Popen[bytes], threading.Lock]] = {}

    def is_aborted(self) -> bool:
        return self._aborted

    def wait_stop(self, timeout: float) -> bool:
        return self._stop_event.wait(timeout)

    def register(self, proc: subprocess.Popen[bytes]) -> threading.Lock | None:
        with self._lock:
            if self._aborted:
                return None
            proc_lock = threading.Lock()
            self._entries[id(proc)] = (proc, proc_lock)
            return proc_lock

    def unregister(self, proc: subprocess.Popen[bytes]) -> None:
        with self._lock:
            self._entries.pop(id(proc), None)

    def abort_all(self, signum: int | None = None) -> list[int]:
        with self._lock:
            self._aborted = True
            if self._abort_signal is None and signum is not None:
                self._abort_signal = signum
            snapshot = list(self._entries.values())
            self._stop_event.set()
        survivors: list[int] = []
        for proc, proc_lock in snapshot:
            with proc_lock:
                if proc.poll() is None:
                    _kill_process_tree(proc)
                    _reap_process(proc, timeout=5.0)
                if proc.poll() is None:
                    survivors.append(proc.pid)
        return survivors


def parse_scenarios(raw: str) -> list[str]:
    if not isinstance(raw, str) or not raw.strip():
        raise ValueError("scenarios must be a non-empty comma-separated list of s<N> IDs")
    seen: set[str] = set()
    ordered: list[str] = []
    for part in raw.split(","):
        token = part.strip().lower()
        if not token:
            raise ValueError(f"empty scenario entry in list: {raw!r}")
        if not SCENARIO_ID_RE.fullmatch(token):
            raise ValueError(f"invalid scenario ID {token!r}; expected s<digits>")
        if token in seen:
            raise ValueError(f"duplicate scenario ID {token!r}")
        seen.add(token)
        ordered.append(token)
    return ordered


def load_manifest(path: Path) -> dict[str, list[str]]:
    if not path.is_file():
        raise ValueError(f"scenario manifest not found: {path}")
    mapping: dict[str, list[str]] = {}
    for lineno, raw in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        line = raw.strip()
        if not line:
            continue
        parts = line.split("\t")
        if len(parts) != 2:
            raise ValueError(f"malformed manifest line {lineno}: {raw!r}")
        sid, fn = parts[0].strip().lower(), parts[1].strip()
        if not SCENARIO_ID_RE.fullmatch(sid) or not fn:
            raise ValueError(f"invalid manifest entry at line {lineno}: {raw!r}")
        mapping.setdefault(sid, []).append(fn)
    if not mapping:
        raise ValueError(f"scenario manifest is empty: {path}")
    return mapping


def expected_functions(scenarios: list[str], manifest: dict[str, list[str]]) -> list[tuple[str, str]]:
    expected: list[tuple[str, str]] = []
    missing = [sid for sid in scenarios if sid not in manifest]
    if missing:
        raise ValueError("scenarios missing from manifest: " + ",".join(missing))
    for sid in scenarios:
        for fn in manifest[sid]:
            expected.append((sid, fn))
    return expected


def load_weights(path: Path | None) -> dict[str, float]:
    if path is None:
        return {}
    if not path.is_file():
        raise ValueError(f"weights file not found: {path}")
    data = json.loads(path.read_text(encoding="utf-8"))
    if isinstance(data, dict) and "weights" in data and isinstance(data["weights"], dict):
        data = data["weights"]
    if not isinstance(data, dict):
        raise ValueError("weights JSON must be an object mapping scenario IDs to positive numbers")
    weights: dict[str, float] = {}
    for key, value in data.items():
        sid = str(key).strip().lower()
        if not SCENARIO_ID_RE.fullmatch(sid):
            raise ValueError(f"invalid scenario ID in weights: {key!r}")
        if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value) or value <= 0:
            raise ValueError(f"invalid weight for {sid}: {value!r}")
        weights[sid] = float(value)
    return weights


def partition_scenarios(
    scenarios: list[str],
    workers: int,
    weights: dict[str, float] | None = None,
) -> list[list[str]]:
    if isinstance(workers, bool) or not isinstance(workers, int) or workers < 1 or workers > MAX_WORKERS:
        raise ValueError(f"workers must be an integer in 1..{MAX_WORKERS}, got {workers!r}")
    if not scenarios:
        raise ValueError("cannot partition an empty scenario list")
    # Re-validate uniqueness even if called programmatically.
    if len(set(scenarios)) != len(scenarios):
        raise ValueError("duplicate scenario IDs passed to partition_scenarios")

    shard_count = min(workers, len(scenarios))
    if shard_count == 1:
        return [list(scenarios)]

    weight_map = weights or {}
    order_index = {sid: idx for idx, sid in enumerate(scenarios)}
    ranked = sorted(scenarios, key=lambda sid: (-weight_map.get(sid, 1.0), order_index[sid]))

    shards: list[list[str]] = [[] for _ in range(shard_count)]
    loads: list[float] = [0.0 for _ in range(shard_count)]
    for sid in ranked:
        target = min(range(shard_count), key=lambda i: (loads[i], len(shards[i]), i))
        shards[target].append(sid)
        loads[target] += weight_map.get(sid, 1.0)

    # Restore original declaration order within each shard for deterministic execution.
    for shard in shards:
        shard.sort(key=lambda sid: order_index[sid])

    flattened = [sid for shard in shards for sid in shard]
    if any(not shard for shard in shards) or Counter(flattened) != Counter(scenarios):
        raise AssertionError("internal partition invariant violation")
    return shards


def parse_worker_output(result: WorkerResult) -> None:
    metrics: list[ScenarioMetric] = []
    result.matched = None
    result.passed = None
    result.failed = None
    result.port_probe_passed = None
    result.port_probe_failed = None
    result.legacy_passed = None
    result.legacy_failed = None
    result.summary_count = 0
    result.legacy_summary_count = 0
    # Anchor telemetry parsing to column 0: never strip leading whitespace or split on Unicode separators.
    for raw_line in result.log_text.split("\n"):
        line = raw_line.rstrip("\r")
        m = METRIC_RE.match(line)
        if m:
            metrics.append(
                ScenarioMetric(
                    scenario_id=m.group(1).lower(),
                    function_name=m.group(2),
                    elapsed_ms=int(m.group(3)),
                    passed=int(m.group(4)),
                    failed=int(m.group(5)),
                )
            )
            continue
        s = SUMMARY_RE.match(line)
        if s:
            result.summary_count += 1
            if result.summary_count == 1:
                result.matched = int(s.group(1))
                result.passed = int(s.group(2))
                result.failed = int(s.group(3))
                result.port_probe_passed = int(s.group(4))
                result.port_probe_failed = int(s.group(5))
            continue
        legacy = LEGACY_SUMMARY_RE.match(line)
        if legacy:
            result.legacy_summary_count += 1
            if result.legacy_summary_count == 1:
                result.legacy_passed = int(legacy.group(1))
                result.legacy_failed = int(legacy.group(2))
    result.metrics = metrics


def validate_results(
    requested: list[str],
    expected_fns: list[tuple[str, str]] | None,
    results: list[WorkerResult],
) -> list[str]:
    errors: list[str] = []
    if not results:
        return ["no worker results recorded"]

    executed_pairs: list[tuple[str, str]] = []
    executed_ids: set[str] = set()

    for res in results:
        prefix = f"worker {res.worker_index}/{res.worker_count}"
        if res.timed_out:
            errors.append(f"{prefix}: timed out after {res.duration_seconds:.1f}s")
        if res.returncode != 0:
            errors.append(f"{prefix}: non-zero exit code {res.returncode}")
        if res.summary_count == 0 or res.matched is None or res.passed is None or res.failed is None:
            errors.append(f"{prefix}: missing [IT-SUMMARY] line")
        else:
            if res.summary_count > 1:
                errors.append(f"{prefix}: duplicate [IT-SUMMARY] lines (count={res.summary_count})")
            if res.legacy_summary_count == 0:
                errors.append(f"{prefix}: missing legacy summary line")
            elif res.legacy_summary_count > 1:
                errors.append(f"{prefix}: duplicate legacy summary lines (count={res.legacy_summary_count})")
            if res.failed != 0:
                errors.append(f"{prefix}: reported failed={res.failed}")
            if res.passed <= 0 or res.matched <= 0:
                errors.append(f"{prefix}: zero-execution guard triggered (matched={res.matched}, passed={res.passed})")
            if res.legacy_summary_count == 1 and (res.legacy_passed != res.passed or res.legacy_failed != res.failed):
                errors.append(
                    f"{prefix}: summary mismatch (legacy={res.legacy_passed}/{res.legacy_failed}, "
                    f"structured={res.passed}/{res.failed})"
                )
            metric_passed = sum(m.passed for m in res.metrics)
            metric_failed = sum(m.failed for m in res.metrics)
            if res.port_probe_passed is None or res.port_probe_failed is None:
                errors.append(f"{prefix}: missing port probe counters")
            else:
                if res.port_probe_passed <= 0:
                    errors.append(
                        f"{prefix}: zero port-probe assertions guard triggered "
                        f"(port_probe_passed={res.port_probe_passed})"
                    )
                if metric_passed + res.port_probe_passed != res.passed:
                    errors.append(
                        f"{prefix}: metric passed sum ({metric_passed}) + port_probe ({res.port_probe_passed}) "
                        f"!= summary passed ({res.passed})"
                    )
                if metric_failed + res.port_probe_failed != res.failed:
                    errors.append(
                        f"{prefix}: metric failed sum ({metric_failed}) + port_probe ({res.port_probe_failed}) "
                        f"!= summary failed ({res.failed})"
                    )
                if res.port_probe_failed != 0:
                    errors.append(f"{prefix}: port probe failed ({res.port_probe_failed})")
            if len(res.metrics) != res.matched:
                errors.append(f"{prefix}: metric line count ({len(res.metrics)}) != matched ({res.matched})")

        worker_ids = {m.scenario_id for m in res.metrics}
        assigned_set = set(res.assigned_scenarios)
        if worker_ids != assigned_set:
            missing = sorted(assigned_set - worker_ids)
            extra = sorted(worker_ids - assigned_set)
            errors.append(f"{prefix}: assigned/executed ID mismatch (missing={missing}, extra={extra})")

        for metric in res.metrics:
            if metric.passed <= 0:
                errors.append(
                    f"{prefix}: scenario {metric.scenario_id} ({metric.function_name}) "
                    f"zero-assertion guard triggered (passed={metric.passed})"
                )
            if metric.failed != 0:
                errors.append(f"{prefix}: scenario {metric.scenario_id} ({metric.function_name}) failed={metric.failed}")
            executed_ids.add(metric.scenario_id)
            executed_pairs.append((metric.scenario_id, metric.function_name))

    requested_set = set(requested)
    if executed_ids != requested_set:
        missing = sorted(requested_set - executed_ids)
        extra = sorted(executed_ids - requested_set)
        errors.append(f"aggregate scenario coverage mismatch (missing={missing}, extra={extra})")

    pair_counts = Counter(executed_pairs)
    duplicates = sorted(pair for pair, count in pair_counts.items() if count > 1)
    if duplicates:
        errors.append(f"duplicate scenario function execution detected: {duplicates}")

    if expected_fns is not None:
        expected_counts = Counter(expected_fns)
        if pair_counts != expected_counts:
            missing_fns = sorted((expected_counts - pair_counts).elements())
            extra_fns = sorted((pair_counts - expected_counts).elements())
            errors.append(f"manifest function coverage mismatch (missing={missing_fns}, extra={extra_fns})")

    return errors


def build_worker_env(
    base_env: dict[str, str],
    headless_dll: Path,
    shard_scenarios: list[str],
    worker_index: int,
    worker_count: int,
    worker_root: Path,
) -> dict[str, str]:
    env: dict[str, str] = {}
    for key, value in base_env.items():
        upper = key.upper()
        if upper == "HEALTH_PORT":
            continue
        if any(upper.startswith(prefix) for prefix in AMBIENT_STRIP_PREFIXES):
            if upper not in AMBIENT_KEEP_BOTAGENT:
                continue
        env[key] = value

    it_data = worker_root / "it-data"
    os_tmp = worker_root / "os-tmp"
    it_data.mkdir(parents=True, exist_ok=True)
    os_tmp.mkdir(parents=True, exist_ok=True)

    env["BOTAGENT_HEADLESS_DLL"] = str(headless_dll)
    env["BOTAGENT_IT_ONLY"] = ",".join(shard_scenarios)
    env["BOTAGENT_IT_WORKER_INDEX"] = str(worker_index)
    env["BOTAGENT_IT_WORKER_COUNT"] = str(worker_count)
    env["BOTAGENT_IT_TEMP_ROOT"] = str(it_data)
    env["TEMP"] = str(os_tmp)
    env["TMP"] = str(os_tmp)
    env["TMPDIR"] = str(os_tmp)
    return env


def _kill_process_tree(proc: subprocess.Popen[bytes]) -> None:
    if os.name == "nt":
        # Isolate taskkill in its own process group so a second CTRL_BREAK_EVENT
        # delivered to the runner's group cannot terminate taskkill mid-cleanup.
        creationflags = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
        for attempt in range(2):
            try:
                subprocess.run(
                    ["taskkill", "/T", "/F", "/PID", str(proc.pid)],
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    check=False,
                    timeout=15,
                    creationflags=creationflags,
                )
            except Exception:
                pass
            _reap_process(proc, timeout=2.0)
            if proc.poll() is not None:
                return
            if attempt == 0:
                time.sleep(0.05)
        try:
            proc.kill()
        except Exception:
            pass
        return

    try:
        os.killpg(proc.pid, signal.SIGKILL)
    except Exception:
        try:
            proc.kill()
        except Exception:
            pass


def _reap_process(proc: subprocess.Popen[bytes], timeout: float = 10.0) -> int:
    try:
        return proc.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        return proc.returncode if proc.returncode is not None else -9


def _cleanup_temp_root(run_temp_root: Path) -> None:
    # Safety guard: only delete freshly created directories matching our unique prefix.
    if not run_temp_root.name.startswith("botagent-it-parallel-") or not run_temp_root.exists():
        return
    for attempt in range(5):
        try:
            shutil.rmtree(run_temp_root)
            return
        except OSError:
            if attempt < 4:
                time.sleep(0.1)
    shutil.rmtree(run_temp_root, ignore_errors=True)


def run_worker(
    harness_dll: Path,
    headless_dll: Path,
    shard_scenarios: list[str],
    worker_index: int,
    worker_count: int,
    run_temp_root: Path,
    timeout_seconds: float,
    base_env: dict[str, str],
    registry: _ActiveProcessRegistry | None = None,
) -> WorkerResult:
    started = time.monotonic()
    if registry is not None and registry.is_aborted():
        return WorkerResult(
            worker_index=worker_index,
            worker_count=worker_count,
            assigned_scenarios=list(shard_scenarios),
            returncode=-15,
            timed_out=False,
            duration_seconds=0.0,
            log_text="",
        )

    worker_root = run_temp_root / f"worker-{worker_index}"
    worker_root.mkdir(parents=True, exist_ok=True)
    log_path = worker_root / "output.log"
    env = build_worker_env(base_env, headless_dll, shard_scenarios, worker_index, worker_count, worker_root)
    cmd = ["dotnet", str(harness_dll)]

    popen_kwargs: dict[str, object] = {
        "env": env,
        "stdin": subprocess.DEVNULL,
    }
    if os.name == "nt":
        popen_kwargs["creationflags"] = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
    else:
        popen_kwargs["start_new_session"] = True

    timed_out = False
    returncode = -1
    deadline = started + timeout_seconds
    with log_path.open("wb") as log_file:
        proc: subprocess.Popen[bytes] | None = None
        proc_lock: threading.Lock | None = None
        try:
            proc = subprocess.Popen(cmd, stdout=log_file, stderr=subprocess.STDOUT, **popen_kwargs)
            if registry is not None:
                proc_lock = registry.register(proc)
                if proc_lock is None:
                    _kill_process_tree(proc)
                    returncode = _reap_process(proc)
                    duration = time.monotonic() - started
                    return WorkerResult(
                        worker_index=worker_index,
                        worker_count=worker_count,
                        assigned_scenarios=list(shard_scenarios),
                        returncode=returncode,
                        timed_out=False,
                        duration_seconds=duration,
                        log_text="",
                    )
            else:
                proc_lock = threading.Lock()

            while True:
                with proc_lock:
                    rc = proc.poll()
                if rc is not None:
                    returncode = rc
                    break
                if registry is not None and registry.is_aborted():
                    with proc_lock:
                        if proc.poll() is None:
                            _kill_process_tree(proc)
                        returncode = _reap_process(proc)
                    break
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    timed_out = True
                    with proc_lock:
                        if proc.poll() is None:
                            _kill_process_tree(proc)
                        returncode = _reap_process(proc)
                    break
                slice_wait = min(0.05, remaining)
                if registry is not None:
                    registry.wait_stop(slice_wait)
                else:
                    time.sleep(slice_wait)
        except BaseException:
            if proc is not None:
                lock = proc_lock if proc_lock is not None else threading.Lock()
                with lock:
                    if proc.poll() is None:
                        _kill_process_tree(proc)
                    _reap_process(proc)
            raise
        finally:
            if registry is not None and proc is not None and proc.poll() is not None:
                registry.unregister(proc)

    duration = time.monotonic() - started
    if registry is not None and registry.is_aborted():
        return WorkerResult(
            worker_index=worker_index,
            worker_count=worker_count,
            assigned_scenarios=list(shard_scenarios),
            returncode=returncode,
            timed_out=timed_out,
            duration_seconds=duration,
            log_text="",
        )
    log_text = log_path.read_text(encoding="utf-8", errors="replace") if log_path.is_file() else ""
    result = WorkerResult(
        worker_index=worker_index,
        worker_count=worker_count,
        assigned_scenarios=list(shard_scenarios),
        returncode=returncode,
        timed_out=timed_out,
        duration_seconds=duration,
        log_text=log_text,
    )
    parse_worker_output(result)
    return result


def classify_outcome(
    results: list[WorkerResult],
    errors: list[str],
    interrupted_signum: int | None = None,
) -> str:
    if interrupted_signum is not None:
        return "signal_interrupt"
    if not errors:
        return "passed"
    if any(r.timed_out for r in results):
        return "timeout"
    if any(r.returncode != 0 or (r.failed or 0) > 0 for r in results):
        return "test_failure"
    return "coverage_violation"


def write_step_summary(
    summary_path: str | None,
    *,
    group_name: str,
    workers: int,
    scenarios_count: int,
    functions_count: int,
    scenario_passed: int,
    scenario_failed: int,
    port_probe_passed: int,
    total_passed: int,
    total_failed: int,
    wall_duration: float,
    worker_sum_duration: float,
    outcome: str,
    violations_count: int,
    results: list[WorkerResult],
) -> None:
    if not summary_path:
        return
    clean_group = re.sub(r"[\r\n|`]", " ", group_name).strip() or "all"
    run_id = os.environ.get("GITHUB_RUN_ID", "-")
    run_attempt = os.environ.get("GITHUB_RUN_ATTEMPT", "-")
    raw_sha = os.environ.get("GITHUB_SHA", "")
    short_sha = raw_sha[:12] if re.fullmatch(r"[0-9a-fA-F]{12,40}", raw_sha) else "-"
    lines = [
        f"### Synthetic Integration Summary ({clean_group})",
        "",
        "| Field | Value |",
        "| :--- | :--- |",
        f"| Run / Attempt | `{run_id}` / `{run_attempt}` |",
        f"| Commit | `{short_sha}` |",
        f"| Outcome | `{outcome}` (`violations={violations_count}`) |",
        f"| Coverage | `{scenarios_count}` scenarios / `{functions_count}` functions (`workers={workers}`) |",
        f"| Assertions | `scenario={scenario_passed}/{scenario_failed}`, `port_probe={port_probe_passed}`, `total={total_passed}/{total_failed}` |",
        f"| Duration | `wall={wall_duration:.2f}s`, `worker_sum={worker_sum_duration:.2f}s` |",
    ]
    if results:
        lines.extend(["", "| Worker | Exit | Timeout | IDs | Functions | Passed | Failed | Duration |", "| :--- | ---: | :---: | ---: | ---: | ---: | ---: | ---: |"])
        for r in results:
            lines.append(
                f"| `{r.worker_index}/{r.worker_count}` | `{r.returncode}` | `{r.timed_out}` | "
                f"`{len(r.assigned_scenarios)}` | `{len(r.metrics)}` | `{r.passed}` | `{r.failed}` | `{r.duration_seconds:.2f}s` |"
            )
    target = Path(summary_path)
    target.parent.mkdir(parents=True, exist_ok=True)
    with target.open("a", encoding="utf-8", newline="\n") as fh:
        fh.write("\n".join(lines) + "\n\n")


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run BotAgent.IntegrationHarness across isolated parallel workers.")
    parser.add_argument(
        "--harness-dll",
        default="tests/BotAgent.IntegrationHarness/bin/Release/net10.0/BotAgent.IntegrationHarness.dll",
        help="Path to built BotAgent.IntegrationHarness.dll",
    )
    parser.add_argument(
        "--headless-dll",
        default=None,
        help="Path to built BotAgent.Headless.dll (defaults to BOTAGENT_HEADLESS_DLL or Release path)",
    )
    parser.add_argument(
        "--scenarios",
        default=None,
        help="Comma-separated scenario IDs (defaults to BOTAGENT_IT_ONLY)",
    )
    parser.add_argument(
        "--all-from-manifest",
        action="store_true",
        help="Run all scenarios registered in --manifest when --scenarios/BOTAGENT_IT_ONLY is omitted",
    )
    parser.add_argument(
        "--manifest",
        default=None,
        help="Path to scenario-functions.tsv for exact registered-function coverage verification",
    )
    parser.add_argument(
        "--weights",
        default=None,
        help="Optional JSON file mapping scenario IDs to measured durations for LPT balancing",
    )
    parser.add_argument(
        "--workers",
        type=int,
        default=2,
        help="Number of concurrent Harness processes (1..8, default 2; use 1 for serial baseline)",
    )
    parser.add_argument(
        "--timeout-seconds",
        type=float,
        default=1200.0,
        help="Per-worker hard timeout in seconds (default 1200)",
    )
    parser.add_argument(
        "--summary-json",
        default=None,
        help="Optional path to write structured JSON execution telemetry",
    )
    parser.add_argument(
        "--step-summary",
        default=None,
        help="Optional Markdown file (e.g. GITHUB_STEP_SUMMARY) to append anonymous diagnostics",
    )
    parser.add_argument(
        "--group-name",
        default=None,
        help="Optional group label for step summary diagnostics (defaults to BOTAGENT_IT_GROUP)",
    )
    parser.add_argument(
        "--keep-temp",
        action="store_true",
        help="Keep per-worker temporary directories after exit",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

    args = parse_args(sys.argv[1:] if argv is None else argv)
    try:
        if not math.isfinite(args.timeout_seconds) or args.timeout_seconds <= 0:
            raise ValueError(f"--timeout-seconds must be > 0, got {args.timeout_seconds!r}")

        harness_dll = Path(args.harness_dll).resolve()
        if not harness_dll.is_file():
            raise ValueError(f"harness DLL not found: {harness_dll}")

        raw_headless = args.headless_dll or os.environ.get("BOTAGENT_HEADLESS_DLL") or "src/BotAgent.Headless/bin/Release/net10.0/BotAgent.Headless.dll"
        headless_dll = Path(raw_headless).resolve()
        if not headless_dll.is_file():
            raise ValueError(f"headless DLL not found: {headless_dll}")

        manifest: dict[str, list[str]] | None = None
        if args.manifest:
            manifest = load_manifest(Path(args.manifest).resolve())

        raw_scenarios = args.scenarios if args.scenarios is not None else os.environ.get("BOTAGENT_IT_ONLY")
        if raw_scenarios is None or raw_scenarios == "":
            if args.all_from_manifest:
                if manifest is None:
                    raise ValueError("--all-from-manifest requires --manifest")
                scenarios = list(manifest.keys())
            else:
                raise ValueError("scenarios required via --scenarios, BOTAGENT_IT_ONLY, or --all-from-manifest")
        else:
            scenarios = parse_scenarios(raw_scenarios)

        expected_fns = expected_functions(scenarios, manifest) if manifest is not None else None
        weights = load_weights(Path(args.weights).resolve()) if args.weights else {}
        shards = partition_scenarios(scenarios, args.workers, weights)
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2

    run_temp_root = Path(tempfile.gettempdir()) / f"botagent-it-parallel-{uuid.uuid4().hex[:12]}"
    base_env = dict(os.environ)
    registry = _ActiveProcessRegistry()

    cleanup_started = False
    interrupt_raised = False
    interrupted_signum: int | None = None
    previous_handlers: list[tuple[int, object]] = []
    if threading.current_thread() is threading.main_thread():
        handled_signals: list[int] = [signal.SIGINT]
        for sig_name in ("SIGTERM", "SIGBREAK"):
            sig_val = getattr(signal, sig_name, None)
            if sig_val is not None:
                handled_signals.append(sig_val)

        def _handle_signal(signum: int, _frame: object) -> None:
            nonlocal interrupted_signum, interrupt_raised
            if interrupted_signum is None:
                interrupted_signum = signum
            if not cleanup_started and not interrupt_raised:
                interrupt_raised = True
                raise _SignalInterrupt(signum)

        for sig_val in handled_signals:
            try:
                prev = signal.getsignal(sig_val)
                signal.signal(sig_val, _handle_signal)
                previous_handlers.append((sig_val, prev))
            except (OSError, ValueError):
                pass

    wall_start = time.monotonic()
    results: list[WorkerResult] = []
    interrupted_rc: int | None = None
    try:
        run_temp_root.mkdir(parents=True, exist_ok=True)
        print(
            f"[parallel-it] scenarios={len(scenarios)} workers={len(shards)} "
            f"timeout={args.timeout_seconds:.0f}s harness={harness_dll.name}",
            flush=True,
        )
        for idx, shard in enumerate(shards):
            est = sum(weights.get(s, 1.0) for s in shard)
            print(f"[parallel-it] shard {idx}/{len(shards)} ({len(shard)} ids, est={est:.1f}s): {','.join(shard)}", flush=True)

        # Always run workers off the main thread (even when workers=1) so OS signals
        # delivered to the main thread cannot interrupt Popen/register or taskkill/reap.
        pool = concurrent.futures.ThreadPoolExecutor(max_workers=len(shards))
        futures: list[concurrent.futures.Future[WorkerResult]] = []
        pending: set[concurrent.futures.Future[WorkerResult]] = set()
        try:
            for idx, shard in enumerate(shards):
                futures.append(
                    pool.submit(
                        run_worker,
                        harness_dll,
                        headless_dll,
                        shard,
                        idx,
                        len(shards),
                        run_temp_root,
                        args.timeout_seconds,
                        base_env,
                        registry=registry,
                    )
                )
            pending = set(futures)
            while pending:
                done, pending = concurrent.futures.wait(pending, timeout=0.2)
                for fut in done:
                    results.append(fut.result())
        finally:
            if pending or interrupted_signum is not None or len(results) < len(futures):
                cleanup_started = True
                registry.abort_all(interrupted_signum)
                for fut in futures:
                    fut.cancel()
                if futures:
                    concurrent.futures.wait(futures, timeout=15.0)
                pool.shutdown(wait=False, cancel_futures=True)
            else:
                pool.shutdown(wait=True)
    except (_SignalInterrupt, KeyboardInterrupt) as exc:
        cleanup_started = True
        sig = exc.signum if isinstance(exc, _SignalInterrupt) else (interrupted_signum or int(signal.SIGINT))
        survivors = registry.abort_all(sig)
        interrupted_rc = 128 + int(sig)
        if survivors:
            print(
                f"[parallel-it] interrupted by signal {sig}; WARNING: failed to confirm termination of worker PIDs {survivors}",
                file=sys.stderr,
                flush=True,
            )
        else:
            print(
                f"[parallel-it] interrupted by signal {sig}; terminated active worker process trees",
                file=sys.stderr,
                flush=True,
            )
    finally:
        cleanup_started = True
        try:
            registry.abort_all(interrupted_signum)
            if not args.keep_temp:
                _cleanup_temp_root(run_temp_root)
        finally:
            # On signal-triggered exit, switch to kernel-level SIG_IGN so CPython's
            # interpreter teardown (_PySignal_Fini) cannot revert a Python handler to
            # SIG_DFL and let a trailing signal hijack the 128+sig exit code.
            if interrupted_signum is None:
                for sig_val, prev in previous_handlers:
                    try:
                        signal.signal(sig_val, prev)
                    except (OSError, ValueError):
                        pass
            else:
                for sig_val, _prev in previous_handlers:
                    try:
                        signal.signal(sig_val, signal.SIG_IGN)
                    except (OSError, ValueError):
                        pass

    group_name = args.group_name or os.environ.get("BOTAGENT_IT_GROUP") or "all"

    if interrupted_rc is not None:
        write_step_summary(
            args.step_summary,
            group_name=group_name,
            workers=len(shards),
            scenarios_count=len(scenarios),
            functions_count=0,
            scenario_passed=0,
            scenario_failed=0,
            port_probe_passed=0,
            total_passed=0,
            total_failed=0,
            wall_duration=time.monotonic() - wall_start,
            worker_sum_duration=0.0,
            outcome=classify_outcome([], ["signal_interrupt"], interrupted_signum=interrupted_signum or (interrupted_rc - 128)),
            violations_count=1,
            results=[],
        )
        return interrupted_rc
    if interrupted_signum is not None:
        print(
            f"[parallel-it] interrupted by signal {interrupted_signum} during cleanup",
            file=sys.stderr,
            flush=True,
        )
        write_step_summary(
            args.step_summary,
            group_name=group_name,
            workers=len(shards),
            scenarios_count=len(scenarios),
            functions_count=0,
            scenario_passed=0,
            scenario_failed=0,
            port_probe_passed=0,
            total_passed=0,
            total_failed=0,
            wall_duration=time.monotonic() - wall_start,
            worker_sum_duration=0.0,
            outcome=classify_outcome([], ["signal_interrupt"], interrupted_signum=interrupted_signum),
            violations_count=1,
            results=[],
        )
        return 128 + int(interrupted_signum)

    wall_duration = time.monotonic() - wall_start
    results.sort(key=lambda r: r.worker_index)

    for res in results:
        status = "PASS" if res.returncode == 0 and not res.timed_out else f"FAIL(exit={res.returncode},timeout={res.timed_out})"
        print(
            f"\n================ [worker {res.worker_index}/{res.worker_count}] {status} "
            f"({res.duration_seconds:.2f}s, ids={len(res.assigned_scenarios)}, "
            f"passed={res.passed}, failed={res.failed}) ================\n{res.log_text}",
            flush=True,
        )

    errors = validate_results(scenarios, expected_fns, results)

    all_metrics = [m for res in results for m in res.metrics]
    scenario_passed = sum(m.passed for m in all_metrics)
    scenario_failed = sum(m.failed for m in all_metrics)
    port_probe_passed = sum(res.port_probe_passed or 0 for res in results)
    port_probe_failed = sum(res.port_probe_failed or 0 for res in results)
    total_passed = sum(res.passed or 0 for res in results)
    total_failed = sum(res.failed or 0 for res in results)
    sum_worker_duration = sum(res.duration_seconds for res in results)

    print("\n================ [parallel-it summary] ================", flush=True)
    for res in results:
        print(
            f"  worker {res.worker_index}/{res.worker_count}: exit={res.returncode} "
            f"duration={res.duration_seconds:.2f}s ids={len(res.assigned_scenarios)} "
            f"fns={len(res.metrics)} passed={res.passed} failed={res.failed}",
            flush=True,
        )
    slowest = sorted(all_metrics, key=lambda m: -m.elapsed_ms)[:10]
    if slowest:
        print("  top slowest functions:", flush=True)
        for m in slowest:
            print(f"    {m.scenario_id} {m.function_name}: {m.elapsed_ms / 1000.0:.2f}s (passed={m.passed}, failed={m.failed})", flush=True)

    print(
        f"[PARALLEL-IT-SUMMARY] wall_s={wall_duration:.2f} worker_sum_s={sum_worker_duration:.2f} "
        f"workers={len(shards)} scenarios={len(scenarios)} functions={len(all_metrics)} "
        f"scenario_passed={scenario_passed} scenario_failed={scenario_failed} "
        f"port_probe_passed={port_probe_passed} port_probe_failed={port_probe_failed} "
        f"total_passed={total_passed} total_failed={total_failed} violations={len(errors)}",
        flush=True,
    )

    outcome = classify_outcome(results, errors)
    write_step_summary(
        args.step_summary,
        group_name=group_name,
        workers=len(shards),
        scenarios_count=len(scenarios),
        functions_count=len(all_metrics),
        scenario_passed=scenario_passed,
        scenario_failed=scenario_failed,
        port_probe_passed=port_probe_passed,
        total_passed=total_passed,
        total_failed=total_failed,
        wall_duration=wall_duration,
        worker_sum_duration=sum_worker_duration,
        outcome=outcome,
        violations_count=len(errors),
        results=results,
    )

    if args.summary_json:
        summary_payload = {
            "wall_seconds": round(wall_duration, 3),
            "worker_sum_seconds": round(sum_worker_duration, 3),
            "workers": len(shards),
            "scenarios_requested": scenarios,
            "functions_executed": len(all_metrics),
            "scenario_passed": scenario_passed,
            "scenario_failed": scenario_failed,
            "port_probe_passed": port_probe_passed,
            "port_probe_failed": port_probe_failed,
            "total_passed": total_passed,
            "total_failed": total_failed,
            "violations": errors,
            "worker_results": [
                {
                    "worker_index": r.worker_index,
                    "worker_count": r.worker_count,
                    "assigned_scenarios": r.assigned_scenarios,
                    "returncode": r.returncode,
                    "timed_out": r.timed_out,
                    "duration_seconds": round(r.duration_seconds, 3),
                    "matched": r.matched,
                    "passed": r.passed,
                    "failed": r.failed,
                    "port_probe_passed": r.port_probe_passed,
                    "port_probe_failed": r.port_probe_failed,
                }
                for r in results
            ],
            "metrics": [
                {
                    "id": m.scenario_id,
                    "fn": m.function_name,
                    "elapsed_ms": m.elapsed_ms,
                    "passed": m.passed,
                    "failed": m.failed,
                }
                for m in all_metrics
            ],
        }
        out_path = Path(args.summary_json)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(summary_payload, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    if errors:
        print("FAILURES:", file=sys.stderr)
        for err in errors:
            print(f"  - {err}", file=sys.stderr)
        return 1

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
