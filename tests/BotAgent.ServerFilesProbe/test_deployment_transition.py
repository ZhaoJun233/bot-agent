"""Stopped-writer, two-generation rehearsal. No Docker daemon, registry or external HTTP."""
import contextlib
import importlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'tools'))
d = importlib.import_module('deploy-remote')
prepare = importlib.import_module('prepare-deployment-config').prepare
pt = d.point
OK = lambda out='': subprocess.CompletedProcess([], 0, out, '')


def package_set(root, version):
    for plugin in pt.OFFICIAL:
        folder = root / plugin
        (folder / 'releases').mkdir(parents=True)
        archive = folder / 'releases/payload'
        archive.write_bytes((plugin + version).encode())
        sha = pt.digest(archive)
        archive.rename(archive.with_name(f'{version}-{sha}.zip'))
        (folder / 'installed.json').write_text(json.dumps(dict(id=plugin, active=dict(id=plugin, version=version,
            sha256=sha, minimumHostVersion=version))), encoding='utf-8')


class TransitionTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        base = Path(self.tmp.name)
        self.app, self.web, self.stage = (base / name for name in ('app', 'web', 'stage'))
        self.app.mkdir(); self.web.mkdir()
        self.target = d.Topology('fixture-app', 'fixture-peer', 'fixture', 'host', 'fixture/image')
        self.config = ('services:\n  host:\n    image: fixture/image:latest\n    container_name: fixture-app\n'
                       '    environment:\n      QQCHAT_API_KEY: ${MODEL_API_KEY:?required}\n'
                       '      QQCHAT_ONEBOT_TOKEN: ${ONEBOT_TOKEN:-}\n      QQCHAT_MODEL: ${QQCHAT_MODEL:-synthetic}\n'
                       '    networks: [primary, secondary]\n  peer:\n    image: example/peer:1\n'
                       '    container_name: fixture-peer\n    networks: [primary]\nnetworks:\n  primary: {}\n  secondary: {}\n')
        (self.app / 'docker-compose.yml').write_text(self.config, encoding='utf-8')
        (self.app / '.env').write_text('MODEL_API_KEY=synthetic\nQQCHAT_API_KEY=synthetic\nQQCHAT_MODEL=fixture\n', encoding='utf-8')
        prepare(self.app, self.stage, self.target.service)

    def test_rendered_environment_and_unchanged_topology(self):
        with patch.object(d, 'docker', return_value=OK('/fixture-app fixture host')):
            with self.assertRaisesRegex(RuntimeError, 'Retired'):
                self.target.check_target(self.app)
            env = self.target.transition(self.app, self.stage)
            self.assertEqual(env, dict(BOTAGENT_API_KEY='synthetic', BOTAGENT_QQ_ONEBOT_TOKEN='', BOTAGENT_MODEL='fixture'))
            stage = self.stage / 'docker-compose.yml'
            original = stage.read_text(encoding='utf-8')
            for before, after in [('example/peer:1', 'example/peer:2'), ('[primary, secondary]', '[primary]'),
                                  ('BOTAGENT_QQ_ONEBOT_TOKEN:', 'qQcHaT_unused:'), ('BOTAGENT_MODEL:', 'WRONG_KEY:')]:
                with self.subTest(change=after):
                    stage.write_text(original.replace(before, after), encoding='utf-8')
                    with self.assertRaises((ValueError, RuntimeError)):
                        self.target.transition(self.app, self.stage)

    def test_log_projection(self):
        flat, nested = (self.app / rel for rel in ('logs/botagent.log', 'data/logs/botagent.log'))
        for path in (flat, nested):
            path.parent.mkdir(parents=True)
        flat.write_text('old ERROR\n', encoding='utf-8')
        offsets = d.log_offsets(self.app)
        with self.assertRaisesRegex(RuntimeError, 'No active'):
            d.deployment_log_result(offsets, False)
        self.assertIsNone(d.deployment_log_result(offsets, True)['newErrorLines'])
        nested.touch()
        with self.assertRaisesRegex(RuntimeError, 'No active'):
            d.deployment_log_result(offsets, False)
        nested.write_text('ERROR new\nException new\n', encoding='utf-8')
        self.assertEqual(d.deployment_log_result(offsets, False)['newErrorLines'], 2)
        offsets = d.log_offsets(self.app)
        nested.rename(nested.with_suffix('.old'))
        nested.write_text('ok\n', encoding='utf-8')
        self.assertEqual(d.deployment_log_result(offsets, False)['newErrorLines'], 0)
        offsets = d.log_offsets(self.app)
        flat.write_bytes(b'ERROR')
        self.assertEqual(d.deployment_log_result(offsets, False)['newErrorLines'], 1)

    def test_schema_19_cannot_bypass_stage_or_change_web_by_omitting_expected_version(self):
        bundle = Path(self.tmp.name) / 'release'
        bundle.mkdir()
        for name in ('app.tar.gz', 'web.tar.gz', 'Dockerfile.app'):
            (bundle / name).write_bytes(b'synthetic')
        (bundle / 'SHA256SUMS.txt').write_text(''.join(f'{pt.digest(p)}  {p.name}\n' for p in sorted(bundle.iterdir())), encoding='utf-8')
        data = self.app / 'data'; data.mkdir()
        with contextlib.closing(sqlite3.connect(data / 'botagent.db')) as conn:
            conn.execute('PRAGMA user_version=19')
        with (patch.object(d, 'container_identity', return_value='safe'), patch.object(d.Topology, 'check_target'),
              patch.object(d, 'deploy_web_stage', side_effect=AssertionError('premature web write')) as web,
              patch.object(d, 'deploy_backend_stage', side_effect=AssertionError('premature backend write')) as backend):
            for version in ([], ['--expected-version', '0.1.0']):
                with self.subTest(version=version), self.assertRaisesRegex(ValueError, 'Schema 19'):
                    d.main(['deploy','--bundle-dir',str(bundle),'--app-dir',str(self.app),'--web-dir',str(self.web),
                            '--min-free-mb','0',*version])
            web.assert_not_called(); backend.assert_not_called()

    def test_exchange_undoes_earlier_renames(self):
        old = pt.file_set(self.app)
        replace = os.replace
        def interrupted(src, dst):
            if Path(src).name == 'next' and dst == self.app / '.env':
                raise OSError('synthetic interrupted exchange')
            return replace(src, dst)
        with pt.Exchange() as tx:
            for name in ('docker-compose.yml', '.env'):
                tx.prepare(self.app / name, lambda p: p.write_bytes(b'next'))
            with patch.object(os, 'replace', side_effect=interrupted), self.assertRaises(OSError):
                tx.install()
        self.assertEqual(pt.file_set(self.app), old)

    def test_full_window_and_verified_rollback(self):
        stamp, t = '20261209T000000Z', self.target
        runtime = self.app / 'data'; data = runtime / 'data'
        plugins, db = data / 'plugins', data / 'botagent.db'
        data.mkdir(parents=True)
        package_set(plugins, '2.0.0'); package_set(self.stage / 'plugins', '0.1.0')
        (plugins / next(iter(sorted(pt.OFFICIAL))) / 'config').mkdir()
        (runtime / 'logs').mkdir()
        for path in ('Dockerfile.app', 'app.tar.gz'):
            (self.app / path).write_text('prior', encoding='utf-8')
        (self.web / 'index.html').write_text('old web', encoding='utf-8')
        backup = self.app / ('rollback-web-' + stamp) / 'web'
        shutil.copytree(self.web, backup)
        with contextlib.closing(sqlite3.connect(db)) as conn, conn:
            conn.executescript('PRAGMA user_version=19; CREATE TABLE meta(key TEXT, value TEXT);')
            conn.execute('INSERT INTO meta VALUES(?,?)', ('plugins_state', json.dumps({'preset.feature.token-quota': False})))
        if os.name == 'posix':
            if os.geteuid() != 0:
                # The privileged transition itself must refuse a volume not owned by UID 10001.
                with self.assertRaisesRegex(ValueError, 'UID 10001'):
                    pt.owner(db, True)
                return
            pt.permissions(data, [10001, 10001])
        before = (pt.file_set(self.app), pt.tree_hash(plugins), pt.db_state(db, True), pt.tree_hash(self.web))
        current = dict(image='old', latest='old', running=True, mode='old', incompatible=False)
        nets = ['fixture-v4', 'fixture-v6']; actions = []
        def engine(args, **kwargs):
            actions.append(args)
            if args[0] == 'build': Path(args[args.index('--iidfile') + 1]).write_text('candidate', encoding='utf-8')
            if args[0] == 'create': return OK('inspection')
            if args[0] == 'cp': Path(args[-1]).write_bytes(b'synthetic dll')
            if args[0] == 'stop': current['running'] = False
            if args[0] == 'run':
                assert not current['running'] and pt.official_state(plugins, '0.1.0')
                if current['incompatible']: return subprocess.CompletedProcess([], 2, '', '')
            if args[:2] == ['image', 'inspect']: return OK('old')
            if args[0] == 'tag' and args[-1].endswith(':latest'):
                current['latest'] = 'old' if ':prev-release-' in args[1] else args[1]
            if args[0] == 'inspect':
                if 'Config.Labels' in args[2]: return OK('/fixture-app fixture host')
                if '.Config.Env' in args[2]: return OK(json.dumps(['QQCHAT_API_KEY=synthetic','QQCHAT_MODEL=fixture','QQCHAT_ONEBOT_TOKEN=']))
                if '.Mounts' in args[2]: return OK(json.dumps([dict(Destination='/data', Source=str(runtime), Type='bind', RW=True)]))
                if '.State.Health' in args[2]: return OK('running healthy')
            return OK()
        def recreate(target, root, networks):
            self.assertEqual(networks, nets)
            current.update(image=current['latest'], running=True)
            if current['image'] == 'candidate':
                with contextlib.closing(sqlite3.connect(db)) as c: c.execute('PRAGMA user_version=20')
                (runtime / 'logs/botagent.log').write_text('new startup\n', encoding='utf-8')
            else:
                self.assertEqual((pt.file_set(self.app), pt.tree_hash(plugins), pt.db_state(db, True), pt.tree_hash(self.web)), before)
            return []
        def http(url, **kwargs):
            body = dict(ready=True, onebot='connected') if url.endswith('/readyz') else dict(version='2.4.0' if current['image'] == 'old' else '0.1.0')
            return 200, {}, json.dumps(body)
        def web(): (self.web / 'index.html').write_text('new web', encoding='utf-8')
        with (patch.object(d, 'container_identity', return_value='untouched'), patch.object(d, 'container_networks', return_value=nets),
              patch.object(d, 'container_image_id', side_effect=lambda n: current['image']), patch.object(d, 'docker', side_effect=engine),
              patch.object(d.Topology, 'recreate', recreate), patch.object(d, 'http_request', side_effect=http)):
            opts = [t, self.app / 'app.tar.gz', self.app / 'Dockerfile.app', self.app, runtime, stamp,
                    'untouched', 'http://127.0.0.1:1', '0.1.0', 1, False, self.stage, self.web, web]
            candidate = Path(self.tmp.name) / 'candidate.bin'
            candidate.write_bytes(b'next'); opts[1:3] = [candidate, candidate]
            with self.assertRaisesRegex(ValueError, 'runtime bind mount'):
                t.check_running_environment(self.app, self.stage)
            res = d.deploy_backend_stage(*opts)
            self.assertEqual((res['readyz'], res['newErrorLines'], pt.db_state(db, True)), (200, 0, (20, before[2][1])))
            directory = Path(res['rollbackDir']); marker = directory / '.env'; saved = marker.read_bytes()
            marker.write_bytes(b'altered'); checkpoint = len(actions)
            with self.assertRaisesRegex(ValueError, 'altered'):
                d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t, self.web)
            self.assertFalse(any(a[0] == 'stop' for a in actions[checkpoint:])); marker.write_bytes(saved)
            with self.assertRaisesRegex(ValueError, 'bound web'):
                d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t)
            recovered = d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t, self.web)
            self.assertEqual((recovered['version'], recovered['readyz']), ('2.4.0', 200))
            if os.name == 'posix':
                for parent in [Path(self.tmp.name), self.app, runtime]: os.chmod(parent, 0o711)
                child = subprocess.run([sys.executable, '-c', 'import os,sys,sqlite3; from pathlib import Path; '
                    'assert os.getuid()==10001; p=Path(sys.argv[1]); (p/"plugins"/"uid-test").touch(); '
                    'c=sqlite3.connect(p/"botagent.db"); c.execute("BEGIN IMMEDIATE"); c.rollback(); c.close()', str(data)],
                    user=10001, group=10001, extra_groups=[], check=True)
                self.assertEqual(child.returncode, 0)
                (plugins / 'uid-test').unlink()
            # A failing candidate preflight after configuration and plugin adoption restores the same original set.
            stamp2 = '20261209T000001Z'; shutil.copytree(self.web, self.app / ('rollback-web-' + stamp2) / 'web')
            opts[5] = stamp2; current['incompatible'] = True
            with self.assertRaisesRegex(RuntimeError, 'preflight rejected'):
                d.deploy_backend_stage(*opts)
            self.assertEqual(current['image'], 'old')
            self.assertFalse(any(t.napcat in a and a[0] != 'inspect' for a in actions))
            with patch.object(d, 'http_request', return_value=(200, {}, '{"version":"2.4.0","ready":false}')):
                with self.assertRaisesRegex(RuntimeError, 'readiness timeout'):
                    d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t, self.web)
                self.assertFalse(current['running'])


if __name__ == '__main__':
    unittest.main(verbosity=2)
