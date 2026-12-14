import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import zipfile


SCRIPT = Path(__file__).resolve().parents[1] / 'fixtures' / 'prepare-official-test-releases.py'


class OfficialTestFixtureTests(unittest.TestCase):
    def test_real_channel_rejects_projection_corruption_and_crossed_paths(self):
        sys.path.insert(0, str(SCRIPT.parent))
        from official_010 import prepare
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            source, catalog = root / 'input', root / 'catalog'
            for index in range(13):
                plugin = f'preset.feature.synthetic-{index}'
                tag = plugin + '-0.1.0'
                path = catalog / plugin / '0.1.0/manifest.json'
                path.parent.mkdir(parents=True)
                archive = source / plugin / (tag + '.zip')
                archive.parent.mkdir(parents=True)
                with zipfile.ZipFile(archive, 'w') as package:
                    package.writestr('synthetic.txt', plugin)
                manifest = dict(Id=plugin, Version='0.1.0', MinimumHostVersion='0.1.0',
                                DownloadUrl=f'https://github.com/ZhaoJun233/bot-agent-plugins/releases/download/{tag}/{tag}.zip',
                                Sha256=hashlib.sha256(archive.read_bytes()).hexdigest())
                path.write_text(json.dumps(manifest), encoding='utf-8')
            output = root / 'verified'
            self.assertEqual(prepare(catalog, output, source), 13)
            self.assertEqual((output / plugin / 'manifest.json').read_bytes(), path.read_bytes())
            self.assertEqual((output / plugin / archive.name).read_bytes(), archive.read_bytes())
            for invalid in (output, source / 'nested', catalog / 'nested'):
                with self.assertRaises(ValueError):
                    prepare(catalog, invalid, source)
            bad = root / 'invalid'
            for change in (dict(Version='2.0.0'), dict(Id='other'), dict(MinimumHostVersion='2.0.0'), dict(DownloadUrl='other')):
                path.write_text(json.dumps(dict(manifest, **change)), encoding='utf-8')
                with self.assertRaises(ValueError):
                    prepare(catalog, bad, source)
                self.assertFalse(bad.exists())
            path.write_text(json.dumps(manifest), encoding='utf-8')
            archive.write_bytes(b'other')
            with self.assertRaises(ValueError):
                prepare(catalog, bad, source)
            path.unlink()
            with self.assertRaises(ValueError):
                prepare(catalog, bad, source)
            self.assertFalse(bad.exists())

    def test_only_minimum_changes_and_bad_inputs_never_publish_a_fixture(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            source = root / 'inputs'
            output = root / 'output'
            for i in range(13):
                plugin = f'preset.feature.synthetic-{i}'
                directory = source / plugin
                directory.mkdir(parents=True)
                archive = directory / f'{plugin}-2.0.0.zip'
                with zipfile.ZipFile(archive, 'w') as package:
                    package.writestr('synthetic.txt', plugin)
                manifest = {'Id': plugin, 'Version': '2.0.0', 'MinimumHostVersion': '1.4.0',
                            'Sha256': hashlib.sha256(archive.read_bytes()).hexdigest()}
                (directory / 'manifest.json').write_text(json.dumps(manifest), encoding='utf-8')

            def run(dest: Path) -> subprocess.CompletedProcess[str]:
                return subprocess.run([sys.executable, str(SCRIPT), str(source), str(dest)],
                                      capture_output=True, text=True, encoding='utf-8')

            self.assertEqual(run(output).returncode, 0)
            self.assertEqual(len(list(output.glob('*/manifest.json'))), 13)
            for original in source.glob('*/manifest.json'):
                manifest = json.loads(original.read_text(encoding='utf-8'))
                self.assertEqual(manifest['MinimumHostVersion'], '1.4.0')
                projected = json.loads((output / original.relative_to(source)).read_text(encoding='utf-8'))
                self.assertEqual(projected, {**manifest, 'MinimumHostVersion': '0.1.0'})
                archive = next(original.parent.glob('*.zip'))
                self.assertEqual(archive.read_bytes(), (output / archive.relative_to(source)).read_bytes())
            self.assertNotEqual(run(output).returncode, 0)
            self.assertNotEqual(run(source / 'inside').returncode, 0)
            archive.write_bytes(b'corrupted synthetic archive')
            rejected = root / 'rejected'
            self.assertNotEqual(run(rejected).returncode, 0)
            self.assertFalse(rejected.exists())


if __name__ == '__main__':
    unittest.main()
