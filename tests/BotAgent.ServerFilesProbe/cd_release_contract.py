"""Offline truth table and release readback against independent evidence."""
import hashlib
import itertools
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

from ci_gate_contract import ROOT, workflow

sys.path.insert(0, str(ROOT / 'build'))
import cd_policy as policy
import release_evidence as evidence


class PolicyTests(unittest.TestCase):
    def test_truth_table(self):
        tag, preview, main = 'refs/tags/v1.5.0', 'refs/tags/v1.5.0-rc.1', 'refs/heads/main'
        stamp = '20261201T120000Z'
        refs = (tag, preview, main, 'refs/heads/dev', 'refs/heads/Zhaodev', 'refs/tags/v1', 'refs/heads/other')
        rows = itertools.product(('push', 'workflow_dispatch', 'pull_request'), refs,
                                 ('', 'build-only', 'deploy', 'rollback', 'other'), ('all', 'backend', 'web', 'other'),
                                 ('', stamp, '20260230T120000Z', stamp + ' '), ('false', 'true'), ('true', 'false'))
        accepted = rejected = 0
        for row in rows:
            event, ref, action, scope, when, publish, protected = row
            expected = None
            if publish == 'false' and scope != 'other':
                if event == 'push' and not action and scope == 'all' and not when:
                    expected = {tag: 'release', preview: 'preview'}.get(ref)
                if event == 'workflow_dispatch':
                    if action == 'rollback' and ref == main and protected == 'true' and when == stamp:
                        expected = action
                    if action == 'build-only' and ref in refs[:5] and scope == 'all' and not when:
                        expected = action
                    if action == 'deploy' and ref == tag and not when:
                        expected = action
            if expected:
                self.assertEqual(policy.route(*row), expected, row)
                accepted += 1
            else:
                with self.assertRaises(ValueError, msg=str(row)):
                    policy.route(*row)
                rejected += 1
        self.assertEqual((accepted, rejected), (23, 6697))
        self.assertEqual(policy.route('push', tag, '', 'all', '', '', 'false'), 'release')

    def test_publication_and_approval_conditions(self):
        cd = workflow('cd.yml')
        jobs = cd['jobs']
        self.assertEqual(cd['on']['workflow_dispatch']['inputs']['action']['default'], 'build-only')
        self.assertEqual(jobs['build-artifacts']['if'], "${{ needs.verify-ci-gate.outputs.mode != 'rollback' }}")
        for name in ('publish-release', 'publish-ghcr'):
            self.assertEqual(jobs[name]['if'], "${{ github.event_name == 'push' && (needs.build-artifacts.outputs.mode == 'release' || needs.build-artifacts.outputs.mode == 'preview') }}")
            steps = jobs[name]['steps']
            self.assertEqual(steps[0]['with']['ref'], '${{ github.sha }}')
            self.assertIn('python3 build/release_evidence.py', steps[2]['run'])
            self.assertEqual(steps[2]['env']['RECEIPT_SHA256'], '${{ needs.build-artifacts.outputs.receipt }}')
        self.assertEqual(jobs['publish-release']['environment'], 'release')
        self.assertEqual(jobs['publish-release']['permissions'], {'contents': 'write'})
        self.assertEqual(jobs['publish-ghcr']['permissions'], {'contents': 'read', 'packages': 'write'})
        self.assertIn('org.botagent.assets.sha256=', jobs['publish-ghcr']['steps'][-1]['run'])
        production = jobs['deploy-production']
        self.assertEqual(production['environment'], 'production')
        self.assertEqual(production['needs'], ['verify-ci-gate', 'build-artifacts', 'publish-release', 'publish-ghcr'])
        expected = []
        for mode, results in [('release', ('success', 'success', 'success')), ('deploy', ('success', 'skipped', 'skipped')),
                              ('rollback', ('skipped', 'skipped', 'skipped'))]:
            event = 'push' if mode == 'release' else 'workflow_dispatch'
            checks = [f"github.event_name == '{event}'", f"needs.verify-ci-gate.outputs.mode == '{mode}'"]
            checks.extend(f"needs.{job}.result == '{result}'" for job, result in zip(production['needs'][1:], results))
            expected.append('(' + ' && '.join(checks) + ')')
        self.assertEqual(' '.join(production['if'].split()),
                         "${{ !cancelled() && needs.verify-ci-gate.result == 'success' && ( " + ' || '.join(expected) + ' ) }}')
        publish = jobs['publish-release']['steps'][-1]['run']
        self.assertLess(publish.index('gh release create'), publish.rindex('fi\n'))
        self.assertLess(publish.rindex('fi\n'), publish.index('gh release download'))
        self.assertLess(publish.index('gh release download'), publish.index('--readback "$VERIFY"'))
        manual = jobs['build-artifacts']['steps'][-2]
        self.assertEqual(manual['if'], "${{ needs.verify-ci-gate.outputs.mode == 'deploy' }}")
        for marker in ('--readback', 'docker pull', 'org.opencontainers.image.revision', 'org.botagent.assets.sha256'):
            self.assertIn(marker, manual['run'])

    def test_regular_only_and_approved_helpers(self):
        steps = workflow('cd.yml')['jobs']['deploy-production']['steps']
        gate = workflow('cd.yml')['jobs']['verify-ci-gate']['steps']
        for group in (steps, gate):
            check, = [s for s in group if '--approved-tools' in s.get('run', '')]
            self.assertEqual(check['env']['APPROVED_DEPLOYMENT_SHA256'], '${{ vars.CD_APPROVED_DEPLOYMENT_SHA256 }}')
        self.assertEqual(steps[0]['with']['ref'], '${{ github.sha }}')
        self.assertIn('--approved-tools', steps[2]['run'])
        remote = steps[-3]['run']
        self.assertLess(remote.index('python3 build/cd_policy.py'), remote.index('ssh "'))
        self.assertIn('remote_args=(--regular-cd --data-dir "${DEPLOY_DATA_DIR:-$APP_DIR/data}"', remote)
        self.assertIn(' '.join('tools/' + name for name in evidence.ENGINE), remote)
        for forbidden in ('--transition-dir', '--migrate-root-owner', '--allow-unready', '--allow-missing-napcat'):
            self.assertNotIn(forbidden, remote)
        self.assertEqual(evidence.ENGINE, ('deploy-remote.py', 'deployment_point.py', 'deployment_volume.py'))
        policy.check_config({})
        policy.check_config(dict(DEPLOY_DATA_DIR='/srv/runtime'))
        for env in (dict(DEPLOY_APP_CONTAINER='other'), dict(DEPLOY_TRANSITION_DIR='/stage'),
                    dict(DEPLOY_MIGRATE_ROOT_OWNER='true'), dict(DEPLOY_DATA_DIR='../data'),
                    dict(DEPLOY_DATA_DIR='/opt/botagent'), dict(DEPLOY_DATA_DIR='/var/www')):
            with self.assertRaises(ValueError):
                policy.check_config(env)


