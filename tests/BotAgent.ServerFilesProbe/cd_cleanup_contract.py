"""Failure injection for the synthetic deployment process, including uncatchable exits."""
import json
import shutil


INJECT = r'''
import os, runpy, shutil, subprocess, sys
from pathlib import Path

operation, failure = sys.argv[1:3]
sys.argv = sys.argv[3:]
receipt = Path(sys.argv[sys.argv.index('--receipt-out') + 1])
run, remove, replace = subprocess.run, shutil.rmtree, os.replace
web_verified = False

def fault():
    if failure == 'exit':
        os._exit(87)
    if failure == 'timeout':
        raise subprocess.TimeoutExpired('synthetic-private-marker', 20)
    if failure == 'denied':
        raise PermissionError('synthetic-private-marker')
    return subprocess.CompletedProcess([], 1, '', 'synthetic-private-marker')

def command(args, **kwargs):
    global web_verified
    if args[0] == os.environ['BOTAGENT_VERIFY_WEB_BIN']:
        web_verified = True
    if operation == 'identity' and web_verified and args[1] == 'inspect' and args[-1] == 'botagent-napcat':
        return fault()
    if args[0] == os.environ['BOTAGENT_DOCKER_BIN'] and args[1] == operation:
        return fault()
    return run(args, **kwargs)

def directory(path, *args, **kwargs):
    if Path(path).name.startswith(operation):
        return fault()
    return remove(path, *args, **kwargs)

def publish(src, dst, **kwargs):
    def absolute(name, side):
        fd = kwargs.get(side + '_dir_fd')
        if fd is None:
            return Path(name)
        assert os.path.samestat(os.fstat(fd), receipt.parent.stat())
        return receipt.parent / name
    if absolute(dst, 'dst') == receipt and operation == ('refresh' if receipt.exists() else 'initial'):
        assert absolute(src, 'src').parent == receipt.parent
        return fault()
    return replace(src, dst, **kwargs)

subprocess.run, shutil.rmtree, os.replace = command, directory, publish
runpy.run_path(sys.argv[0], run_name='__main__')
'''


class CleanupContract:
    def _exercise_cleanup(self, operation, failure, scope='all', expected=0):
        images = {'botagent-agent:latest': 'sha256:' + 'a' * 64,
                  'botagent-agent:prev-release-20230101T000000Z': 'sha256:' + 'd' * 64}
        history = tuple(f'rollback-{kind}-2024010{day}T000000Z' for kind in ('release', 'web') for day in range(1, 7)
                        if scope == 'all' or kind == 'web')
        proc, tmp, app, web, state = self._run_deploy_scenario(
            regular_scope=scope, existing_rollbacks=history, state_overrides={'images': images},
            deploy_prefix=('-c', INJECT, operation, failure))
        self.addCleanup(shutil.rmtree, tmp)
        self.assertEqual(state['active_mode'], 'old' if scope == 'web' else 'candidate')
        self.assertIn('/web/assets/app-1234.js', (web / 'index.html').read_text(encoding='utf-8'))
        self.assertEqual(proc.returncode, expected, proc.stderr)
        output = tmp / 'receipt.json'
        text = output.read_text(encoding='utf-8') if output.exists() else ''
        for private in (str(tmp), 'rollbackDir', 'synthetic-private-marker', 'fake-container-1', 'prev-release-', 'Traceback'):
            self.assertNotIn(private, proc.stdout + proc.stderr + text)
        if operation in ('initial', 'identity'):
            self.assertIn('PermissionError' if operation == 'initial' else 'RuntimeError', proc.stderr)
            self.assertFalse(output.exists())
            self.assertTrue(all((app / name).is_dir() for name in history))
            return
        self.assertTrue(output.is_file())
        data = json.loads(text)
        self.assertTrue(data['napcatUntouched'])
        self.assertEqual(data['scope'], scope)
        self.assertEqual(data['web']['status'], 'ok')
        self.assertEqual(data['web']['unauthStatus'], 303)
        self.assertEqual(data['web']['missingStatus'], 404)
        self.assertTrue((app / f"rollback-web-{data['stamp']}" / 'web').is_dir())
        if scope == 'all':
            self.assertEqual(data['backend']['status'], 'ok')
            self.assertEqual(data['backend']['runningImage'], data['backend']['candidateImage'])
            self.assertEqual(data['backend']['version'], '1.5.0')
            self.assertTrue((app / f"rollback-release-{data['stamp']}" / 'deployment-target.json').is_file())
        if expected == 0:
            self.assertIn(text.strip(), proc.stdout)
            self.assertEqual(data['web']['rollbackCleanup'], 'ok')
            self.assertEqual(data['backend']['rollbackCleanup'], 'ok')
        return data

    def test_docker_cleanup_timeout_and_failure(self):
        for command, key in [('rm', 'containerCleanup'), ('images', 'imageCleanup'), ('rmi', 'imageCleanup')]:
            for failure in ('timeout', 'failed'):
                with self.subTest(command=command, failure=failure):
                    data = self._exercise_cleanup(command, failure)
                    self.assertEqual(data['backend'][key], f'{command}_{failure}')

    def test_cleanup_exit_preserves_initial_receipt(self):
        for scope, operation in [('web', 'rollback-web-'), ('web', '.botagent-web-stage-'),
                                 ('all', 'rm'), ('all', 'rollback-release-'), ('all', 'refresh')]:
            with self.subTest(scope=scope, operation=operation):
                data = self._exercise_cleanup(operation, 'exit', scope, expected=87)
                self.assertEqual(data['web']['rollbackCleanup'], 'pending')

    def test_temporary_directory_failure_is_reported(self):
        data = self._exercise_cleanup('.deploy-preflight-', 'denied')
        self.assertEqual(data['backend']['temporaryCleanup'], 'permission_denied')

    def test_initial_receipt_failure_is_fatal(self):
        self._exercise_cleanup('initial', 'denied', expected=1)

    def test_failed_final_identity_check_never_publishes_success(self):
        self._exercise_cleanup('identity', 'failed', expected=1)

    def test_refresh_failure_keeps_initial_receipt_and_fails_closed(self):
        data = self._exercise_cleanup('refresh', 'denied', expected=1)
        self.assertEqual(data['backend']['rollbackCleanup'], 'pending')
