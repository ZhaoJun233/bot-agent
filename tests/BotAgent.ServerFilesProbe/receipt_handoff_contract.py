"""Exercise receipt ownership and the actual CD shell with synthetic transports."""
import hashlib
import importlib
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from ci_gate_contract import ROOT, workflow

sys.path.insert(0, str(ROOT / 'tools'))
engine = importlib.import_module('deploy-remote')


TRANSPORT = r'''
function python3() { "$PYTHON_EXE" "$@"; }
function ssh() {
    case "${!#}" in
      mkdir*) echo mkdir >> "$EVENTS" ;;
      sudo*) echo launch >> "$EVENTS"; return "$RESULT" ;;
      "rm -rf '/tmp/botagent-cd-10001-1'") echo cleanup >> "$EVENTS" ;;
      *) exit 99 ;;
    esac
}
function scp() {
    if [[ "${!#}" == */receipt.json ]]; then
        echo download >> "$EVENTS"
        if [[ $TRANSFER == missing ]]; then return 4; fi
        cp "$FIXTURE" "${!#}"
    else
        echo stage >> "$EVENTS"
    fi
}
'''


class ReceiptHandoffTests(unittest.TestCase):
    def test_private_receipt_handoff(self):
        posix = os.name == 'posix'
        root = posix and os.geteuid() == 0
        with tempfile.TemporaryDirectory(dir='/tmp' if root else None) as tmp, patch.dict(os.environ):
            os.environ.pop('SUDO_UID', None)
            folder = Path(tmp)
            file = folder / 'receipt.json'
            if root:
                os.chown(folder, 10001, 10001)
                os.environ['SUDO_UID'] = '10001'
            for scope in ('all', 'web'):
                for status in ('pending', 'ok'):
                    data = dict(scope=scope, web=dict(status='ok', rollbackCleanup=status, rollbackDir='private'))
                    engine.save_receipt(str(file), data, True)
                    text = file.read_bytes()
                    self.assertNotIn(b'private', text)
                    self.assertEqual(json.loads(text)['web']['rollbackCleanup'], status)
                    if posix:
                        self.assertEqual(stat.S_IMODE(file.stat().st_mode), 0o600)
                    if root:
                        self.assertEqual(file.stat().st_uid, 10001)
                        for uid in (10001, 10002):
                            proc = subprocess.run(['cat', str(file)], user=uid, group=uid, extra_groups=[], capture_output=True)
                            self.assertEqual(proc.returncode, 0 if uid == 10001 else 1)
                            self.assertEqual(proc.stdout, text if uid == 10001 else b'')
            if not posix:
                return
            if root:
                with patch.dict(os.environ, SUDO_UID='10002'), self.assertRaises(PermissionError):
                    engine.save_receipt(str(file), data, True)
                with self.assertRaises(PermissionError):
                    engine.save_receipt(str(file), data, False)
                with self.assertRaises(PermissionError):
                    engine.save_receipt(str(folder / 'other'), data, True)
            folder.chmod(0o755)
            with self.assertRaises(PermissionError):
                engine.save_receipt(str(file), data, True)
            folder.chmod(0o700)
            self.assertEqual(file.read_bytes(), text)
            file.unlink()
            original = folder / 'original'
            original.write_bytes(b'untouched')
            before = original.stat()
            alias = folder / 'alias'
            alias.symlink_to(folder, target_is_directory=True)
            with self.assertRaises(OSError):
                engine.save_receipt(str(alias / file.name), data, True)
            for link in (file.symlink_to, file.hardlink_to):
                link(original)
                with self.assertRaises(PermissionError):
                    engine.save_receipt(str(file), data, True)
                file.unlink()
            self.assertEqual(original.read_bytes(), b'untouched')
            self.assertEqual((original.stat().st_uid, original.stat().st_mode), (before.st_uid, before.st_mode))

    def test_workflow_handoff(self):
        remote, upload, cleanup = workflow('cd.yml')['jobs']['deploy-production']['steps'][-3:]
        self.assertEqual(upload['if'], "${{ always() && steps.ssh_deploy.outputs.has_receipt == 'true' }}")
        self.assertEqual(upload['with']['if-no-files-found'], 'error')
        self.assertEqual(upload['with']['path'], '${{ runner.temp }}/deploy-receipt.json')
        self.assertEqual(cleanup['env']['RECEIPT_UPLOAD'], "${{ steps.receipt_upload.outcome }}")
        self.assertEqual(cleanup['env']['REMOTE_STATUS'], "${{ steps.ssh_deploy.outputs.remote_status }}")
        for code, transfer in [(0, 'ok'), (87, 'ok'), (1, 'ok'), (255, 'ok'), (0, 'missing'), (87, 'missing'),
                               (1, 'invalid'), (0, 'invalid'), (87, 'upload_error')]:
            with self.subTest(code=code, transfer=transfer), tempfile.TemporaryDirectory() as tmp:
                base = Path(tmp).resolve()
                assets = base / 'bundle/assets'
                assets.mkdir(parents=True)
                (assets / 'sample').write_bytes(b'fixture')
                (assets / 'SHA256SUMS.txt').write_bytes((hashlib.sha256(b'fixture').hexdigest() + '  sample\n').encode('utf-8'))
                fixture = base / 'remote.json'
                data = dict(action='deploy', stamp='20261214T010203Z', scope='web', verifiedAssets=1,
                            napcatUntouched=True, web=dict(status='ok', rollbackCleanup='pending' if code else 'ok'))
                fixture.write_bytes(b'{"private":true}' if transfer == 'invalid' else (engine.receipt_json(data, True) + '\n').encode())
                events = base / 'events'
                output = base / 'output'
                env = {k: v for k, v in os.environ.items() if not k.startswith('DEPLOY_')}
                env.update(PYTHON_EXE=Path(sys.executable).as_posix(), EVENTS=events.as_posix(), RESULT=str(code),
                           TRANSFER=transfer, FIXTURE=fixture.as_posix(), RUNNER_TEMP=base.as_posix(),
                           GITHUB_STEP_SUMMARY=(base / 'summary').as_posix(), GITHUB_OUTPUT=output.as_posix(),
                           GITHUB_RUN_ID='10001', GITHUB_RUN_ATTEMPT='1', DEPLOY_SSH_USER='fixture', DEPLOY_SSH_HOST='example.com',
                           DEPLOY_SITE_HOST='example.com', DEPLOY_SSH_KEY='synthetic', EXPECTED_VERSION='1.5.0',
                           CD_ACTION='deploy', CD_SCOPE='web', CD_ROLLBACK_STAMP='')
                bash = Path(shutil.which('git')).resolve().parents[1] / 'bin/bash.exe' if os.name == 'nt' else 'bash'
                def execute(step):
                    return subprocess.run([bash, '--noprofile', '--norc', '-c', TRANSPORT + step['run']], cwd=ROOT,
                                          env=env, capture_output=True, encoding='utf-8', timeout=30)
                result = execute(remote)
                valid = transfer in ('ok', 'upload_error')
                self.assertEqual(result.returncode, code or int(not valid), result.stderr)
                self.assertEqual(events.read_text(encoding='utf-8').splitlines(), ['mkdir', 'stage', 'launch', 'download'])
                self.assertEqual(output.exists(), valid)
                if valid:
                    self.assertEqual(output.read_text(encoding='utf-8').splitlines(), [f'remote_status={code}', 'has_receipt=true'])
                    self.assertEqual((base / 'deploy-receipt.json').read_bytes(), fixture.read_bytes())
                env.update(RECEIPT_UPLOAD='success' if transfer == 'ok' else 'failure', REMOTE_STATUS=str(code) if valid else '')
                final = execute(cleanup)
                self.assertEqual(final.returncode, 0, final.stderr)
                self.assertEqual(events.read_text(encoding='utf-8').splitlines().count('cleanup'), int(transfer == 'ok' and code != 255))
                self.assertFalse((base / '.ssh-cd').exists())
