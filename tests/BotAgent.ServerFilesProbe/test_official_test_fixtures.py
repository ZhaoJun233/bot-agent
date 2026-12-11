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
