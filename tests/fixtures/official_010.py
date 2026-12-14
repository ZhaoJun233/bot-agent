"""Materialize unchanged official archives from a pinned catalog, separate from synthetic fixtures."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import tempfile
import urllib.request


def prepare(catalog, output, source=None):
    catalog = catalog.resolve(strict=True)
    output = output.resolve()
    if output.exists() or output.is_relative_to(catalog) or (source and output.is_relative_to(source.resolve())):
        raise ValueError('Expected a fresh fixture root')
    manifests = sorted(catalog.glob('preset.feature.*/0.1.0/manifest.json'))
    if len(manifests) != 13:
        raise ValueError('Expected thirteen official manifests')
    with tempfile.TemporaryDirectory(dir=output.parent) as tmp:
        result = Path(tmp) / 'official'
        for path in manifests:
            plugin = path.parents[1].name
            manifest = json.loads(path.read_text(encoding='utf-8'))
            tag = plugin + '-0.1.0'
            name = tag + '.zip'
            url = f'https://github.com/ZhaoJun233/bot-agent-plugins/releases/download/{tag}/{name}'
            if (manifest['Id'] != plugin or manifest['Version'] != '0.1.0' or manifest['MinimumHostVersion'] != '0.1.0'
                    or manifest['DownloadUrl'] != url or path.is_symlink() or path.resolve() != path):
                raise ValueError('Unexpected official release identity')
            dest = result / plugin
            dest.mkdir(parents=True)
            archive = dest / name
            if source is None:
                with urllib.request.urlopen(url, timeout=45) as response, archive.open('xb') as stream:
                    stream.write(response.read(32 * 1024 * 1024 + 1))
            else:
                original = source / plugin / name
                if original.is_symlink() or original.resolve() != source.resolve() / plugin / name:
                    raise ValueError('Linked official package')
                shutil.copyfile(original, archive)
            with archive.open('rb') as stream:
                if archive.stat().st_size > 32 * 1024 * 1024 or hashlib.file_digest(stream, 'sha256').hexdigest() != manifest['Sha256']:
                    raise ValueError('Unverified official archive')
            shutil.copyfile(path, dest / 'manifest.json')
        # Windows can deny directory renames while the new ZIPs are being scanned.
        output.mkdir()
        try:
            shutil.copytree(result, output, dirs_exist_ok=True)
        except Exception:
            shutil.rmtree(output)
            raise
    return len(manifests)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('catalog', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--source', type=Path)
    args = parser.parse_args()
    print(f'Prepared {prepare(args.catalog, args.output, args.source)} unmodified 0.1.0 archives')
