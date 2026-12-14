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
import types
import unittest
from unittest.mock import patch

from receipt_handoff_contract import ReceiptHandoffTests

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


def _preflight_report(plugin_ids, *, incompatible=None, reader_version=12, fingerprints=None):
    """构造与 PluginStateCompatibilityCli 一致的合成 JSON 预检报告。"""
    incompatible = incompatible or {}
    fingerprints = fingerprints or {}
    entries = []
    for plugin_id in sorted(plugin_ids):
        fp = fingerprints.get(plugin_id, 'sha256:' + pt.hashlib.sha256(plugin_id.encode()).hexdigest())
        bad = incompatible.get(plugin_id)
        if bad is None:
            entries.append(dict(
                id=plugin_id,
                compatible=True,
                code='readable',
                fingerprint=fp,
                recovery=dict(id=plugin_id, formatVersion=1, minimumReaderVersion=reader_version,
                              pending=None, pendingUninstall=False),
            ))
        else:
            entry = dict(
                id=plugin_id,
                compatible=False,
                code=bad.get('code', 'plugin_metadata_unreadable'),
                fingerprint=bad.get('fingerprint', fp),
                recovery=bad.get('recovery', dict(
                    id=plugin_id,
                    formatVersion=1,
                    minimumReaderVersion=bad.get('minimumReaderVersion', reader_version),
                    pending=bad.get('pending', None),
                    pendingUninstall=bad.get('pendingUninstall', False),
                )),
            )
            entries.append(entry)
    return json.dumps(dict(
        candidateReaderVersion=reader_version,
        candidateSha256='0' * 64,
        compatible=not incompatible,
        entries=entries,
    ))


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

    def test_only_registered_agent_keys_retire(self):
        migration = importlib.import_module('migrate-env-to-botagent')
        keys = ['QQCHAT_AGENT_HOST', 'QQCHAT_AGENT_MODEL', 'QQCHAT_AGENT_TIMEOUT', 'QQCHAT_AGENT_WORKDIR']
        for unknown in ('QQCHAT_AGENT_NEW', 'QQCHAT_AGENT_HOST_FILE'):
            self.assertFalse(migration._plan_env_transform(unknown + '=example\n')['ok'])
            (self.app / 'docker-compose.yml').write_text(self.config.replace('QQCHAT_MODEL:', unknown + ':'), encoding='utf-8')
            with self.assertRaisesRegex(ValueError, 'Unknown'):
                prepare(self.app, Path(self.tmp.name) / 'rejected', self.target.service)
        old = ''.join('      ' + key + ': synthetic\n' for key in keys)
        (self.app / 'docker-compose.yml').write_text(self.config.replace('    environment:\n', '    environment:\n' + old), encoding='utf-8')
        (self.app / '.env').write_text(''.join(key + '=synthetic\n' for key in keys) + 'MODEL_API_KEY=synthetic\n', encoding='utf-8')
        stage = Path(self.tmp.name) / 'converted'
        prepare(self.app, stage, self.target.service)
        for filename in ('.env', 'docker-compose.yml'):
            self.assertNotIn('QQCHAT_', (stage / filename).read_text(encoding='utf-8'))

    def test_paths_and_owner_authority(self):
        data = self.app / 'data'
        data.mkdir()
        db = data / 'botagent.db'; db.touch()
        plugins = data / 'plugins'; plugins.mkdir()
        self.assertEqual(d.transition_paths(data), (db, plugins, '/data/plugins'))
        inner = data / 'data'; inner.mkdir()
        (inner / 'botagent.db').touch()
        with self.assertRaisesRegex(ValueError, 'single matching'):
            d.transition_paths(data)
        (inner / 'botagent.db').unlink()
        if os.name == 'posix' and os.geteuid() == 0:
            item = plugins / 'entry'; item.touch()
            for identity in ((0, 10001), (10001, 0), (10002, 10002)):
                with self.subTest(identity=identity):
                    os.chown(item, *identity)
                    with self.assertRaisesRegex(ValueError, 'UID 10001'):
                        pt.volume.inventory(data, db, plugins, allow_root=True)
                    self.assertEqual(pt.owner(item), list(identity))
            item.unlink()
            os.link(db, item)
            with self.assertRaisesRegex(ValueError, 'Multiply linked'):
                pt.volume.inventory(data, db, plugins, allow_root=True)
            item.unlink(); item.symlink_to(db)
            with self.assertRaisesRegex(ValueError, 'Linked'):
                pt.volume.inventory(data, db, plugins, allow_root=True)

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

    def test_regular_cd_rejects_transition_and_unbound_points_before_switch(self):
        data = self.app / 'data'
        (data / 'data/plugins').mkdir(parents=True)
        stamp = '20261209T000000Z'
        snapshot = self.app / ('rollback-release-' + stamp) / 'botagent.db'
        snapshot.parent.mkdir()
        def schema(path, version):
            with contextlib.closing(sqlite3.connect(path)) as db:
                db.execute(f'PRAGMA user_version={version}')
        live = data / 'data/botagent.db'
        schema(live, 20)
        schema(snapshot, 20)
        topology = self.target._asdict()
        record = dict(topology=topology, format=2, transition=False, stamp=stamp, runtime=str(data),
                      webRoot=str(self.web), web='verified', databasePath='data/botagent.db', oldVersion='0.1.0',
                      database=dict(version=20), pluginsPath='data/plugins', pluginsExisted=True)
        def check(**changes):
            pt.check_regular_recovery(self.app, data, self.web, stamp, 'all', topology, dict(record, **changes))
        check()
        for change in (dict(transition=True), dict(format=3), dict(web=None), dict(webRoot='other'),
                       dict(runtime='other'), dict(database=dict(version=19)), dict(pluginsPath='plugins'),
                       dict(databasePath='botagent.db'), dict(oldVersion=''), dict(oldVersion='unknown'), dict(pluginsExisted=False),
                       dict(stamp='other'), dict(topology={})):
            with self.subTest(change=change), self.assertRaises(ValueError):
                check(**change)
        for version in (0, 15, 18, 19, 21):
            with self.subTest(version=version), self.assertRaises(ValueError):
                check(database=dict(version=version))
            for path in (live, snapshot):
                schema(path, version)
                with self.subTest(version=version, path=path), self.assertRaises(ValueError):
                    check()
                schema(path, 20)
        (data / 'botagent.db').touch()
        with self.assertRaises(ValueError):
            check()
        (data / 'botagent.db').unlink()
        saved = self.app / ('rollback-web-' + stamp) / 'web'
        saved.mkdir(parents=True)
        pt.bind_web_backup(self.app, data, self.web, stamp, topology)
        pt.check_regular_recovery(self.app, data, self.web, stamp, 'web', topology, None)
        (saved / 'extra').touch()
        with self.assertRaises(ValueError):
            pt.check_regular_recovery(self.app, data, self.web, stamp, 'web', topology, None)
        with patch.object(d, 'docker', side_effect=AssertionError('premature Docker access')):
            for args in (['deploy', '--bundle-dir', 'fixture', '--transition-dir', str(self.stage)],
                         ['deploy', '--bundle-dir', 'fixture', '--migrate-root-owner'],
                         ['rollback', '--stamp', '20260230T120000Z']):
                with self.assertRaises(ValueError):
                    d.main([*args, '--regular-cd', '--data-dir', str(data)])

    def test_mixed_scope_retention_keeps_and_expires_pairs(self):
        def rotate(day, scope):
            stamp = f'202612{day:02}T000000Z'
            for prefix in ('rollback-release-', 'rollback-web-'):
                if (scope == 'backend' and prefix == 'rollback-web-') or (scope == 'web' and prefix == 'rollback-release-'):
                    continue
                name = prefix + stamp
                (self.app / name).mkdir()
                d.prune_old_rollbacks(self.app, prefix, 5, {name})
        rotate(1, 'all')
        backend = self.app / 'rollback-release-20261201T000000Z'
        web = self.app / 'rollback-web-20261201T000000Z'
        for day in range(2, 9):
            rotate(day, 'web')
            self.assertTrue(backend.is_dir() and web.is_dir())
        self.assertFalse((self.app / 'rollback-web-20261202T000000Z').exists())
        for day in range(9, 15):
            rotate(day, 'backend')
        self.assertFalse(backend.exists() or web.exists())

    def test_history_cleanup_failure_still_writes_sanitized_deployment_receipt(self):
        bundle = self.stage / 'bundle'
        bundle.mkdir()
        for name in ('app.tar.gz', 'web.tar.gz', 'Dockerfile.app'):
            (bundle / name).write_bytes(b'synthetic')
        (bundle / 'SHA256SUMS.txt').write_text(''.join(f'{pt.digest(p)}  {p.name}\n' for p in bundle.iterdir()), encoding='utf-8')
        for prefix in ('rollback-release-', 'rollback-web-'):
            for day in range(1, 7):
                (self.app / f'{prefix}2024010{day}T000000Z').mkdir()
        for day in range(1, 7):
            (self.app / f'rollback-web-2024020{day}T000000Z').mkdir()
        oldest = self.app / 'rollback-release-20240101T000000Z'
        pair = self.app / 'rollback-web-20240101T000000Z'
        independent = self.app / 'rollback-web-20240201T000000Z'
        def deny(path):
            if path == oldest:
                raise PermissionError('synthetic-private-marker')
            if path == independent:
                raise OSError('synthetic-private-marker')
            self.fail('Unexpected deletion of a protected snapshot')
        output = self.stage / 'receipt.json'
        with (patch.object(d, 'container_identity', return_value='safe'), patch.object(d.Topology, 'check_target'),
              patch.object(d, 'deploy_web_stage', return_value=dict(status='ok', rollbackDir=str(self.app))),
              patch.object(d, 'deploy_backend_stage', return_value=dict(status='ok', version='1.5.0')),
              patch.object(d, 'prune_old_image_tags') as tags, patch.object(d.shutil, 'rmtree', side_effect=deny) as delete,
              patch.object(d, 'log_step') as log):
            self.assertEqual(d.main(['deploy', '--bundle-dir', str(bundle), '--app-dir', str(self.app),
                                     '--web-dir', str(self.web), '--min-free-mb', '0', '--public-log-safe',
                                     '--receipt-out', str(output)]), 0)
            tags.assert_not_called()
            self.assertEqual([call.args[0] for call in delete.call_args_list], [oldest, independent])
            text = output.read_text(encoding='utf-8')
            self.assertEqual(log.call_args.args[0], text.strip())
            self.assertNotIn('synthetic-private-marker', text)
            self.assertNotIn('rollbackDir', text)
            data = json.loads(text)
            self.assertEqual(data['backend'], dict(status='ok', version='1.5.0', rollbackCleanup='permission_denied'))
            self.assertEqual(data['web'], dict(status='ok', rollbackCleanup='io_error'))
            self.assertTrue(oldest.is_dir() and pair.is_dir())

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
        self.full_window()

    def test_root_owner_window_and_exact_sqlite_recovery(self):
        self.full_window(legacy_owner=True)

    def test_private_runtime_modes_and_exact_permission_rollback(self):
        self.full_window(legacy_owner=True, preexisting_log=True)

    def test_nested_log_adoption_rejects_mode_drift(self):
        runtime = self.app / 'data'
        logs = runtime / 'data/logs'
        logs.mkdir(parents=True)
        log = logs / 'botagent.log'
        log.write_bytes(b'prior startup\n')
        if os.name == 'posix' and os.geteuid() == 0:
            os.chown(log, *pt.volume.APP_ID)
            log.chmod(0o644)
            paths = {'data/logs/botagent.log': pt.metadata(log)}
            log.chmod(0o666)
            with self.assertRaisesRegex(ValueError, 'metadata changed'):
                pt.volume.adopt_external(runtime, paths, 'data/botagent.db')
            self.assertEqual(pt.metadata(log), [10001, 10001, 0o666])
            log.chmod(0o644)
            pt.volume.adopt_external(runtime, paths, 'data/botagent.db')
            self.assertEqual(pt.metadata(log), [10001, 10001, 0o600])
        self.assertEqual(log.read_bytes(), b'prior startup\n')

    def test_runtime_shadow_dirs_cleared_on_stop_succeed_and_rollback(self):
        self.full_window(legacy_owner=True, runtime_shadows=True)

    def test_rollback_skips_missing_rotated_botagent_log(self):
        self.full_window(legacy_owner=True, preexisting_log=True, delete_log_before_rollback=True)

    def test_transition_candidate_preflight_allows_legacy_builtin_system_contract_digest(self):
        legacy_platforms = ('system.platform-feishu', 'system.platform-qq-official', 'system.platform-qq-private')
        extra_dirs = sorted(pt.BUILTIN_SYSTEM) + ['community.sample']
        all_ids = set(pt.OFFICIAL) | set(extra_dirs)
        old_stdout = _preflight_report(all_ids)
        cand_stdout = _preflight_report(
            all_ids,
            incompatible={pid: dict(code='plugin_metadata_unreadable') for pid in legacy_platforms},
        )
        self.full_window(
            legacy_owner=True,
            extra_plugin_dirs=extra_dirs,
            old_preflight_result=subprocess.CompletedProcess([], 0, old_stdout, ''),
            candidate_preflight_result=subprocess.CompletedProcess([], 3, cand_stdout, ''),
        )

    def test_transition_candidate_preflight_rejects_official_or_community_incompatible(self):
        if os.name == 'posix' and os.geteuid() != 0:
            return
        extra_dirs = sorted(pt.BUILTIN_SYSTEM) + ['community.sample']
        all_ids = set(pt.OFFICIAL) | set(extra_dirs)
        old_stdout = _preflight_report(all_ids)
        for bad_id in ('preset.feature.digest', 'community.sample'):
            with self.subTest(bad_id=bad_id):
                cand_stdout = _preflight_report(
                    all_ids,
                    incompatible={bad_id: dict(code='plugin_metadata_unreadable')},
                )
                self._assert_candidate_preflight_rejected_and_rolled_back(
                    extra_dirs,
                    subprocess.CompletedProcess([], 0, old_stdout, ''),
                    subprocess.CompletedProcess([], 3, cand_stdout, ''),
                )

    def test_transition_candidate_preflight_rejects_unexpected_code_malformed_or_missing_old_entry(self):
        plugins = Path(self.tmp.name) / 'plugins-preflight-cases'
        plugins.mkdir()
        extra_dirs = sorted(pt.BUILTIN_SYSTEM) + ['community.sample']
        all_ids = set(pt.OFFICIAL) | set(extra_dirs)
        for pid in all_ids:
            (plugins / pid).mkdir()
        old_ok = subprocess.CompletedProcess([], 0, _preflight_report(all_ids), '')
        target_id = 'system.platform-feishu'

        # 验证正例直接通过。
        cand_ok = subprocess.CompletedProcess(
            [], 3, _preflight_report(all_ids, incompatible={target_id: dict(code='plugin_metadata_unreadable')}), ''
        )
        d._verify_transition_candidate_preflight(old_ok, cand_ok, plugins)

        bad_cases = [
            ('unexpected_code', old_ok, subprocess.CompletedProcess(
                [], 3, _preflight_report(all_ids, incompatible={target_id: dict(code='plugin_state_reader_incompatible')}), '')),
            ('non_json_candidate', old_ok, subprocess.CompletedProcess([], 3, 'not-json', '')),
            ('empty_old_stdout', subprocess.CompletedProcess([], 0, '', ''), cand_ok),
            ('missing_old_builtin_entry', subprocess.CompletedProcess(
                [], 0, _preflight_report(all_ids - {target_id}), ''), cand_ok),
            ('fingerprint_mismatch', old_ok, subprocess.CompletedProcess(
                [], 3, _preflight_report(all_ids, incompatible={
                    target_id: dict(code='plugin_metadata_unreadable', fingerprint='sha256:' + 'f' * 64),
                }), '')),
            ('exit_code_2', old_ok, subprocess.CompletedProcess([], 2, cand_ok.stdout, '')),
            ('exit_code_1', old_ok, subprocess.CompletedProcess([], 1, cand_ok.stdout, '')),
            ('recovery_pending', old_ok, subprocess.CompletedProcess(
                [], 3, _preflight_report(all_ids, incompatible={
                    target_id: dict(code='plugin_metadata_unreadable', pending={'version': '1.0.1'}),
                }), '')),
            ('recovery_reader_too_new', old_ok, subprocess.CompletedProcess(
                [], 3, _preflight_report(all_ids, incompatible={
                    target_id: dict(code='plugin_metadata_unreadable', minimumReaderVersion=99),
                }), '')),
            ('missing_disk_entry', old_ok, subprocess.CompletedProcess(
                [], 3, _preflight_report(all_ids - {'community.sample'},
                                         incompatible={target_id: dict(code='plugin_metadata_unreadable')}), '')),
        ]
        for label, old_res, cand_res in bad_cases:
            with self.subTest(case=label), self.assertRaisesRegex(RuntimeError, 'Candidate reader rejected'):
                d._verify_transition_candidate_preflight(old_res, cand_res, plugins)

        # 非内置的伪造 system.* 目录同样必须 Fail-Closed 拒绝。
        (plugins / 'system.evil').mkdir()
        evil_ids = all_ids | {'system.evil'}
        with self.assertRaisesRegex(RuntimeError, 'Candidate reader rejected'):
            d._verify_transition_candidate_preflight(
                subprocess.CompletedProcess([], 0, _preflight_report(evil_ids), ''),
                subprocess.CompletedProcess(
                    [], 3, _preflight_report(evil_ids, incompatible={'system.evil': dict(code='plugin_metadata_unreadable')}), ''
                ),
                plugins,
            )

        # 端到端验证反例在 deploy_backend_stage 中触发完整自动回滚。
        if os.name != 'posix' or os.geteuid() == 0:
            self._assert_candidate_preflight_rejected_and_rolled_back(
                extra_dirs,
                old_ok,
                subprocess.CompletedProcess(
                    [], 3, _preflight_report(all_ids, incompatible={target_id: dict(code='plugin_state_reader_incompatible')}), ''
                ),
            )

    def test_non_transition_preflight_still_rejects_builtin_system_exit_3(self):
        with tempfile.TemporaryDirectory() as td:
            base = Path(td)
            app = base / 'app'
            runtime = app / 'data'
            plugins = runtime / 'plugins'
            plugins.mkdir(parents=True)
            (plugins / 'system.platform-feishu').mkdir()
            (app / 'docker-compose.yml').write_text(
                'services:\n  host:\n    image: fixture/image:latest\n    container_name: fixture-app\n'
                '    environment:\n      BOTAGENT_MODEL: synthetic\n',
                encoding='utf-8',
            )
            candidate = base / 'candidate.bin'
            candidate.write_bytes(b'next')
            actions = []
            report = _preflight_report(
                ['system.platform-feishu'],
                incompatible={'system.platform-feishu': dict(code='plugin_metadata_unreadable')},
            )
            def engine(args, **kwargs):
                actions.append(args)
                if args[0] == 'build':
                    Path(args[args.index('--iidfile') + 1]).write_text('candidate', encoding='utf-8')
                if args[0] == 'create':
                    return OK('inspection')
                if args[0] == 'cp':
                    Path(args[-1]).write_bytes(b'synthetic dll')
                if args[0] == 'run' and '--check-plugin-state' in args:
                    return subprocess.CompletedProcess([], 3, report, '')
                if args[:2] == ['image', 'inspect']:
                    return OK('old')
                if args[0] == 'inspect' and 'Config.Labels' in args[2]:
                    return OK(f'/{self.target.app} {self.target.project} {self.target.service}')
                return OK()
            with (patch.object(d, 'container_identity', return_value='untouched'),
                  patch.object(d, 'container_networks', return_value=['fixture-v4']),
                  patch.object(d, 'container_image_id', return_value='old'),
                  patch.object(d, 'docker', side_effect=engine)):
                with self.assertRaisesRegex(RuntimeError, r'preflight rejected candidate \(rc=3\)'):
                    d.deploy_backend_stage(self.target, candidate, candidate, app, runtime, '20261211T000001Z',
                                           'untouched', 'http://127.0.0.1:1', '0.1.0', 1, False)
            self.assertIn(['start', self.target.app], actions)

    def _assert_candidate_preflight_rejected_and_rolled_back(self, extra_dirs, old_res, cand_res):
        with tempfile.TemporaryDirectory() as td:
            base = Path(td)
            app, web, stage = (base / n for n in ('app', 'web', 'stage'))
            app.mkdir(); web.mkdir()
            t = self.target
            (app / 'docker-compose.yml').write_text(self.config, encoding='utf-8')
            shutil.copyfile(self.app / '.env', app / '.env')
            prepare(app, stage, t.service)
            runtime = app / 'data'; data = runtime / 'data'
            plugins, db = data / 'plugins', data / 'botagent.db'
            data.mkdir(parents=True)
            package_set(plugins, '2.0.0')
            for extra in extra_dirs:
                (plugins / extra).mkdir()
                (plugins / extra / 'installed.json').write_text(json.dumps({'id': extra}), encoding='utf-8')
            package_set(stage / 'plugins', '0.1.0')
            (runtime / 'logs').mkdir()
            for name in ('Dockerfile.app', 'app.tar.gz'):
                (app / name).write_text('prior', encoding='utf-8')
            (web / 'index.html').write_text('old web', encoding='utf-8')
            stamp = '20261211T000002Z'
            shutil.copytree(web, app / ('rollback-web-' + stamp) / 'web')
            with contextlib.closing(sqlite3.connect(db)) as conn:
                conn.executescript('PRAGMA user_version=19; CREATE TABLE meta(key TEXT, value TEXT); '
                                   'CREATE TABLE model_providers(secret_key_ref TEXT);')
                conn.execute('INSERT INTO model_providers VALUES(?)', ('secret:fixture',))
                conn.execute('INSERT INTO meta VALUES(?,?)', ('plugins_state', json.dumps({'preset.feature.token-quota': False})))
                conn.commit()
            before_plugins = pt.tree_hash(plugins)
            expected_env = t.model(app, historical=True)['services'][t.service]['environment']
            current = dict(image='old', latest='old', running=True)
            def engine(args, **kwargs):
                if args[0] == 'build': Path(args[args.index('--iidfile') + 1]).write_text('candidate', encoding='utf-8')
                if args[0] == 'create': return OK('inspection')
                if args[0] == 'cp': Path(args[-1]).write_bytes(b'synthetic dll')
                if args[0] == 'stop': current['running'] = False
                if args[0] == 'run':
                    return cand_res if 'candidate' in args else old_res
                if args[:2] == ['image', 'inspect']: return OK('old')
                if args[0] == 'tag' and args[-1].endswith(':latest'):
                    current['latest'] = 'old' if ':prev-release-' in args[1] else args[1]
                if args[0] == 'inspect':
                    if 'Config.Labels' in args[2]: return OK(f'/{t.app} {t.project} {t.service}')
                    if '.Config.Env' in args[2]: return OK(json.dumps([k + '=' + v for k, v in expected_env.items()]))
                    if '.Mounts' in args[2]: return OK(json.dumps([dict(Destination='/data', Source=str(runtime), Type='bind', RW=True)]))
                    if '.State.Health' in args[2]: return OK('running healthy')
                return OK()
            def recreate(target, root, networks):
                current.update(image=current['latest'], running=True)
                return []
            def http(url, **kwargs):
                body = dict(ready=True, onebot='connected') if url.endswith('/readyz') else dict(version='2.4.0')
                return 200, {}, json.dumps(body)
            candidate = base / 'candidate.bin'; candidate.write_bytes(b'next')
            with (patch.object(d, 'container_identity', return_value='untouched'),
                  patch.object(d, 'container_networks', return_value=['fixture-v4']),
                  patch.object(d, 'container_image_id', side_effect=lambda n: current['image']),
                  patch.object(d, 'docker', side_effect=engine),
                  patch.object(d.Topology, 'recreate', recreate),
                  patch.object(d, 'http_request', side_effect=http)):
                with self.assertRaisesRegex(RuntimeError, 'Candidate reader rejected'):
                    d.deploy_backend_stage(t, candidate, candidate, app, runtime, stamp, 'untouched',
                                           'http://127.0.0.1:1', '0.1.0', 1, False, stage, web, lambda: None,
                                           migrate_root_owner=True)
            self.assertEqual(current['image'], 'old')
            self.assertTrue(current['running'])
            self.assertEqual(pt.tree_hash(plugins), before_plugins)
            self.assertEqual(pt.db_state(db, True)[0], 19)

    def test_runtime_shadow_tree_hash_boundaries_and_fail_closed(self):
        plugins = Path(self.tmp.name) / 'plugins-shadow'
        plugins.mkdir()
        package_set(plugins, '2.0.0')
        (plugins / '.governance.json').write_text('{"mode":"strict"}', encoding='utf-8')
        base_ignored = pt.tree_hash(plugins, ignore_runtime_shadows=True)
        base_full = pt.tree_hash(plugins)

        # 顶层合法 .runtime-<32hex> 目录增删改不影响忽略影子后的持久化摘要，但影响完整摘要。
        shadow_a = plugins / ('.runtime-' + '0123456789abcdef' * 2)
        (shadow_a / 'nested').mkdir(parents=True)
        (shadow_a / 'nested' / 'plugin.dll').write_bytes(b'shadow-payload')
        self.assertEqual(pt.tree_hash(plugins, ignore_runtime_shadows=True), base_ignored)
        self.assertNotEqual(pt.tree_hash(plugins), base_full)

        # 同名常规文件（非目录）不得被豁免。
        shadow_file = plugins / ('.runtime-' + 'fedcba9876543210' * 2)
        shadow_file.write_bytes(b'not-a-dir')
        self.assertNotEqual(pt.tree_hash(plugins, ignore_runtime_shadows=True), base_ignored)
        shadow_file.unlink()
        self.assertEqual(pt.tree_hash(plugins, ignore_runtime_shadows=True), base_ignored)

        # 非法命名与嵌套 .runtime-<32hex> 目录均不得被豁免。
        for rel in ('.runtime-bad', '.runtime-1234', '.runtime-' + 'A' * 32,
                    '.runtime-' + 'a' * 32 + '-extra', 'runtime-' + 'a' * 32,
                    'preset.feature.digest/.runtime-' + 'a' * 32):
            with self.subTest(rel=rel):
                target = plugins / rel
                target.mkdir(parents=True)
                (target / 'x').write_bytes(b'1')
                self.assertNotEqual(pt.tree_hash(plugins, ignore_runtime_shadows=True), base_ignored)
                shutil.rmtree(target)
                self.assertEqual(pt.tree_hash(plugins, ignore_runtime_shadows=True), base_ignored)

        # 持久化文件变更必须改变摘要。
        (plugins / '.governance.json').write_text('{"mode":"tampered"}', encoding='utf-8')
        self.assertNotEqual(pt.tree_hash(plugins, ignore_runtime_shadows=True), base_ignored)
        (plugins / '.governance.json').write_text('{"mode":"strict"}', encoding='utf-8')
        self.assertEqual(pt.tree_hash(plugins, ignore_runtime_shadows=True), base_ignored)

        # 符号链接（顶层影子目录本身或其内部）必须 Fail-Closed 拒绝。
        if os.name == 'posix':
            link_inside = shadow_a / 'escape'
            link_inside.symlink_to(plugins / '.governance.json')
            with self.assertRaisesRegex(ValueError, 'Linked'):
                pt.tree_hash(plugins, ignore_runtime_shadows=True)
            link_inside.unlink()

            link_shadow = plugins / ('.runtime-' + 'bbbbbbbbbbbbbbbb' * 2)
            link_shadow.symlink_to(shadow_a)
            with self.assertRaisesRegex(ValueError, 'Linked'):
                pt.tree_hash(plugins, ignore_runtime_shadows=True)
            link_shadow.unlink()

    def test_persistent_or_invalid_change_during_stop_fails_closed(self):
        if os.name == 'posix' and os.geteuid() != 0:
            return
        cases = [
            ('persistent_installed_json',
             lambda p: None,
             lambda p: (p / 'preset.feature.digest/installed.json').write_text('{}', encoding='utf-8')),
            ('persistent_zip',
             lambda p: None,
             lambda p: next((p / 'preset.feature.digest/releases').glob('*.zip')).write_bytes(b'tampered')),
            ('persistent_governance',
             lambda p: (p / '.governance.json').write_text('{"v":1}', encoding='utf-8'),
             lambda p: (p / '.governance.json').write_text('{"v":2}', encoding='utf-8')),
            ('invalid_shadow_name',
             lambda p: (p / '.runtime-bad').mkdir(),
             lambda p: shutil.rmtree(p / '.runtime-bad')),
            ('nested_shadow_dir',
             lambda p: (p / ('preset.feature.digest/.runtime-' + 'c' * 32)).mkdir(),
             lambda p: shutil.rmtree(p / ('preset.feature.digest/.runtime-' + 'c' * 32))),
            ('shadow_regular_file',
             lambda p: (p / ('.runtime-' + 'd' * 32)).write_bytes(b'file'),
             lambda p: (p / ('.runtime-' + 'd' * 32)).unlink()),
        ]
        for label, prepare_fn, mutate_fn in cases:
            with self.subTest(case=label):
                self._assert_stop_mutation_blocked(prepare_fn, mutate_fn)

    def _assert_stop_mutation_blocked(self, prepare_fn, mutate_fn):
        with tempfile.TemporaryDirectory() as td:
            base = Path(td)
            app, web, stage = (base / n for n in ('app', 'web', 'stage'))
            app.mkdir(); web.mkdir()
            t = self.target
            (app / 'docker-compose.yml').write_text(self.config, encoding='utf-8')
            shutil.copyfile(self.app / '.env', app / '.env')
            prepare(app, stage, t.service)
            runtime = app / 'data'; data = runtime / 'data'
            plugins, db = data / 'plugins', data / 'botagent.db'
            data.mkdir(parents=True)
            package_set(plugins, '2.0.0')
            package_set(stage / 'plugins', '0.1.0')
            (runtime / 'logs').mkdir()
            for name in ('Dockerfile.app', 'app.tar.gz'):
                (app / name).write_text('prior', encoding='utf-8')
            (web / 'index.html').write_text('old web', encoding='utf-8')
            stamp = '20261211T000000Z'
            shutil.copytree(web, app / ('rollback-web-' + stamp) / 'web')
            with contextlib.closing(sqlite3.connect(db)) as conn:
                conn.executescript('PRAGMA user_version=19; CREATE TABLE meta(key TEXT, value TEXT); '
                                   'CREATE TABLE model_providers(secret_key_ref TEXT);')
                conn.execute('INSERT INTO model_providers VALUES(?)', ('secret:fixture',))
                conn.execute('INSERT INTO meta VALUES(?,?)', ('plugins_state', json.dumps({'preset.feature.token-quota': False})))
                conn.commit()
            prepare_fn(plugins)
            expected_env = t.model(app, historical=True)['services'][t.service]['environment']
            actions = []
            def engine(args, **kwargs):
                actions.append(args)
                if args[0] == 'build': Path(args[args.index('--iidfile') + 1]).write_text('candidate', encoding='utf-8')
                if args[0] == 'create': return OK('inspection')
                if args[0] == 'cp': Path(args[-1]).write_bytes(b'synthetic dll')
                if args[0] == 'stop':
                    mutate_fn(plugins)
                if args[0] == 'inspect':
                    if 'Config.Labels' in args[2]: return OK(f'/{t.app} {t.project} {t.service}')
                    if '.Config.Env' in args[2]: return OK(json.dumps([k + '=' + v for k, v in expected_env.items()]))
                    if '.Mounts' in args[2]: return OK(json.dumps([dict(Destination='/data', Source=str(runtime), Type='bind', RW=True)]))
                    if '.State.Health' in args[2]: return OK('running healthy')
                return OK()
            def http(url, **kwargs):
                body = dict(ready=True, onebot='connected') if url.endswith('/readyz') else dict(version='2.4.0')
                return 200, {}, json.dumps(body)
            candidate = base / 'candidate.bin'; candidate.write_bytes(b'next')
            with (patch.object(d, 'container_identity', return_value='untouched'),
                  patch.object(d, 'container_networks', return_value=['fixture-v4']),
                  patch.object(d, 'container_image_id', return_value='old'),
                  patch.object(d, 'docker', side_effect=engine),
                  patch.object(d, 'http_request', side_effect=http)):
                with self.assertRaisesRegex(RuntimeError, 'Transition input changed before snapshot'):
                    d.deploy_backend_stage(t, candidate, candidate, app, runtime, stamp, 'untouched',
                                           'http://127.0.0.1:1', '0.1.0', 1, False, stage, web, lambda: None,
                                           migrate_root_owner=True)
            self.assertIn(['start', t.app], actions)

    def test_checked_path_rejects_cross_device_mount(self):
        data = self.app / 'data'
        data.mkdir()
        db = data / 'botagent.db'; db.touch()
        plugins = data / 'plugins'; plugins.mkdir()
        (plugins / 'submount').mkdir()
        real_lstat = Path.lstat
        def fake_lstat(path_self):
            st = real_lstat(path_self)
            if path_self.name == 'submount':
                return types.SimpleNamespace(
                    st_mode=st.st_mode,
                    st_dev=st.st_dev + 1,
                    st_file_attributes=getattr(st, 'st_file_attributes', 0),
                )
            return st
        with patch.object(Path, 'lstat', fake_lstat):
            with self.assertRaisesRegex(ValueError, 'Cross-device'):
                pt.volume.checked_path(data, 'plugins/submount')
            with (patch.object(pt.volume, 'owner', return_value=list(pt.volume.APP_ID)),
                  self.assertRaisesRegex(ValueError, 'Cross-device')):
                pt.volume.inventory(data, db, plugins, allow_root=True)

    def full_window(self, *, legacy_owner=False, official_stage=None, report=None, old_versions=None, switches=None,
                    reader=None, runtime_shadows=False, preexisting_log=False, delete_log_before_rollback=False,
                    extra_plugin_dirs=None, old_preflight_result=None, candidate_preflight_result=None):
        stamp, t = '20261209T000000Z', self.target
        runtime = self.app / 'data'; data = runtime / 'data'
        plugins, db = data / 'plugins', data / 'botagent.db'
        data.mkdir(parents=True)
        package_set(plugins, '2.0.0')
        for extra in (extra_plugin_dirs or ()):
            (plugins / extra).mkdir(exist_ok=True)
            (plugins / extra / 'installed.json').write_text(json.dumps({'id': extra}), encoding='utf-8')
        if old_versions:
            for plugin, version in old_versions.items():
                folder = plugins / plugin
                metadata = folder / 'installed.json'
                release = json.loads(metadata.read_text(encoding='utf-8'))
                old = next((folder / 'releases').glob('*.zip'))
                payload = (plugin + version).encode()
                old.write_bytes(payload)
                sha = pt.digest(old)
                old.rename(old.with_name(f'{version}-{sha}.zip'))
                release['active'].update(version=version, sha256=sha, minimumHostVersion=version)
                metadata.write_text(json.dumps(release), encoding='utf-8')
        if official_stage:
            shutil.copytree(official_stage, self.stage / 'plugins')
        else:
            package_set(self.stage / 'plugins', '0.1.0')
        (plugins / next(iter(sorted(pt.OFFICIAL))) / 'config').mkdir()
        (runtime / 'logs').mkdir()
        if preexisting_log:
            (runtime / 'logs/botagent.log').write_text('prior startup\n', encoding='utf-8')
            (runtime / 'logs/botagent.log').chmod(0o644)
        active_shadows = []
        if runtime_shadows:
            for hex_id in ('1' * 32, '2' * 32):
                shadow = plugins / ('.runtime-' + hex_id)
                (shadow / 'bin').mkdir(parents=True)
                (shadow / 'bin/entry.dll').write_bytes(b'ephemeral')
                active_shadows.append(shadow)
            # 同时保留一个异常崩溃遗留的孤立影子目录，验证停机后仍留存时冷备与回滚同样一致。
            orphan_shadow = plugins / ('.runtime-' + 'e' * 32)
            orphan_shadow.mkdir()
            (orphan_shadow / 'leftover.txt').write_text('orphan', encoding='utf-8')
        for path in ('Dockerfile.app', 'app.tar.gz'):
            (self.app / path).write_text('prior', encoding='utf-8')
        (self.web / 'index.html').write_text('old web', encoding='utf-8')
        backup = self.app / ('rollback-web-' + stamp) / 'web'
        shutil.copytree(self.web, backup)
        origin = Path(self.tmp.name) / 'source.db'
        with contextlib.closing(sqlite3.connect(origin)) as conn:
            conn.executescript('PRAGMA journal_mode=WAL; PRAGMA user_version=19; CREATE TABLE meta(key TEXT, value TEXT); '
                               'CREATE TABLE model_providers(secret_key_ref TEXT);')
            conn.execute('INSERT INTO model_providers VALUES(?)', ('secret:fixture',))
            conn.execute('INSERT INTO meta VALUES(?,?)', ('plugins_state', json.dumps(switches or {'preset.feature.token-quota': False})))
            conn.commit()
            for suffix in ('', '-wal', '-shm'):
                pt.copy_file(Path(str(origin) + suffix), Path(str(db) + suffix))
        legacy_db = data / 'qqchat.db'
        legacy_db.write_bytes(b'inactive fixture')
        legacy_db.chmod(0o600)
        config_dir = plugins / next(iter(sorted(pt.OFFICIAL))) / 'config'
        config_dir.chmod(0o750)
        (config_dir / 'fixture').write_bytes(b'prior mode')
        (config_dir / 'fixture').chmod(0o640)
        if os.name == 'posix':
            if os.geteuid() != 0:
                info = db.stat()
                if (info.st_uid, info.st_gid) == pt.volume.APP_ID:
                    self.assertEqual(pt.owner(db, True), list(pt.volume.APP_ID))
                else:
                    with self.assertRaisesRegex(ValueError, 'UID 10001'):
                        pt.owner(db, True)
                return
            if legacy_owner:
                plugins.chmod(0o755)
                for folder in (runtime, data, runtime / 'logs'):
                    folder.chmod(0o777)
                with self.assertRaisesRegex(ValueError, 'UID 10001'):
                    pt.volume.inventory(runtime, db, plugins, allow_root=False)
            else:
                pt.permissions(runtime, [10001, 10001])
        def inactive():
            return (pt.digest(legacy_db), pt.metadata(legacy_db), legacy_db.stat().st_ino, legacy_db.stat().st_mtime_ns)
        inactive_before = inactive()
        before = (pt.file_set(self.app), pt.tree_hash(plugins, ignore_runtime_shadows=runtime_shadows),
                  pt.db_state(db, True), pt.tree_hash(self.web))
        expected_env = t.model(self.app, historical=True)['services'][t.service]['environment']
        schema_sql = (ROOT / 'src/BotAgent.Storage/Schema/host.naming.19-20.up.sql').read_text(encoding='utf-8')
        current = dict(image='old', latest='old', running=True, mode='old', incompatible=False)
        nets = ['fixture-v4', 'fixture-v6']; actions = []
        cold = {}
        def engine(args, **kwargs):
            actions.append(args)
            if args[0] == 'build': Path(args[args.index('--iidfile') + 1]).write_text('candidate', encoding='utf-8')
            if args[0] == 'create': return OK('inspection')
            if args[0] == 'cp': Path(args[-1]).write_bytes(b'synthetic dll')
            if args[0] == 'stop':
                if current['running'] and current['image'] == 'old' and not cold:
                    for shadow in active_shadows:
                        if shadow.exists():
                            shutil.rmtree(shadow)
                    cold['sqlite'] = {s: pt.digest(Path(str(db) + s)) for s in ('', '-wal', '-shm')}
                    cold['paths'] = pt.volume.inventory(runtime, db, plugins, allow_root=legacy_owner)
                current['running'] = False
            if args[0] == 'run':
                assert not current['running'] and pt.official_state(plugins, '0.1.0')
                self.assertEqual(args[args.index('--user') + 1], '10001:10001')
                if reader and 'candidate' in args:
                    reader(plugins)
                if current['incompatible']: return subprocess.CompletedProcess([], 2, '', '')
                if 'candidate' in args and candidate_preflight_result is not None:
                    return candidate_preflight_result
                if 'candidate' not in args and old_preflight_result is not None:
                    return old_preflight_result
            if args[:2] == ['image', 'inspect']: return OK('old')
            if args[0] == 'tag' and args[-1].endswith(':latest'):
                current['latest'] = 'old' if ':prev-release-' in args[1] else args[1]
            if args[0] == 'inspect':
                if 'Config.Labels' in args[2]: return OK(f'/{t.app} {t.project} {t.service}')
                if '.Config.Env' in args[2]: return OK(json.dumps([k + '=' + v for k, v in expected_env.items()]))
                if '.Mounts' in args[2]: return OK(json.dumps([dict(Destination='/data', Source=str(runtime), Type='bind', RW=True)]))
                if '.State.Health' in args[2]: return OK('running healthy')
            return OK()
        def recreate(target, root, networks):
            self.assertEqual(networks, nets)
            current.update(image=current['latest'], running=True)
            if current['image'] == 'candidate':
                if os.name == 'posix':
                    if legacy_owner and preexisting_log:
                        for name in ('.', 'data', 'logs'):
                            self.assertEqual(pt.metadata(runtime / name), [10001, 10001, 0o700])
                        self.assertEqual(pt.metadata(runtime / 'logs/botagent.log'), [10001, 10001, 0o600])
                    code = '''
import os, sqlite3, sys
from pathlib import Path
assert (os.getuid(), os.getgid(), os.getgroups()) == (10001, 10001, [])
with sqlite3.connect('botagent.db') as db:
    db.execute('BEGIN IMMEDIATE')
    db.execute("INSERT INTO meta VALUES('fixture-write', '1')")
    db.commit()
    assert db.execute("SELECT count(*) FROM meta WHERE key='fixture-write'").fetchone() == (1,)
    db.executescript(sys.argv[1])
probe = Path('plugins/uid-test')
probe.write_bytes(b'candidate')
assert probe.read_bytes() == b'candidate'
probe.unlink()
Path(sys.argv[2]).write_text('new startup\\n', encoding='utf-8')
'''
                    for parent in (Path(self.tmp.name), self.app): parent.chmod(0o711)
                    child = subprocess.run([sys.executable, '-I', '-c', code, schema_sql + '\nPRAGMA user_version=20;',
                                            str(runtime / 'logs/botagent.log')],
                                           cwd=data, user=10001, group=10001, extra_groups=[], check=True)
                    self.assertEqual(child.returncode, 0)
                else:
                    with contextlib.closing(sqlite3.connect(db)) as c: c.executescript(schema_sql + '\nPRAGMA user_version=20;')
                    (runtime / 'logs/botagent.log').write_text('new startup\n', encoding='utf-8')
                self.assertEqual(pt.credential_counts(db), [1, 1, 0, 0])
                if report is not None:
                    report['candidateMetadata'] = {name: pt.metadata(runtime / name) for name in (
                        'data/botagent.db', 'data/plugins', 'logs', 'data')}
            else:
                self.assertEqual({s: pt.digest(Path(str(db) + s)) for s in cold['sqlite']}, cold['sqlite'])
                expected_paths = {k: v for k, v in cold['paths'].items()
                                  if not (delete_log_before_rollback and k.endswith('/botagent.log'))}
                self.assertEqual({name: pt.metadata(runtime / name) for name in expected_paths}, expected_paths)
                self.assertEqual(inactive(), inactive_before)
                self.assertEqual((pt.file_set(self.app), pt.tree_hash(plugins, ignore_runtime_shadows=runtime_shadows),
                                  pt.db_state(db, True), pt.tree_hash(self.web)), before)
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
            res = d.deploy_backend_stage(*opts, migrate_root_owner=legacy_owner)
            self.assertEqual((res['readyz'], res['newErrorLines'], pt.db_state(db, True)), (200, 0, (20, before[2][1])))
            directory = Path(res['rollbackDir']); marker = directory / '.env'; saved = marker.read_bytes()
            first_cold = cold.copy()
            target_record = pt.read_record(directory, t._asdict(), 'old')
            self.assertEqual(target_record['volume']['paths'], cold['paths'])
            if os.name == 'posix' and legacy_owner and preexisting_log:
                for name in ('.', 'data', 'logs'):
                    self.assertEqual(target_record['volume']['paths'][name], [0, 0, 0o777])
                self.assertEqual(target_record['volume']['paths']['logs/botagent.log'], [0, 0, 0o644])
            self.assertEqual(target_record['volume']['sqlite'], {db.name + s: sha for s, sha in cold['sqlite'].items()})
            for damaged in (directory / 'volume.json', directory / 'sqlite-before/botagent.db-wal'):
                original = damaged.read_bytes()
                damaged.write_bytes(b'damaged')
                checkpoint = len(actions)
                with self.assertRaisesRegex(ValueError, 'Altered'):
                    d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t, self.web)
                self.assertFalse(any(a[0] == 'stop' for a in actions[checkpoint:]))
                damaged.write_bytes(original)
            marker.write_bytes(b'altered'); checkpoint = len(actions)
            with self.assertRaisesRegex(ValueError, 'altered'):
                d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t, self.web)
            self.assertFalse(any(a[0] == 'stop' for a in actions[checkpoint:])); marker.write_bytes(saved)
            with self.assertRaisesRegex(ValueError, 'bound web'):
                d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t)
            if delete_log_before_rollback:
                (runtime / 'logs/botagent.log').unlink()
                if os.name == 'posix':
                    # 悬空符号链接伪装已删除的 botagent.log 仍必须被 Fail-Closed 拦截。
                    (runtime / 'logs/botagent.log').symlink_to(runtime / 'logs/missing-target')
                    with self.assertRaisesRegex(ValueError, 'Linked'):
                        d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t, self.web)
                    (runtime / 'logs/botagent.log').unlink()
            recovered = d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t, self.web)
            self.assertEqual((recovered['version'], recovered['readyz']), ('2.4.0', 200))
            if os.name == 'posix' and not legacy_owner:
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
            cold.clear()
            with self.assertRaisesRegex(RuntimeError, 'preflight rejected'):
                d.deploy_backend_stage(*opts, migrate_root_owner=legacy_owner)
            self.assertEqual(current['image'], 'old')
            self.assertFalse(any(t.napcat in a and a[0] != 'inspect' for a in actions))
            cold.update(first_cold)
            with patch.object(d, 'http_request', return_value=(200, {}, '{"version":"2.4.0","ready":false}')):
                with self.assertRaisesRegex(RuntimeError, 'readiness timeout'):
                    d.restore_backend_from_rollback(directory, self.app, runtime, [], '', 1, t, self.web)
                self.assertFalse(current['running'])
            if report is not None:
                report.update(paths=target_record['volume']['paths'], sqlite=target_record['volume']['sqlite'],
                              pluginCount=len(pt.official_state(plugins)), candidateAccessUid=10001, extraGroups=[],
                              restoredRefs=pt.credential_counts(db), inactiveUnchanged=inactive() == inactive_before,
                              recovered=recovered, preflight=[a[a.index('--check-plugin-state') + 1]
                                                             for a in actions if '--check-plugin-state' in a])


if __name__ == '__main__':
    unittest.main(verbosity=2)
