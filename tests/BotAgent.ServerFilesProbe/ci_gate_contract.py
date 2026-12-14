"""Exercise the actual CD gate with synthetic Actions responses only."""
import ast
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import yaml


ROOT = Path(__file__).resolve().parents[2]
NAMES = (
    'Build and synthetic probes', 'Official delivery recovery on Windows', 'Web build and browser tests',
    'Browser end-to-end (chromium)', 'Browser end-to-end (firefox)', 'Browser end-to-end (chromium-rate-limit)',
    'Browser end-to-end (webkit)', 'Browser end-to-end (webkit shard 1/3)', 'Browser end-to-end (webkit shard 2/3)',
    'Browser end-to-end (webkit shard 3/3)', 'Synthetic integration test (Core & Chat (S1-S17))',
    'Synthetic integration test (Media & Tools (S18-S31))',
    'Synthetic integration test (Governance & Multi-Platform (S32-S55))',
)


class WorkflowLoader(yaml.BaseLoader):
    def construct_mapping(self, node, deep=False):
        mapping = super().construct_mapping(node, deep)
        if len(mapping) != len(node.value):
            raise ValueError('Duplicate workflow key')
        return mapping


def workflow(name):
    return yaml.load((ROOT / '.github/workflows' / name).read_text(encoding='utf-8'), Loader=WorkflowLoader)


def gate_script(cd):
    step, = [row for row in cd['jobs']['verify-ci-gate']['steps'] if row['name'].startswith('Wait for CI workflow')]
    match = re.fullmatch(r"set -euo pipefail\npython3 - <<'PY'\n(.+)\nPY\n?", step['run'], re.S)
    if not match or step.get('shell') != 'bash':
        raise ValueError('Missing executable CD gate')
    return match[1]


def workflow_names():
    names = []
    for job in workflow('ci.yml')['jobs'].values():
        matrix = job.get('strategy', {}).get('matrix')
        if matrix is None:
            rows = [{}]
        elif set(matrix) == {'include'}:
            rows = matrix['include']
        elif set(matrix) == {'shard'}:
            rows = [{'shard': shard} for shard in matrix['shard']]
        else:
            raise ValueError('Unsupported matrix')
        for row in rows:
            names.append(re.sub(r'\$\{\{ matrix\.(\w+) \}\}', lambda match: row[match[1]], job['name']))
    script = gate_script(workflow('cd.yml'))
    assignment, = [node for node in ast.parse(script).body if isinstance(node, ast.Assign)
                   and any(isinstance(target, ast.Name) and target.id == 'expected_jobs' for target in node.targets)]
    expected = ast.literal_eval(assignment.value)
    if not isinstance(expected, set) or len(assignment.value.elts) != len(expected):
        raise ValueError('Ambiguous CD job names')
    return names, expected


SHA = 'a' * 40
REPO = 'example/project'
RUN = dict(id=27, run_attempt=2, run_number=7, path='.github/workflows/ci.yml', head_sha=SHA, head_branch='v1',
           repository={'full_name': REPO}, head_repository={'full_name': REPO}, event='push',
           status='completed', conclusion='success')
JOBS = [dict(name=name, head_sha=SHA, head_branch='v1', run_id=27, run_attempt=2,
             status='completed', conclusion='success') for name in NAMES]


class CiGateTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.script = compile(gate_script(workflow('cd.yml')), 'cd.yml', 'exec')

    def test_workflow_names(self):
        names, expected = workflow_names()
        self.assertCountEqual(names, NAMES)
        self.assertCountEqual(expected, NAMES)

    def gate(self, runs=(RUN,), jobs=JOBS, run_total=None, job_total=None, refresh=None):
        pages = iter([runs, runs if refresh is None else refresh])

        def api(command, **kwargs):
            self.assertEqual(command[:2], ['gh', 'api'])
            if command[2] == f'repos/{REPO}/actions/workflows/ci.yml/runs?head_sha={SHA}&event=push&per_page=100':
                rows = next(pages)
                return json.dumps(dict(workflow_runs=rows, total_count=len(rows) if run_total is None else run_total))
            self.assertEqual(command[2], f'repos/{REPO}/actions/runs/27/attempts/2/jobs?per_page=100')
            return json.dumps(dict(jobs=jobs, total_count=len(jobs) if job_total is None else job_total))

        env = dict(GITHUB_REPOSITORY=REPO, GITHUB_REF_NAME='v1', GITHUB_SHA=SHA)
        with (patch.dict(os.environ, env, clear=True), patch('subprocess.check_output', side_effect=api),
              patch('time.monotonic', side_effect=[0, 1, 2200]), patch('time.sleep'),
              self.assertRaises(SystemExit) as result):
            exec(self.script, {})
        return result.exception.code

    def test_complete_latest_attempt_and_separate_refs(self):
        self.assertEqual(self.gate([RUN, dict(RUN, id=28, run_number=8, head_branch='main')]), 0)
        self.assertEqual(self.gate(jobs=JOBS + [dict(JOBS[0], name='extra')]), 0)
        self.assertNotEqual(self.gate([RUN, dict(RUN, id=28, run_number=8, status='queued')]), 0)
        for refresh in ([], [dict(RUN, run_attempt=3)], [dict(RUN, id=28, run_number=8)]):
            self.assertNotEqual(self.gate(refresh=refresh), 0)

    def test_missing_duplicate_or_truncated(self):
        for index in range(len(JOBS)):
            self.assertNotEqual(self.gate(jobs=JOBS[:index] + JOBS[index+1:]), 0)
        self.assertNotEqual(self.gate(jobs=JOBS + JOBS[:1]), 0)
        self.assertNotEqual(self.gate([RUN, RUN]), 0)
        self.assertNotEqual(self.gate(run_total=101), 0)
        self.assertNotEqual(self.gate(job_total=101), 0)

    def test_untrusted_identity_or_result(self):
        for key, value in [('event', 'pull_request'), ('path', 'other.yml'), ('head_repository', {'full_name': 'x/y'}),
                           ('repository', {'full_name': 'x/y'}), ('head_branch', 'main'), ('head_sha', 'b'*40)]:
            self.assertNotEqual(self.gate([dict(RUN, **{key: value})]), 0)
        for key, value in [('run_attempt', 1), ('run_id', 28), ('head_sha', 'b'*40), ('head_branch', 'dev'),
                           ('status', 'queued')]:
            self.assertNotEqual(self.gate(jobs=[dict(JOBS[0], **{key: value}), *JOBS[1:]]), 0)
        for result in ('skipped', 'neutral', 'cancelled', 'failure', None):
            self.assertNotEqual(self.gate([dict(RUN, conclusion=result)]), 0)
            self.assertNotEqual(self.gate(jobs=JOBS + [dict(JOBS[0], name='extra', conclusion=result)]), 0)

    def test_adaptive_tail_polling_and_outputs_and_summary(self):
        running = dict(RUN, status='in_progress', conclusion=None)
        pages = iter([[], [running], [running], [RUN], [RUN]])
        sleeps = []

        def api(command, **kwargs):
            if command[2].startswith(f'repos/{REPO}/actions/workflows/ci.yml/runs'):
                rows = next(pages)
                return json.dumps(dict(workflow_runs=rows, total_count=len(rows)))
            return json.dumps(dict(jobs=JOBS, total_count=len(JOBS)))

        with tempfile.TemporaryDirectory() as tmp:
            out_path = Path(tmp) / 'github-output.txt'
            summary_path = Path(tmp) / 'step-summary.md'
            env = dict(
                GITHUB_REPOSITORY=REPO,
                GITHUB_REF_NAME='v1',
                GITHUB_SHA=SHA,
                CD_MODE='release',
                GITHUB_OUTPUT=str(out_path),
                GITHUB_STEP_SUMMARY=str(summary_path),
            )
            # start_ts=0; iter1 now=5 (run is None -> 10s); iter2 now=60 (<180 -> 20s);
            # iter3 now=200 (>=180 tail -> 10s); iter4 now=210 (completed -> pass)
            with (patch.dict(os.environ, env, clear=True), patch('subprocess.check_output', side_effect=api),
                  patch('time.monotonic', side_effect=[0, 5, 60, 200, 210]),
                  patch('time.sleep', side_effect=sleeps.append),
                  self.assertRaises(SystemExit) as result):
                exec(self.script, {})

            self.assertEqual(result.exception.code, 0)
            self.assertEqual(sleeps, [10, 20, 10])
            out_text = out_path.read_text(encoding='utf-8')
            self.assertIn('ci_run_id=27\n', out_text)
            self.assertIn('ci_run_attempt=2\n', out_text)
            summary_text = summary_path.read_text(encoding='utf-8')
            self.assertIn('`passed`', summary_text)
            self.assertIn('`13/13`', summary_text)
            self.assertIn(f'`{SHA[:12]}`', summary_text)

    def test_transient_api_backoff_and_fail_closed_cap(self):
        # Transient errors recover with exponential backoff (10, 20, 40)
        calls = {'n': 0}
        sleeps = []

        def recovering_api(command, **kwargs):
            calls['n'] += 1
            if calls['n'] <= 3:
                raise subprocess.CalledProcessError(1, command, output='HTTP 429 rate limit')
            if command[2].startswith(f'repos/{REPO}/actions/workflows/ci.yml/runs'):
                return json.dumps(dict(workflow_runs=[RUN], total_count=1))
            return json.dumps(dict(jobs=JOBS, total_count=len(JOBS)))

        env = dict(GITHUB_REPOSITORY=REPO, GITHUB_REF_NAME='v1', GITHUB_SHA=SHA)
        with (patch.dict(os.environ, env, clear=True), patch('subprocess.check_output', side_effect=recovering_api),
              patch('time.monotonic', side_effect=[0, 1, 12, 33, 74]),
              patch('time.sleep', side_effect=sleeps.append),
              self.assertRaises(SystemExit) as ok_res):
            exec(self.script, {})
        self.assertEqual(ok_res.exception.code, 0)
        self.assertEqual(sleeps, [10, 20, 40])

        # 5 consecutive API errors fail-closed and record api_error in step summary
        sleeps_fail = []
        with tempfile.TemporaryDirectory() as tmp:
            summary_path = Path(tmp) / 'step-summary.md'
            env_fail = dict(env, GITHUB_STEP_SUMMARY=str(summary_path))
            with (patch.dict(os.environ, env_fail, clear=True),
                  patch('subprocess.check_output', side_effect=subprocess.TimeoutExpired(['gh', 'api'], 30)),
                  patch('time.monotonic', side_effect=[0, 1, 12, 33, 74, 140]),
                  patch('time.sleep', side_effect=sleeps_fail.append),
                  self.assertRaises(SystemExit) as fail_res):
                exec(self.script, {})
            self.assertNotEqual(fail_res.exception.code, 0)
            self.assertEqual(sleeps_fail, [10, 20, 40, 60])
            self.assertIn('`api_error`', summary_path.read_text(encoding='utf-8'))
