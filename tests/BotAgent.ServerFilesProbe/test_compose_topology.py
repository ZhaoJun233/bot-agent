"""Render the actual template with synthetic inputs; no daemon, .env, or deployment directory."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]


class ComposeTopologyTests(unittest.TestCase):
    def test_default_and_existing_project(self):
        with tempfile.TemporaryDirectory(prefix='compose-topology-') as tmp:
            root = Path(tmp)
            config = root / 'docker-compose.yml'
            shutil.copyfile(ROOT / config.name, config)
            envfile = root / 'synthetic.env'
            envfile.write_text('BOTAGENT_API_KEY=synthetic\nBOTAGENT_WHITELIST=10001\n', encoding='utf-8')
            empty = {k: v for k, v in os.environ.items() if k.upper() in {
                'PATH', 'PATHEXT', 'SYSTEMROOT', 'COMSPEC', 'HOME', 'USERPROFILE', 'PROGRAMFILES', 'TEMP', 'TMP', 'TMPDIR'}}
            for custom in (False, True):
                project, app, protected, repository, mount = (('fixture', 'fixture-app', 'fixture-protected', 'fixture/app', '/mounted/fixture')
                    if custom else ('botagent', 'botagent-bot', 'botagent-napcat', 'botagent-agent', '/host/botagent'))
                env = empty.copy()
                if custom:
                    env.update(BOTAGENT_DEPLOY_COMPOSE_PROJECT=project, BOTAGENT_DEPLOY_APP_CONTAINER=app,
                               BOTAGENT_DEPLOY_NAPCAT_CONTAINER=protected, BOTAGENT_DEPLOY_IMAGE_REPOSITORY=repository,
                               BOTAGENT_DEPLOY_APP_DIR='/srv/fixture', BOTAGENT_DEPLOY_MOUNT_DIR=mount)
                run = subprocess.run(['docker', 'compose', '--env-file', str(envfile), '-f', str(config), 'config', '--format', 'json'],
                                     cwd=root, env=env, capture_output=True, text=True, encoding='utf-8', timeout=30, check=True)
                model = json.loads(run.stdout)
                self.assertEqual(model['name'], project)
                service = model['services']['botagent']
                self.assertEqual((service['container_name'], service['image']), (app, repository + ':latest'))
                self.assertEqual(model['services']['napcat']['container_name'], protected)
                self.assertEqual(service['environment']['BOTAGENT_DEPLOY_MOUNT_DIR'], mount)
                self.assertEqual(service['environment']['BOTAGENT_DEPLOY_APP_DIR'], '/srv/fixture' if custom else '/opt/botagent')
                self.assertEqual(service['environment']['BOTAGENT_DEPLOY_COMPOSE_SERVICE'], 'botagent')
                self.assertFalse(any(v.get('target') in (mount, '/var/run/docker.sock') for v in service['volumes']))


if __name__ == '__main__':
    unittest.main(verbosity=2)
