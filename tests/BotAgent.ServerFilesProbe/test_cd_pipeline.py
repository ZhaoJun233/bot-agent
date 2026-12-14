#!/usr/bin/env python3
"""Offline synthetic tests for build/package-release.py and tools/deploy-remote.py."""
from __future__ import annotations

import contextlib
import hashlib
import http.server
import importlib.util
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tarfile
import tempfile
import threading
import unittest
import urllib.error

from ci_gate_contract import CiGateTests
from cd_release_contract import ReleaseTests, PolicyTests
from cd_cleanup_contract import CleanupContract


REPO_ROOT = Path(__file__).resolve().parents[2]
PACKAGE_SCRIPT = REPO_ROOT / 'build' / 'package-release.py'
DEPLOY_SCRIPT = REPO_ROOT / 'tools' / 'deploy-remote.py'
VERIFY_WEB_SH = REPO_ROOT / 'tools' / 'verify-web-deploy.sh'


FAKE_DOCKER_TEMPLATE = r'''#!/usr/bin/env python3
import json
import os
from pathlib import Path
import sys

state_file = Path(os.environ['FAKE_DOCKER_STATE'])
state = json.loads(state_file.read_text(encoding='utf-8'))
args = sys.argv[1:]
app = state.get('app', 'botagent-bot')
protected = state.get('protected', 'botagent-napcat')
project = state.get('project', 'botagent')
service = state.get('service', 'botagent')
repository = state.get('repository', 'botagent-agent')

def save():
    state_file.write_text(json.dumps(state), encoding='utf-8')

state.setdefault('calls', []).append(args)
save()
if protected in args and args[:2] != ['inspect', '--format']:
    sys.exit(92)

if args[:2] == ['inspect', '--format']:
    fmt = args[2]
    target = args[3]
    if target == protected:
        if state.get('napcat_missing'):
            sys.exit(1)
        assert all(field in fmt for field in ('.Name', '.Id', '.State.StartedAt', '.RestartCount'))
        print('/' + protected, state['napcat_id'], int(state.get('drift', False) and state['active_mode'] == 'candidate'))
        sys.exit(0)
    if target == app:
        if 'Config.Labels' in fmt:
            print('/' + app, project, state.get('owner_service', service))
        elif '.Mounts' in fmt:
            print(json.dumps([dict(Destination='/data', Source=state.get('mount', state['runtime']), Type='bind', RW=True)]))
        elif '{{.Image}}' in fmt:
            print(state['bot_image'])
        elif 'NetworkSettings.Networks' in fmt:
            print(json.dumps({n: {} for n in state['bot_networks']}))
        elif 'State.Health.Status' in fmt:
            print(state['bot_health'])
        else:
            print(state['napcat_id'])
        sys.exit(0)

if args[:2] == ['image', 'inspect']:
    tag = args[4] if len(args) > 4 else args[-1]
    if tag in state['images']:
        print(state['images'][tag])
        sys.exit(0)
    sys.exit(1)

if args and args[0] == 'build':
    iid_idx = args.index('--iidfile')
    iid_path = Path(args[iid_idx + 1])
    tag = args[args.index('-t') + 1]
    new_id = 'sha256:' + ('b' * 64)
    state['images'][tag] = new_id
    iid_path.write_text(new_id, encoding='utf-8')
    save()
    sys.exit(0)

if args and args[0] == 'create':
    print('fake-container-1')
    sys.exit(0)

if args and args[0] == 'cp':
    dst = Path(args[2])
    dst.write_bytes(b'fake-dll-bytes')
    sys.exit(0)

if args and args[0] == 'tag':
    src, dst = args[1], args[2]
    resolved = state['images'].get(src, src)
    state['images'][dst] = resolved
    save()
    sys.exit(0)

if args[:1] == ['stop']:
    assert args[-1] == app
    if state.get('fail_stop'): sys.exit(32)
    state['bot_running'] = False
    save()
    sys.exit(0)

if args[:1] == ['start']:
    assert args[-1] == app
    state['bot_running'] = True
    save()
    sys.exit(0)

if args and args[0] == 'run':
    if '--check-plugin-state' in args:
        assert args[args.index('--volumes-from') + 1] == app + ':ro'
        mount = args[args.index('--mount') + 1]
        assert mount.endswith('candidate.dll,dst=/candidate.dll,readonly') and args[args.index('--candidate') + 1] == '/candidate.dll'
        host_file = Path(mount.split('src=', 1)[1].split(',dst=', 1)[0])
        assert host_file.is_file() and (os.name == 'nt' or host_file.stat().st_mode & 0o004)
        state['last_preflight_plugins_arg'] = args[args.index('--check-plugin-state') + 1]
        save()
        sys.exit(int(state.get('preflight_rc', 0)))
    sys.exit(0)

if args and args[0] == 'compose':
    state.setdefault('compose_calls', []).append(args)
    assert args[args.index('-p') + 1] == project
    assert os.environ['BOTAGENT_DEPLOY_APP_CONTAINER'] == app and os.environ['BOTAGENT_DEPLOY_IMAGE_REPOSITORY'] == repository
    assert os.environ['COMPOSE_REMOVE_ORPHANS'] == '0'
    if 'config' in args:
        print(json.dumps({'name': project, 'services': {service: {'container_name': state.get('config_container', app),
                                                                  'volumes': [dict(type='bind', source=state.get('runtime', ''), target='/data')],
                                                                  'image': repository + ':latest'}}}))
        sys.exit(0)
    if 'up' in args:
        assert args[-1] == service and '--no-deps' in args and '--no-build' in args and '--pull' in args
        state['bot_image'] = state['images'][repository + ':latest']
        # Simulate compose dropping external network unless reattached.
        state['bot_networks'] = ['botagent']
        state['bot_running'] = True
        if state['bot_image'].endswith('b' * 16):
            state['active_mode'] = 'candidate'
            with Path(state['candidate_log']).open('a', encoding='utf-8') as stream:
                stream.write('ERROR synthetic candidate fault\n')
            if state.get('fail_candidate_health'):
                state['bot_health'] = 'running unhealthy'
            else:
                state['bot_health'] = 'running healthy'
        else:
            state['active_mode'] = 'rollback'
            state['bot_health'] = 'running healthy'
    save()
    sys.exit(0)

if args[:2] == ['network', 'connect']:
    assert args[-1] == app
    net = args[2]
    if net not in state['bot_networks']:
        state['bot_networks'].append(net)
    save()
    sys.exit(0)

if args and args[0] == 'images':
    repo_filter = args[1] if len(args) > 1 and not args[1].startswith('-') else ''
    fmt = args[args.index('--format') + 1] if '--format' in args else ''
    for tag, img_id in sorted(state['images'].items()):
        repo = tag.rsplit(':', 1)[0] if ':' in tag else ''
        if not repo_filter or repo == repo_filter:
            print(f'{tag}\t{img_id}' if '{{.ID}}' in fmt else tag)
    sys.exit(0)

if args and args[0] == 'rmi':
    target = args[1]
    if target in state.get('fail_rmi_tags', []):
        sys.stderr.write(f'in-use: {target}\n')
        sys.exit(1)
    state['images'].pop(target, None)
    state.setdefault('removed_tags', []).append(target)
    save()
    sys.exit(0)

if args == ['rm', '-f', 'fake-container-1']:
    sys.exit(0)

sys.exit(93)
'''