class ReleaseTests(unittest.TestCase):
    identity = dict(version='1.5.0', sha='a' * 40, tree='b' * 40, repo='example/project', ref='refs/tags/v1.5.0')

    def test_approval_binds_checkout_even_across_identical_trees(self):
        with tempfile.TemporaryDirectory() as tmp:
            source = Path(tmp).resolve()
            for path in ['Directory.Build.props', 'build/release_evidence.py', *['tools/' + n for n in evidence.TOOLS]]:
                (source / path).parent.mkdir(exist_ok=True)
                shutil.copyfile(ROOT / path, source / path)

            def git(*args):
                subprocess.run(['git', '-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.com',
                                '-c', 'core.autocrlf=false', *args], cwd=source, check=True, capture_output=True)

            git('init', '-q')
            git('add', '.')
            git('commit', '-qm', 'fixture')
            original = evidence.checkout(source)
            approved = evidence.approval(source)

            def verify(sha, value):
                env = dict(os.environ, GITHUB_SHA=sha, APPROVED_DEPLOYMENT_SHA256=value)
                return subprocess.run([sys.executable, 'build/release_evidence.py', '--approved-tools'],
                                      cwd=source, env=env, capture_output=True).returncode

            self.assertEqual(verify(original['sha'], approved), 0)
            for value in ('', evidence.fingerprint(evidence.helpers(source)),
                          evidence.approval_for(dict(original, version='9.9.9'), source)):
                self.assertNotEqual(verify(original['sha'], value), 0)
            git('commit', '--allow-empty', '-qm', 'same tree')
            updated = evidence.checkout(source)
            self.assertEqual(original['tree'], updated['tree'])
            self.assertNotEqual(original['sha'], updated['sha'])
            self.assertNotEqual(verify(updated['sha'], approved), 0)
            self.assertNotEqual(verify(original['sha'], approved), 0)
            fresh = evidence.approval(source)
            self.assertEqual(verify(updated['sha'], fresh), 0)
            (source / 'tools' / evidence.TOOLS[0]).write_bytes(b'changed')
            self.assertNotEqual(verify(updated['sha'], fresh), 0)

    @staticmethod
    def check_rebuilt(case, first, second):
        trusted = evidence.seal(first)
        info = json.loads((first / 'assets/BUILD-INFO.json').read_text(encoding='utf-8'))
        identity = dict(ReleaseTests.identity, repo=info['sourceRepository'].removeprefix('https://github.com/'))
        case.assertEqual(evidence.verify(first, trusted, identity, second / 'assets'),
                         evidence.fingerprint(json.loads((first / 'receipt.json').read_text(encoding='utf-8'))['assets']))
        for field, value in [('version', '1.5.1'), ('sha', 'c' * 40), ('tree', 'd' * 40), ('repo', 'other/project')]:
            with case.assertRaises(ValueError):
                evidence.verify(first, trusted, dict(identity, **{field: value}))
        for path in (second / 'assets').iterdir():
            content = path.read_bytes()
            path.unlink()
            with case.assertRaises(ValueError):
                evidence.verify(first, trusted, identity, second / 'assets')
            path.write_bytes(content)
        extra = second / 'assets/extra'
        extra.touch()
        with case.assertRaises(ValueError):
            evidence.verify(first, trusted, identity, second / 'assets')
        extra.unlink()
        (second / 'assets/INSTALL.md').write_text('other', encoding='utf-8')
        sums = second / 'assets/SHA256SUMS.txt'
        sums.write_bytes(''.join(f'{evidence.digest(p)}  {p.name}\n' for p in sorted(sums.parent.iterdir(), key=lambda p: p.name)
                                 if p != sums).encode('utf-8'))
        with case.assertRaisesRegex(ValueError, 'trusted build'):
            evidence.verify(first, trusted, identity, second / 'assets')
        for name in evidence.TOOLS:
            path = first / 'tools' / name
            content = path.read_bytes()
            path.write_bytes(b'old')
            with case.assertRaisesRegex(ValueError, 'helper'):
                evidence.verify(first, trusted, identity)
            path.unlink()
            with case.assertRaises(ValueError):
                evidence.verify(first, trusted, identity)
            path.write_bytes(content)
        with case.assertRaisesRegex(ValueError, 'receipt'):
            evidence.verify(first, '0' * 64, identity)

    def test_remote_metadata(self):
        data = dict(tagName='v1.5.0', isDraft=False, isPrerelease=False, assets=[dict(name='file')])
        def verify(sha='a' * 40, **changes):
            def run(command, **kwargs):
                return sha if command[1] == 'api' else json.dumps(dict(data, **changes))
            evidence.release_metadata(self.identity, ['file'], run)
        verify()
        for change in (dict(sha='c' * 40), dict(tagName='other'), dict(isDraft=True), dict(isPrerelease=True),
                       dict(assets=[]), dict(assets=data['assets'] * 2)):
            with self.assertRaises(ValueError):
                verify(**change)
