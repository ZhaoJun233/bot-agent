"""Verify public release assets against the independent build job receipt and checked-out helpers."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
ENGINE = ('deploy-remote.py', 'deployment_point.py', 'deployment_volume.py')
TOOLS = (*ENGINE, 'verify-web-deploy.sh')


def digest(path):
    if path.is_symlink() or not path.is_file():
        raise ValueError('Expected a regular file')
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def inventory(folder, names):
    if folder.is_symlink() or set(p.name for p in folder.iterdir()) != set(names):
        raise ValueError('Unexpected file set')
    return {name: digest(folder / name) for name in sorted(names)}


def helpers(root=ROOT):
    return {name: digest(root / 'tools' / name) for name in TOOLS}


def fingerprint(mapping):
    return hashlib.sha256(json.dumps(mapping, sort_keys=True, separators=(',', ':')).encode('utf-8')).hexdigest()


def checkout(root):
    def git(*args):
        return subprocess.check_output(['git', *args], cwd=root, encoding='utf-8', timeout=30).strip()

    if Path(git('rev-parse', '--show-toplevel')).resolve() != root.resolve() or git('status', '--porcelain'):
        raise ValueError('Approval requires a clean source checkout')
    version, = [v.text.strip() for v in ET.parse(root / 'Directory.Build.props').iter('Version')]
    return dict(sha=git('rev-parse', 'HEAD'), tree=git('rev-parse', 'HEAD^{tree}'), version=version)


def approval_for(identity, root):
    return fingerprint(dict(**identity, helpers=fingerprint(helpers(root))))


def approval(root=ROOT):
    return approval_for(checkout(root), root)


def approved_checkout(root, expected):
    if not expected:
        raise ValueError('Missing deployment approval')
    identity = checkout(root)
    if approval_for(identity, root) != expected:
        raise ValueError('Deployment approval does not match the checkout and tools')
    return identity


def verify_assets(folder, receipt, version, sha, tree, repo, ref):
    tagged = ref.startswith('refs/tags/')
    label = 'v' + version if tagged else f'v{version}-g{sha[:8]}'
    if (not re.fullmatch('[0-9a-f]{40}', sha) or not re.fullmatch('[0-9a-f]{40}', tree)
            or (tagged and ref != 'refs/tags/' + label) or receipt['isTag'] is not tagged):
        raise ValueError('Wrong build identity')
    archives = {f'botagent-{label}-{kind}.tar.gz' for kind in ('linux-x64', 'web', 'plugin-sdk')}
    files = inventory(folder, archives | {'Dockerfile.app.txt', 'INSTALL.md', 'BUILD-INFO.json', 'SHA256SUMS.txt'})
    if files != receipt['assets']:
        raise ValueError('Release differs from the trusted build receipt')
    checksums = ''.join(f'{value}  {name}\n' for name, value in files.items() if name != 'SHA256SUMS.txt')
    if (folder / 'SHA256SUMS.txt').read_bytes() != checksums.encode('utf-8'):
        raise ValueError('Noncanonical release checksums')
    info = json.loads((folder / 'BUILD-INFO.json').read_text(encoding='utf-8'))
    expected = dict(version=version, sourceCommit=sha, sourceTree=tree)
    if (any(info[k] != v or receipt[k] != v for k, v in expected.items()) or info['tag'] != label
            or receipt['label'] != label or info['sourceRepository'] != 'https://github.com/' + repo
            or info['sourceBranch'] != ('main' if tagged else ref.removeprefix('refs/heads/'))):
        raise ValueError('Release source mismatch')
    if (len(info['packages']) != len(archives) or {row['name'] for row in info['packages']} != archives
            or any(row['sha256'] != files[row['name']] or row['bytes'] != (folder / row['name']).stat().st_size
                   for row in info['packages'])):
        raise ValueError('Release package mismatch')
    return files


def seal(bundle, root=ROOT):
    tools = bundle / 'tools'
    tools.mkdir()
    for name in TOOLS:
        shutil.copyfile(root / 'tools' / name, tools / name)
    receipt = bundle / 'receipt.json'
    data = json.loads(receipt.read_text(encoding='utf-8'))
    data.update(helpers=helpers(root), notes=digest(bundle / 'RELEASE-NOTES.md'))
    receipt.write_text(json.dumps(data, sort_keys=True) + '\n', encoding='utf-8')
    return digest(receipt)


def verify(bundle, trusted, identity, readback=None, root=ROOT):
    path = bundle / 'receipt.json'
    if digest(path) != trusted:
        raise ValueError('Untrusted bundle receipt')
    receipt = json.loads(path.read_text(encoding='utf-8'))
    if (inventory(bundle / 'tools', TOOLS) != receipt['helpers'] or receipt['helpers'] != helpers(root)
            or digest(bundle / 'RELEASE-NOTES.md') != receipt['notes']):
        raise ValueError('Untrusted deployment helper or notes')
    files = verify_assets(bundle / 'assets', receipt, **identity)
    if readback is not None:
        verify_assets(readback, receipt, **identity)
    return fingerprint(files)


def release_metadata(identity, expected, run=subprocess.check_output):
    tag = 'v' + identity['version']
    repo = identity['repo']
    data = json.loads(run(['gh', 'release', 'view', tag, '--repo', repo, '--json', 'tagName,isDraft,isPrerelease,assets'],
                          encoding='utf-8', timeout=60))
    names = [a['name'] for a in data['assets']]
    commit = run(['gh', 'api', f'repos/{repo}/commits/{tag}', '--jq', '.sha'], encoding='utf-8', timeout=60).strip()
    if (commit != identity['sha'] or data['tagName'] != tag or data['isDraft'] is not False
            or data['isPrerelease'] is not ('-' in tag) or sorted(names) != sorted(expected)):
        raise ValueError('Wrong release metadata')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('bundle', type=Path, nargs='?')
    parser.add_argument('--seal', action='store_true')
    parser.add_argument('--readback', type=Path)
    parser.add_argument('--approved-tools', action='store_true')
    args = parser.parse_args()
    env = os.environ
    def git(rev):
        return subprocess.check_output(['git', 'rev-parse', rev], encoding='utf-8', timeout=15).strip()
    if git('HEAD') != env['GITHUB_SHA']:
        raise ValueError('Checkout mismatch')
    tool_hash = fingerprint(helpers())
    if args.approved_tools:
        approved = approved_checkout(ROOT, env.get('APPROVED_DEPLOYMENT_SHA256'))
        if approved['sha'] != env['GITHUB_SHA']:
            raise ValueError('Approval source mismatch')
    if not args.bundle:
        if not args.approved_tools:
            parser.error('Expected bundle or approved tools')
        return
    version, = [v.text.strip() for v in ET.parse(ROOT / 'Directory.Build.props').iter('Version')]
    identity = dict(version=version, sha=env['GITHUB_SHA'], tree=git('HEAD^{tree}'),
                    repo=env['GITHUB_REPOSITORY'], ref=env['GITHUB_REF'])
    trusted = seal(args.bundle) if args.seal else env['RECEIPT_SHA256']
    assets = verify(args.bundle, trusted, identity, args.readback)
    if args.readback:
        release_metadata(identity, [p.name for p in args.readback.iterdir()])
    if args.seal:
        print('receipt=' + trusted)
        print('assets=' + assets)
        print('version=' + version)
        print('helpers=' + tool_hash)
    else:
        print('Verified seven assets and deployment helpers')


if __name__ == '__main__':
    main()