FAKE_VERIFY_WEB = r'''#!/usr/bin/env python3
import os
from pathlib import Path
import sys

web_dir = Path(sys.argv[2])
site_host = sys.argv[3]
assert (web_dir / 'index.html').is_file(), 'missing index.html'
assert site_host == os.environ['EXPECTED_SITE_HOST']
if os.environ.get('FAIL_VERIFY_WEB') == '1':
    sys.exit(1)
sys.exit(0)
'''


class _MockServerHandler(http.server.BaseHTTPRequestHandler):
    server_version = 'MockCD/1.0'

    def log_message(self, format, *args):
        return

    def do_GET(self):
        cfg = self.server.cfg  # type: ignore[attr-defined]
        state = json.loads(Path(cfg['state_file']).read_text(encoding='utf-8'))
        if self.path == '/healthz':
            if state.get('active_mode') == 'candidate' and cfg.get('fail_healthz'):
                self.send_response(500)
                self.end_headers()
                self.wfile.write(b'{"status":"error"}')
                return
            self.send_response(200)
            self.send_header('Content-Type', 'application/json')
            self.end_headers()
            version = cfg.get(state.get('active_mode') + '_version', cfg['expected_version'])
            self.wfile.write(json.dumps({'status': 'ok', 'version': version}).encode('utf-8'))
            return
        if self.path == '/readyz':
            self.send_response(200)
            self.send_header('Content-Type', 'application/json')
            self.end_headers()
            self.wfile.write(b'{"ready":true,"onebot":"connected"}')
            return
        if self.path.startswith('/web/assets/__botagent_cd_missing__'):
            cookie = self.headers.get('Cookie', '')
            if cookie == cfg['cookie']:
                self.send_response(404)
                self.end_headers()
                return
            self.send_response(303)
            self.send_header('Cache-Control', 'no-store')
            self.end_headers()
            return
        if self.path.startswith('/web/assets/'):
            if cfg.get('bad_unauth_200'):
                self.send_response(200)
                self.end_headers()
                self.wfile.write(b'/* bad */')
                return
            self.send_response(303)
            self.send_header('Cache-Control', 'no-store')
            self.end_headers()
            return
        self.send_response(404)
        self.end_headers()


def _make_synthetic_repo(root: Path, version: str = '1.5.0') -> tuple[Path, Path, Path, Path]:
    (root / 'build').mkdir(parents=True, exist_ok=True)
    (root / 'Directory.Build.props').write_text(f'<Project><PropertyGroup><Version>{version}</Version></PropertyGroup></Project>\n', encoding='utf-8')
    (root / 'CHANGELOG.md').write_text(f'# Changelog\n\n## [Unreleased]\n\n## [{version}] - 2026-11-27\n\n- Test release.\n', encoding='utf-8')
    (root / 'Dockerfile.app').write_text('FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:' + ('0' * 64) + '\n', encoding='utf-8')
    shutil.copyfile(REPO_ROOT / 'build' / 'release-install.template.md', root / 'build' / 'release-install.template.md')

    app_dir = root / 'prebuilt-app'
    app_dir.mkdir()
    (app_dir / 'BotAgent.Headless.dll').write_bytes(b'dll')
    (app_dir / 'BotAgent.Headless').write_bytes(b'bin')

    web_dir = root / 'prebuilt-web'
    (web_dir / 'assets').mkdir(parents=True)
    (web_dir / 'index.html').write_text('<!doctype html><script type="module" src="/web/assets/app-1234.js"></script>', encoding='utf-8')
    (web_dir / 'assets' / 'app-1234.js').write_text('console.log("ok");', encoding='utf-8')

    sdk_dir = root / 'prebuilt-sdk'
    sdk_dir.mkdir()
    for sdk_dll in (
        'BotAgent.Core.dll',
        'BotAgent.Plugin.Contracts.dll',
        'BotAgent.Quota.Contracts.dll',
        'BotAgent.Media.Contracts.dll',
        'BotAgent.Profiles.Contracts.dll',
        'BotAgent.Agent.Contracts.dll',
        'BotAgent.Conversation.Contracts.dll',
        'BotAgent.Platforms.Contracts.dll',
        'BotAgent.TestKit.dll',
    ):
        (sdk_dir / sdk_dll).write_bytes(b'sdk-dll')
    return root, app_dir, web_dir, sdk_dir


