"""Build synthetic v0.1 host test manifests, never alter or publish marketplace artifacts."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import tempfile


def prepare(source: Path, output: Path) -> int:
    source, output = source.resolve(strict=True), output.resolve()
    if output.exists() or output.is_relative_to(source) or source.is_relative_to(output):
        raise ValueError('A new output directory separate from the input is required')
    inputs = []
    for path in sorted(source.glob('*/manifest.json')):
        manifest = json.loads(path.read_text(encoding='utf-8'))
        plugin, version = manifest['Id'], manifest['Version']
        if not re.fullmatch(r'preset\.feature\.[a-z0-9-]+', plugin) or version != '2.0.0':
            raise ValueError('Expected a pinned official 2.0.0 test input')
        archive = path.parent / f'{plugin}-{version}.zip'
        with archive.open('rb') as stream:
            if hashlib.file_digest(stream, 'sha256').hexdigest() != manifest['Sha256'].lower():
                raise ValueError(f'Archive digest mismatch: {plugin}')
        inputs.append((plugin, archive, manifest))
    if len(inputs) != 13 or len({plugin for plugin, _, _ in inputs}) != 13:
        raise ValueError('Expected the 13 distinct official test inputs')
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as temp:
        result = Path(temp) / 'synthetic'
        for plugin, archive, manifest in inputs:
            dest = result / plugin
            dest.mkdir(parents=True)
            shutil.copyfile(archive, dest / archive.name)
            manifest['MinimumHostVersion'] = '0.1.0'
            (dest / 'manifest.json').write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
        result.rename(output)
    return len(inputs)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    print(f'Prepared {prepare(args.source, args.output)} synthetic manifests; input archives unchanged.')