class CdPipelineTests(CleanupContract, unittest.TestCase):
    def test_package_release_deterministic_and_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory(prefix='cd-pkg-test-') as tmp:
            base = Path(tmp)
            src, app_dir, web_dir, sdk_dir = _make_synthetic_repo(base / 'repo', '1.5.0')
            out1 = base / 'out1'
            out2 = base / 'out2'
            common = [
                sys.executable,
                str(PACKAGE_SCRIPT),
                '--source', str(src),
                '--commit', 'a' * 40,
                '--tree', 'b' * 40,
                '--epoch', '1764200000',
                '--ref', 'refs/tags/v1.5.0',
                '--prebuilt-app', str(app_dir),
                '--prebuilt-web', str(web_dir),
                '--prebuilt-sdk', str(sdk_dir),
            ]
            subprocess.run([*common, '--output', str(out1)], check=True, capture_output=True)
            subprocess.run([*common, '--output', str(out2)], check=True, capture_output=True)

            sha1 = {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in (out1 / 'assets').iterdir()}
            sha2 = {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in (out2 / 'assets').iterdir()}
            self.assertEqual(sha1, sha2)
            self.assertEqual(len(sha1), 7)
            ReleaseTests.check_rebuilt(self, out1, out2)
            checksums = (out1 / 'assets' / 'SHA256SUMS.txt').read_bytes()
            self.assertNotIn(b'\r', checksums)
            self.assertEqual(len(checksums.splitlines()), 6)
            sdk_tar = out1 / 'assets' / 'botagent-v1.5.0-plugin-sdk.tar.gz'
            self.assertTrue(sdk_tar.is_file())
            with tarfile.open(sdk_tar, 'r:gz') as tar:
                names = set(tar.getnames())
                self.assertEqual(names, {
                    'BotAgent.Core.dll',
                    'BotAgent.Plugin.Contracts.dll',
                    'BotAgent.Quota.Contracts.dll',
                    'BotAgent.Media.Contracts.dll',
                    'BotAgent.Profiles.Contracts.dll',
                    'BotAgent.Agent.Contracts.dll',
                    'BotAgent.Conversation.Contracts.dll',
                    'BotAgent.Platforms.Contracts.dll',
                    'BotAgent.TestKit.dll',
                })

            # Tag mismatch must fail-closed.
            bad_tag = subprocess.run(
                [
                    sys.executable, str(PACKAGE_SCRIPT),
                    '--source', str(src), '--output', str(base / 'out-bad-tag'),
                    '--commit', 'a' * 40, '--tree', 'b' * 40, '--epoch', '1764200000',
                    '--ref', 'refs/tags/v9.9.9',
                    '--prebuilt-app', str(app_dir), '--prebuilt-web', str(web_dir), '--prebuilt-sdk', str(sdk_dir),
                ],
                capture_output=True, text=True,
            )
            self.assertNotEqual(bad_tag.returncode, 0)

            # Debug .pdb or TestKit leaked in app output must fail-closed.
            bad_app = base / 'bad-app'
            shutil.copytree(app_dir, bad_app)
            (bad_app / 'BotAgent.Headless.pdb').write_bytes(b'pdb')
            bad_pdb = subprocess.run(
                [
                    sys.executable, str(PACKAGE_SCRIPT),
                    '--source', str(src), '--output', str(base / 'out-bad-pdb'),
                    '--commit', 'a' * 40, '--tree', 'b' * 40, '--epoch', '1764200000',
                    '--ref', 'refs/tags/v1.5.0',
                    '--prebuilt-app', str(bad_app), '--prebuilt-web', str(web_dir), '--prebuilt-sdk', str(sdk_dir),
                ],
                capture_output=True, text=True,
            )
            self.assertNotEqual(bad_pdb.returncode, 0)

            leaked_app = base / 'leaked-app'
            shutil.copytree(app_dir, leaked_app)
            (leaked_app / 'nested').mkdir()
            (leaked_app / 'nested' / 'BotAgent.TestKit.dll').write_bytes(b'leak')
            bad_leak = subprocess.run(
                [
                    sys.executable, str(PACKAGE_SCRIPT),
                    '--source', str(src), '--output', str(base / 'out-bad-leak'),
                    '--commit', 'a' * 40, '--tree', 'b' * 40, '--epoch', '1764200000',
                    '--ref', 'refs/tags/v1.5.0',
                    '--prebuilt-app', str(leaked_app), '--prebuilt-web', str(web_dir), '--prebuilt-sdk', str(sdk_dir),
                ],
                capture_output=True, text=True,
            )
            self.assertNotEqual(bad_leak.returncode, 0)

            incomplete_sdk = base / 'incomplete-sdk'
            shutil.copytree(sdk_dir, incomplete_sdk)
            (incomplete_sdk / 'BotAgent.Quota.Contracts.dll').unlink()
            bad_sdk = subprocess.run(
                [
                    sys.executable, str(PACKAGE_SCRIPT),
                    '--source', str(src), '--output', str(base / 'out-bad-sdk'),
                    '--commit', 'a' * 40, '--tree', 'b' * 40, '--epoch', '1764200000',
                    '--ref', 'refs/tags/v1.5.0',
                    '--prebuilt-app', str(app_dir), '--prebuilt-web', str(web_dir), '--prebuilt-sdk', str(incomplete_sdk),
                ],
                capture_output=True, text=True,
            )
            self.assertNotEqual(bad_sdk.returncode, 0)

            # Web asset outside /web/ must fail-closed.
            bad_web = base / 'bad-web'
            shutil.copytree(web_dir, bad_web)
            (bad_web / 'index.html').write_text('<script src="/assets/bad.js"></script>', encoding='utf-8')
            bad_ref = subprocess.run(
                [
                    sys.executable, str(PACKAGE_SCRIPT),
                    '--source', str(src), '--output', str(base / 'out-bad-web'),
                    '--commit', 'a' * 40, '--tree', 'b' * 40, '--epoch', '1764200000',
                    '--ref', 'refs/tags/v1.5.0',
                    '--prebuilt-app', str(app_dir), '--prebuilt-web', str(bad_web), '--prebuilt-sdk', str(sdk_dir),
                ],
                capture_output=True, text=True,
            )
            self.assertNotEqual(bad_ref.returncode, 0)

    def _run_deploy_scenario(
        self,
        *,
        state_overrides: dict[str, object] | None = None,
        server_overrides: dict[str, object] | None = None,
        nested_data_layout: bool | None = None,
        schema: int | None = None,
        existing_rollbacks: tuple[str, ...] = (),
        options: tuple[str, ...] = (),
        rollback: bool = False,
        regular_scope: str = '',
        public_safe: bool = True,
        deploy_prefix: tuple[str, ...] = (),
    ) -> tuple[subprocess.CompletedProcess[str], Path, Path, Path, dict[str, object]]:
        tmp = Path(tempfile.mkdtemp(prefix='cd-deploy-test-')).resolve()
        src, app_dir, web_dir, sdk_dir = _make_synthetic_repo(tmp / 'repo', '1.5.0')
        bundle_root = tmp / 'bundle'
        subprocess.run(
            [
                sys.executable, str(PACKAGE_SCRIPT),
                '--source', str(src), '--output', str(bundle_root),
                '--commit', 'a' * 40, '--tree', 'b' * 40, '--epoch', '1764200000',
                '--ref', 'refs/tags/v1.5.0',
                '--prebuilt-app', str(app_dir), '--prebuilt-web', str(web_dir), '--prebuilt-sdk', str(sdk_dir),
            ],
            check=True, capture_output=True,
        )

        app_dir_host = tmp / 'opt_botagent'
        data_dir_host = app_dir_host / 'data'
        if nested_data_layout is None:
            nested_data_layout = bool(regular_scope)
        inner_data = (data_dir_host / 'data') if nested_data_layout else data_dir_host
        (inner_data / 'plugins' / 'preset.feature.websearch').mkdir(parents=True)
        log_path = inner_data / 'logs' / 'botagent.log'
        log_path.parent.mkdir(parents=True)
        log_path.write_text('ERROR line before deploy\n', encoding='utf-8')
        (inner_data / 'plugins' / 'sample.txt').write_text('old-plugin', encoding='utf-8')
        (inner_data / 'plugins' / 'preset.feature.websearch' / 'installed.json').write_text('{}', encoding='utf-8')
        if nested_data_layout and not regular_scope:
            (data_dir_host / 'botagent.db').write_bytes(b'')

        db_path = inner_data / 'botagent.db'
        conn = sqlite3.connect(str(db_path))
        if schema is None:
            schema = 20 if regular_scope else 15
        conn.execute(f'PRAGMA user_version = {int(schema)}')
        conn.execute('CREATE TABLE marker (val TEXT)')
        conn.execute("INSERT INTO marker VALUES ('before-upgrade')")
        conn.commit()
        conn.close()

        web_dir_host = tmp / 'var_www_web'
        web_dir_host.mkdir(parents=True)
        (web_dir_host / 'index.html').write_text('OLD-WEB', encoding='utf-8')
        (app_dir_host / 'docker-compose.yml').write_text('services: {}\n', encoding='utf-8')
        for rb_name in existing_rollbacks:
            (app_dir_host / rb_name).mkdir(parents=True, exist_ok=True)

        caddyfile = tmp / 'Caddyfile'
        caddyfile.write_text('@authed header Cookie *botagent_auth=secret-cookie*\n', encoding='utf-8')

        state_file = tmp / 'docker_state.json'
        init_state = {
            'runtime': str(data_dir_host),
            'candidate_log': str(log_path),
            'napcat_id': 'napcat-abc 2026-11-12T04:50:54Z',
            'bot_image': 'sha256:' + ('a' * 64),
            'bot_networks': ['botagent', 'fixture-v6'],
            'bot_health': 'running healthy',
            'bot_running': True,
            'active_mode': 'old',
            'images': {'botagent-agent:latest': 'sha256:' + ('a' * 64)},
        }
        if state_overrides:
            init_state.update(state_overrides)
        state_file.write_text(json.dumps(init_state), encoding='utf-8')

        fake_docker = tmp / 'fake_docker.py'
        fake_docker.write_text(FAKE_DOCKER_TEMPLATE, encoding='utf-8')
        fake_verify = tmp / 'fake_verify_web.py'
        fake_verify.write_text(FAKE_VERIFY_WEB, encoding='utf-8')
        if os.name == 'nt':
            docker_cmd = tmp / 'fake_docker.cmd'
            docker_cmd.write_text(f'@echo off\r\n"{sys.executable}" "{fake_docker}" %*\r\n', encoding='utf-8')
            verify_cmd = tmp / 'fake_verify.cmd'
            verify_cmd.write_text(f'@echo off\r\n"{sys.executable}" "{fake_verify}" %*\r\n', encoding='utf-8')
        else:
            docker_cmd = fake_docker
            verify_cmd = fake_verify
            os.chmod(docker_cmd, 0o755)
            os.chmod(verify_cmd, 0o755)

        server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), _MockServerHandler)
        cfg = {
            'state_file': str(state_file),
            'expected_version': '1.5.0',
            'cookie': 'botagent_auth=secret-cookie',
        }
        if server_overrides:
            cfg.update(server_overrides)
        server.cfg = cfg  # type: ignore[attr-defined]
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()

        port = server.server_address[1]
        base_url = f'http://127.0.0.1:{port}'
        site_host = 'secret-panel.example.test'
        receipt_path = tmp / 'receipt.json'
        env = dict(
            os.environ,
            FAKE_DOCKER_STATE=str(state_file),
            BOTAGENT_DOCKER_BIN=str(docker_cmd),
            BOTAGENT_VERIFY_WEB_BIN=str(verify_cmd),
            DEPLOY_SITE_HOST=site_host,
            EXPECTED_SITE_HOST=site_host,
        )
        if regular_scope:
            options += ('--regular-cd', '--data-dir', str(data_dir_host), '--scope', regular_scope)
        proc = subprocess.run(
            [
                sys.executable, *deploy_prefix, str(DEPLOY_SCRIPT), 'deploy',
                '--bundle-dir', str(bundle_root / 'assets'),
                '--app-dir', str(app_dir_host),
                '--web-dir', str(web_dir_host),
                '--caddyfile', str(caddyfile),
                '--health-url', base_url,
                '--caddy-url', base_url,
                '--expected-version', '1.5.0',
                '--min-free-mb', '1',
                '--timeout-sec', '10',
                *(['--public-log-safe'] if public_safe else []),
                '--receipt-out', str(receipt_path),
                *options,
            ],
            env=env, capture_output=True, text=True, encoding='utf-8',
        )
        if rollback and proc.returncode == 0:
            stamp = json.loads(receipt_path.read_text(encoding='utf-8'))['stamp']
            proc = subprocess.run([sys.executable, str(DEPLOY_SCRIPT), 'rollback', '--stamp', stamp, '--web-dir', str(web_dir_host),
                                   *([] if regular_scope else ['--scope', 'backend']),
                                   '--app-dir', str(app_dir_host), '--health-url', base_url, *options], env=env,
                                  capture_output=True, text=True, encoding='utf-8')
        server.shutdown()
        server.server_close()
        final_state = json.loads(state_file.read_text(encoding='utf-8'))
        return proc, tmp, app_dir_host, web_dir_host, final_state

    def test_regular_cd_round_trip_and_preflight(self):
        for scope in ('all', 'backend', 'web'):
            with self.subTest(scope=scope):
                proc, tmp, app, web, state = self._run_deploy_scenario(regular_scope=scope, rollback=True,
                    server_overrides={'old_version': '1.4.0', 'rollback_version': '1.4.0'})
                self.addCleanup(shutil.rmtree, tmp)
                self.assertEqual(proc.returncode, 0, proc.stderr)
                self.assertEqual(state['active_mode'], 'old' if scope == 'web' else 'rollback')
                if scope != 'web':
                    record = json.loads(next(app.glob('rollback-release-*/deployment-target.json')).read_text(encoding='utf-8'))
                    self.assertEqual(record['oldVersion'], '1.4.0')
                    self.assertEqual(record['databasePath'], 'data/botagent.db')
                    self.assertEqual(record['database']['version'], 20)
                    self.assertTrue(any('/data/data/plugins' in call for call in state['calls']))
                self.assertEqual((web / 'index.html').read_text(encoding='utf-8'), 'OLD-WEB')
        for change in ({'mount': '/different'}, {'preflight_rc': 2}, {'config_container': 'other'}):
            with self.subTest(change=change):
                proc, tmp, _, web, state = self._run_deploy_scenario(regular_scope='all', state_overrides=change)
                self.addCleanup(shutil.rmtree, tmp)
                self.assertNotEqual(proc.returncode, 0)
                self.assertEqual(state['active_mode'], 'old')
                self.assertTrue(state['bot_running'])
                self.assertFalse(any('up' in call for call in state['calls']))
                self.assertEqual((web / 'index.html').read_text(encoding='utf-8'), 'OLD-WEB')

    def test_regular_cd_refuses_noncanonical_sources_and_wrong_restored_host(self):
        for change in [{'nested_data_layout': False}, *[{'schema': n} for n in (0, 15, 18, 19, 21)]]:
            with self.subTest(change=change):
                proc, tmp, _, web, state = self._run_deploy_scenario(regular_scope='all', **change)
                self.addCleanup(shutil.rmtree, tmp)
                self.assertNotEqual(proc.returncode, 0)
                self.assertFalse(any(call[0] in ('stop', 'build') for call in state['calls']))
                self.assertEqual((web / 'index.html').read_text(encoding='utf-8'), 'OLD-WEB')
        proc, tmp, _, _, state = self._run_deploy_scenario(regular_scope='backend', rollback=True,
            server_overrides={'old_version': '1.4.0', 'rollback_version': '1.3.0'})
        self.addCleanup(shutil.rmtree, tmp)
        self.assertNotEqual(proc.returncode, 0)
        self.assertEqual(state['active_mode'], 'rollback')
        self.assertFalse(state['bot_running'])

    def test_custom_deploy_and_explicit_rollback_restore_both_networks(self) -> None:
        proc, tmp, _, _, state = self._run_deploy_scenario(rollback=True,
            state_overrides={'app': 'fixture-worker', 'protected': 'fixture-protocol', 'project': 'fixture',
                             'service': 'worker', 'repository': 'registry.example.com:5000/fixture/app',
                             'bot_networks': ['fixture-v4', 'fixture-v6']},
            options=('--app-container', 'fixture-worker', '--napcat-container', 'fixture-protocol', '--compose-project',
                     'fixture', '--compose-service', 'worker', '--image-repository', 'registry.example.com:5000/fixture/app'))
        try:
            self.assertEqual(proc.returncode, 0, proc.stderr)
            self.assertEqual(state['active_mode'], 'rollback')
            self.assertTrue({'fixture-v4', 'fixture-v6'} <= set(state['bot_networks']))
            receipt = (tmp / 'receipt.json').read_text(encoding='utf-8')
            self.assertNotIn('registry.example.com', receipt)
            self.assertNotIn('fixture-v6', receipt)
            self.assertNotIn(str(tmp), receipt)
            self.assertEqual(len([c for c in state['calls'] if 'up' in c]), 2)
            self.assertTrue(all(c[:2] == ['inspect', '--format'] for c in state['calls'] if 'fixture-protocol' in c))
        finally:
            shutil.rmtree(tmp)

    def test_topology_mismatch_and_protected_drift(self) -> None:
        for case, overrides, options in (
            ('collision', {}, ('--app-container', 'botagent-napcat')),
            ('role', {}, ('--compose-service', 'napcat')),
            ('config', {'config_container': 'botagent-napcat'}, ()),
            ('labels', {'owner_service': 'wrong'}, ()),
            ('stop', {'fail_stop': True}, ()),
            ('restart', {'drift': True}, ()),
        ):
            with self.subTest(case=case):
                proc, tmp, _, web, state = self._run_deploy_scenario(state_overrides=overrides, options=options, public_safe=case != 'restart')
                try:
                    self.assertNotEqual(proc.returncode, 0)
                    self.assertEqual((web / 'index.html').read_text(encoding='utf-8'), 'OLD-WEB')
                    if case == 'restart': self.assertIn('identity changed', proc.stderr)
                    elif case == 'stop': self.assertFalse(any(c[0] in ('start', 'run') for c in state['calls']))
                    else: self.assertTrue(all(c[0] == 'inspect' or 'config' in c for c in state.get('calls', [])))
                    if case != 'restart': self.assertNotIn('Traceback', proc.stderr)
                finally:
                    shutil.rmtree(tmp)

    def test_deploy_happy_path_and_public_log_redaction(self) -> None:
        proc, tmp, app_dir, web_dir, final_state = self._run_deploy_scenario()
        try:
            self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
            self.assertNotIn('secret-panel.example.test', proc.stdout)
            receipt_text = (tmp / 'receipt.json').read_text(encoding='utf-8')
            self.assertNotIn('secret-panel.example.test', receipt_text)
            receipt_data = json.loads(receipt_text)
            self.assertEqual(receipt_data['backend']['runningImage'], receipt_data['backend']['candidateImage'])
            self.assertEqual(receipt_data['backend']['newErrorLines'], 1)
            compose_calls = final_state.get('compose_calls', [])
            self.assertFalse(any('build' in c for c in compose_calls), f'unexpected compose build: {compose_calls}')
            self.assertTrue(any('up' in c and '--no-build' in c for c in compose_calls), f'missing --no-build: {compose_calls}')
            self.assertIn('fixture-v6', final_state['bot_networks'])
            self.assertIn('/web/assets/app-1234.js', (web_dir / 'index.html').read_text(encoding='utf-8'))
            rb_dirs = list(app_dir.glob('rollback-release-*'))
            self.assertEqual(len(rb_dirs), 1)
            snap_db = rb_dirs[0] / 'botagent.db'
            self.assertTrue(snap_db.is_file())
            conn = sqlite3.connect(str(snap_db))
            self.assertEqual(conn.execute('PRAGMA integrity_check').fetchone()[0], 'ok')
            self.assertEqual(conn.execute('PRAGMA user_version').fetchone()[0], 15)
            conn.close()
            with tarfile.open(rb_dirs[0] / 'plugins-before.tar', 'r') as tar:
                self.assertIn('sample.txt', tar.getnames())
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_deploy_rejects_napcat_missing_or_preflight_fail_or_web_gate_or_health_rollback(self) -> None:
        # 1. Missing NapCat fails closed.
        proc, tmp, _, _, _ = self._run_deploy_scenario(state_overrides={'napcat_missing': True})
        try:
            self.assertNotEqual(proc.returncode, 0)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

        # 2. Plugin preflight non-zero restarts original container without overwriting :latest.
        proc, tmp, _, web_dir, final_state = self._run_deploy_scenario(state_overrides={'preflight_rc': 2})
        try:
            self.assertNotEqual(proc.returncode, 0)
            self.assertTrue(final_state['bot_running'])
            self.assertEqual(final_state['images']['botagent-agent:latest'], 'sha256:' + ('a' * 64))
            self.assertEqual((web_dir / 'index.html').read_text(encoding='utf-8'), 'OLD-WEB')
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

        # 3. Unauthenticated JS returning 200 rolls back frontend immediately.
        proc, tmp, _, web_dir, _ = self._run_deploy_scenario(server_overrides={'bad_unauth_200': True})
        try:
            self.assertNotEqual(proc.returncode, 0)
            self.assertEqual((web_dir / 'index.html').read_text(encoding='utf-8'), 'OLD-WEB')
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

        # 4. Candidate /healthz 500 triggers full auto-rollback (image + DB + web).
        proc, tmp, app_dir, web_dir, final_state = self._run_deploy_scenario(
            state_overrides={'fail_candidate_health': True},
            server_overrides={'fail_healthz': True},
        )
        try:
            self.assertNotEqual(proc.returncode, 0)
            self.assertEqual(final_state['active_mode'], 'rollback')
            compose_ups = [c for c in final_state.get('compose_calls', []) if 'up' in c]
            self.assertTrue(compose_ups)
            self.assertTrue(all('--no-build' in c for c in compose_ups), f'rollback compose up missing --no-build: {compose_ups}')
            self.assertEqual((web_dir / 'index.html').read_text(encoding='utf-8'), 'OLD-WEB')
            conn = sqlite3.connect(str(app_dir / 'data/botagent.db'))
            row = conn.execute('SELECT val FROM marker').fetchone()
            conn.close()
            self.assertEqual(row[0], 'before-upgrade')
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_deploy_and_rollback_nested_runtime_data_layout(self) -> None:
        proc, tmp, app_dir, _, final_state = self._run_deploy_scenario(nested_data_layout=True)
        try:
            self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
            self.assertEqual(final_state.get('last_preflight_plugins_arg'), '/data/data/plugins')
            self.assertEqual(json.loads((tmp / 'receipt.json').read_text(encoding='utf-8'))['backend']['newErrorLines'], 1)
            rb_dirs = list(app_dir.glob('rollback-release-*'))
            self.assertEqual(len(rb_dirs), 1)
            conn = sqlite3.connect(str(rb_dirs[0] / 'botagent.db'))
            self.assertEqual(conn.execute('PRAGMA user_version').fetchone()[0], 15)
            conn.close()
            with tarfile.open(rb_dirs[0] / 'plugins-before.tar', 'r') as tar:
                self.assertIn('preset.feature.websearch/installed.json', tar.getnames())
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

        proc_rb, tmp_rb, app_dir_rb, web_dir_rb, final_state_rb = self._run_deploy_scenario(
            state_overrides={'fail_candidate_health': True},
            server_overrides={'fail_healthz': True},
            nested_data_layout=True,
        )
        try:
            self.assertNotEqual(proc_rb.returncode, 0)
            self.assertEqual(final_state_rb['active_mode'], 'rollback')
            self.assertEqual((web_dir_rb / 'index.html').read_text(encoding='utf-8'), 'OLD-WEB')
            conn = sqlite3.connect(str(app_dir_rb / 'data/data/botagent.db'))
            row = conn.execute('SELECT val FROM marker').fetchone()
            conn.close()
            self.assertEqual(row[0], 'before-upgrade')
        finally:
            shutil.rmtree(tmp_rb, ignore_errors=True)

    def test_deploy_does_not_snapshot_an_orphan_retired_database(self) -> None:
        spec = importlib.util.spec_from_file_location('deploy_remote_mod', DEPLOY_SCRIPT)
        assert spec and spec.loader
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)
        with tempfile.TemporaryDirectory(prefix='cd-orphan-') as tmp:
            root = Path(tmp)
            (root / 'qqchat.db').write_bytes(b'synthetic retired database')
            self.assertIsNone(mod.find_sqlite_db(root))
            canonical = root / 'botagent.db'
            canonical.touch()
            self.assertEqual(mod.find_sqlite_db(root), canonical)

    def test_vacuum_sqlite_snapshot_wal_fallback_preserves_live_files(self) -> None:
        spec = importlib.util.spec_from_file_location('deploy_remote_mod', DEPLOY_SCRIPT)
        assert spec and spec.loader
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)

        with tempfile.TemporaryDirectory(prefix='cd-wal-snap-') as tmp:
            base = Path(tmp)
            live_dir = base / 'live'
            work_dir = base / 'work'
            snap_dir = base / 'snap_dir'
            live_dir.mkdir()
            work_dir.mkdir()
            snap_dir.mkdir()
            src_db = work_dir / 'botagent.db'
            live_db = live_dir / 'botagent.db'

            conn = sqlite3.connect(str(src_db))
            conn.execute('PRAGMA journal_mode = WAL')
            conn.execute('PRAGMA wal_autocheckpoint = 0')
            conn.execute('PRAGMA user_version = 19')
            conn.execute('CREATE TABLE marker (val TEXT)')
            conn.execute("INSERT INTO marker VALUES ('wal-only-row')")
            conn.commit()
            shutil.copy2(src_db, live_db)
            shutil.copy2(Path(str(src_db) + '-wal'), Path(str(live_db) + '-wal'))
            conn.close()

            before_live_entries = sorted(p.name for p in live_dir.iterdir())
            before_db_sha = hashlib.sha256(live_db.read_bytes()).hexdigest()
            before_wal_sha = hashlib.sha256(Path(str(live_db) + '-wal').read_bytes()).hexdigest()

            snap = snap_dir / 'snapshot.db'
            ver = mod.vacuum_sqlite_snapshot(live_db, snap)

            self.assertEqual(ver, 19)
            self.assertEqual(sorted(p.name for p in live_dir.iterdir()), before_live_entries)
            self.assertEqual(hashlib.sha256(live_db.read_bytes()).hexdigest(), before_db_sha)
            self.assertEqual(hashlib.sha256(Path(str(live_db) + '-wal').read_bytes()).hexdigest(), before_wal_sha)
            self.assertEqual(list(snap_dir.glob('botagent-sqlite-snap-*')), [])
            verify_conn = sqlite3.connect(str(snap))
            self.assertEqual(verify_conn.execute('PRAGMA integrity_check').fetchone()[0], 'ok')
            self.assertEqual(verify_conn.execute('SELECT val FROM marker').fetchall(), [('wal-only-row',)])
            verify_conn.close()

    def test_deploy_prunes_old_candidate_and_prev_release_tags_only(self) -> None:
        seeded_images = {
            'botagent-agent:latest': 'sha256:' + ('a' * 64),
            'botagent-agent:prev': 'sha256:' + ('1' * 64),
            'botagent-agent:release-20250101T000000Z': 'sha256:' + ('2' * 64),
            'mlikiowa/napcat-docker:latest': 'sha256:' + ('3' * 64),
            'botagent-agent:prev-release-20250101T000000Z': 'sha256:' + ('4' * 64),
            'botagent-agent:prev-release-20250102T000000Z': 'sha256:' + ('5' * 64),
            'botagent-agent:prev-release-20250103T000000Z': 'sha256:' + ('6' * 64),
            'botagent-agent:prev-release-20250104T000000Z': 'sha256:' + ('7' * 64),
            'botagent-agent:candidate-20250101T000000Z': 'sha256:' + ('8' * 64),
            'botagent-agent:candidate-20250102T000000Z': 'sha256:' + ('9' * 64),
            'botagent-agent:candidate-20250103T000000Z': 'sha256:' + ('c' * 64),
            'botagent-agent:candidate-20250104T000000Z': 'sha256:' + ('d' * 64),
        }
        proc, tmp, app_dir, _, final_state = self._run_deploy_scenario(
            public_safe=False,
            state_overrides={
                'images': seeded_images,
                'fail_rmi_tags': ['botagent-agent:candidate-20250101T000000Z'],
            },
            existing_rollbacks=(
                'rollback-release-20250103T000000Z',
                'rollback-release-20250104T000000Z',
            ),
        )
        try:
            self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
            receipt_data = json.loads((tmp / 'receipt.json').read_text(encoding='utf-8'))
            stamp = receipt_data['stamp']
            removed = set(final_state.get('removed_tags', []))
            expected_removed = {
                'botagent-agent:prev-release-20250101T000000Z',
                'botagent-agent:prev-release-20250102T000000Z',
                'botagent-agent:candidate-20250102T000000Z',
                'botagent-agent:candidate-20250103T000000Z',
            }
            self.assertEqual(removed, expected_removed)
            self.assertEqual(set(receipt_data['backend']['prunedImageTags']), expected_removed)
            remaining = set(final_state['images'].keys())
            self.assertIn('botagent-agent:latest', remaining)
            self.assertIn('botagent-agent:prev', remaining)
            self.assertIn('botagent-agent:release-20250101T000000Z', remaining)
            self.assertIn('mlikiowa/napcat-docker:latest', remaining)
            self.assertIn('botagent-agent:prev-release-20250103T000000Z', remaining)
            self.assertIn('botagent-agent:prev-release-20250104T000000Z', remaining)
            self.assertIn(f'botagent-agent:prev-release-{stamp}', remaining)
            self.assertIn(f'botagent-agent:candidate-{stamp}', remaining)
            self.assertIn('botagent-agent:candidate-20250104T000000Z', remaining)
            # Failed rmi must be tolerated and kept out of prunedImageTags.
            self.assertIn('botagent-agent:candidate-20250101T000000Z', remaining)
            self.assertEqual(len([p for p in app_dir.iterdir() if p.name.startswith('rollback-release-')]), 3)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_rollback_fails_closed_when_tag_missing_and_retries_transient_url_error(self) -> None:
        spec = importlib.util.spec_from_file_location('deploy_remote_mod', DEPLOY_SCRIPT)
        assert spec and spec.loader
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)

        with tempfile.TemporaryDirectory(prefix='cd-rb-unit-') as tmp:
            base = Path(tmp)
            app_dir = base / 'app'
            data_dir = app_dir / 'data'
            rb_dir = app_dir / 'rollback-release-20250101T000000Z'
            rb_dir.mkdir(parents=True)
            data_dir.mkdir(parents=True)
            (app_dir / 'docker-compose.yml').write_text('services: {}\n', encoding='utf-8')
            state_file = base / 'docker_state.json'
            state_file.write_text(json.dumps({
                'napcat_id': 'napcat-abc 2026-01-01T00:00:00Z',
                'bot_image': 'sha256:' + ('b' * 64),
                'bot_networks': ['botagent'],
                'bot_health': 'running healthy',
                'bot_running': True,
                'active_mode': 'candidate',
                'images': {'botagent-agent:prev': 'sha256:' + ('a' * 64)},
            }), encoding='utf-8')
            fake_docker = base / 'fake_docker.py'
            fake_docker.write_text(FAKE_DOCKER_TEMPLATE, encoding='utf-8')
            if os.name == 'nt':
                docker_cmd = base / 'fake_docker.cmd'
                docker_cmd.write_text(f'@echo off\r\n"{sys.executable}" "{fake_docker}" %*\r\n', encoding='utf-8')
            else:
                docker_cmd = fake_docker
                os.chmod(docker_cmd, 0o755)

            old_env_state = os.environ.get('FAKE_DOCKER_STATE')
            old_env_bin = os.environ.get('BOTAGENT_DOCKER_BIN')
            old_http = mod.http_request
            os.environ['FAKE_DOCKER_STATE'] = str(state_file)
            os.environ['BOTAGENT_DOCKER_BIN'] = str(docker_cmd)
            try:
                with self.assertRaisesRegex(RuntimeError, 'prev-release-20250101T000000Z'):
                    mod.restore_backend_from_rollback(rb_dir, app_dir, data_dir, [], 'http://127.0.0.1:9', 5, mod.Topology())

                state = json.loads(state_file.read_text(encoding='utf-8'))
                self.assertTrue(state['bot_running'])
                self.assertFalse(any(c[0] == 'stop' for c in state['calls']))
                state['images']['botagent-agent:prev-release-20250101T000000Z'] = 'sha256:' + ('a' * 64)
                state['fail_stop'] = True
                state_file.write_text(json.dumps(state), encoding='utf-8')
                snapshot = rb_dir / 'botagent.db'
                with contextlib.closing(sqlite3.connect(snapshot)) as conn:
                    conn.execute('PRAGMA user_version=15')
                shutil.copyfile(app_dir / 'docker-compose.yml', rb_dir / 'docker-compose.yml')
                mod.archive_plugins_dir(data_dir / 'plugins', rb_dir / 'plugins-before.tar')
                record = dict(format=2, stamp='20250101T000000Z', topology=mod.Topology()._asdict(), networks=['botagent'],
                              image='sha256:' + 'a' * 64, files=mod.point.file_set(rb_dir), databasePath='botagent.db',
                              database=dict(sha256=mod.sha256_file(snapshot), version=15, switches=None, owner=mod.point.owner(snapshot)),
                              pluginsPath='plugins', pluginsTar=mod.sha256_file(rb_dir / 'plugins-before.tar'), pluginsExisted=False,
                              pluginsTree=None, pluginOwner=None, web=None, transition=False, oldVersion='',
                              modelSha=mod.point.model_digest(mod.Topology().model(app_dir, historical=True)))
                marker = rb_dir / 'deployment-target.json'
                marker.write_text(json.dumps(record), encoding='utf-8')
                live = data_dir / 'botagent.db'
                live.write_bytes(b'synthetic-original')
                with self.assertRaisesRegex(RuntimeError, 'Docker stop failed'):
                    mod.restore_backend_from_rollback(rb_dir, app_dir, data_dir, [], 'http://127.0.0.1:9', 5, mod.Topology())
                self.assertEqual(live.read_bytes(), b'synthetic-original')
                marker.write_text(json.dumps({'topology': {}, 'networks': []}), encoding='utf-8')
                with self.assertRaisesRegex(ValueError, 'different deployment topology'):
                    mod.main(['rollback', '--stamp', '20250101T000000Z', '--scope', 'all', '--app-dir', str(app_dir),
                              '--web-dir', str(base / 'absent-web')])
                marker.write_text(json.dumps(record), encoding='utf-8')
                state['fail_stop'] = False
                state_file.write_text(json.dumps(state), encoding='utf-8')

                attempts = {'n': 0}

                def flaky_http(url: str, *, host_header: str = '', cookie: str = '', timeout: int = 8):
                    attempts['n'] += 1
                    if attempts['n'] == 1:
                        raise urllib.error.URLError(ConnectionRefusedError(111, 'refused'))
                    return 200, {}, '{"ready":true,"onebot":"connected"}' if url.endswith('/readyz') else '{"status":"ok","version":"1.5.0"}'

                mod.http_request = flaky_http
                res = mod.restore_backend_from_rollback(rb_dir, app_dir, data_dir, [], 'http://127.0.0.1:9', 10, mod.Topology())
                self.assertEqual(res, {'restoredImageTag': 'botagent-agent:prev-release-20250101T000000Z', 'healthz': 200, 'readyz': 200, 'version': '1.5.0'})
                self.assertEqual(attempts['n'], 3)
            finally:
                mod.http_request = old_http
                if old_env_state is None:
                    os.environ.pop('FAKE_DOCKER_STATE', None)
                else:
                    os.environ['FAKE_DOCKER_STATE'] = old_env_state
                if old_env_bin is None:
                    os.environ.pop('BOTAGENT_DOCKER_BIN', None)
                else:
                    os.environ['BOTAGENT_DOCKER_BIN'] = old_env_bin


    def test_dockerfiles_use_pinned_aspnet_and_crlf_healthcheck(self) -> None:
        import re

        from_pattern = re.compile(
            r'^FROM mcr\.microsoft\.com/dotnet/aspnet:10\.0@sha256:[0-9a-f]{64}(?:\s+AS\s+runtime)?\s*$',
            re.MULTILINE,
        )
        old_pattern = re.compile(r'^FROM mcr\.microsoft\.com/dotnet/runtime:10\.0', re.MULTILINE)
        for path in [REPO_ROOT / 'Dockerfile.app', REPO_ROOT / 'src' / 'BotAgent.Headless' / 'Dockerfile']:
            text = path.read_text(encoding='utf-8')
            self.assertRegex(text, from_pattern, msg=f'Expected pinned aspnet:10.0 base image in {path}')
            self.assertNotRegex(text, old_pattern, msg=f'Unexpected runtime:10.0 base image remaining in {path}')
            cmd_match = re.search(r'^\s*CMD\s+(\[.+\])\s*$', text, re.MULTILINE)
            self.assertIsNotNone(cmd_match, msg=f'Missing HEALTHCHECK CMD array in {path}')
            cmd = json.loads(cmd_match.group(1))
            self.assertEqual(cmd[:2], ['bash', '-c'])
            self.assertIn(r'GET /healthz HTTP/1.0\r\nHost: 127.0.0.1:%s\r\n\r\n', cmd[2])
            self.assertIn('for name in BOTAGENT_HEALTH_PORT HEALTH_PORT;', cmd[2])
            if path.name == 'Dockerfile':
                # The image fallback must not pre-set the higher-priority operator override.
                self.assertRegex(text, re.compile(r'^\s+HEALTH_PORT=8080\s', re.MULTILINE))
                self.assertNotRegex(text, re.compile(r'^\s+BOTAGENT_HEALTH_PORT=', re.MULTILINE))


if __name__ == '__main__':
    unittest.main(verbosity=2)
