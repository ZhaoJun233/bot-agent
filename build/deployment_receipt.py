"""Accept only the public projection emitted by the checked-out deployment engine."""
import datetime as dt
import importlib
import json
import os
from pathlib import Path
import re
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
receipt_json = importlib.import_module('deploy-remote').receipt_json


def read_receipt(path: Path, action: str, scope: str, stamp: str) -> dict:
    if path.is_symlink() or not path.is_file():
        raise ValueError('Expected a regular receipt')
    raw = path.read_bytes()
    data = json.loads(raw)
    if (not isinstance(data, dict) or raw != (receipt_json(data, True) + '\n').encode('utf-8')
            or action not in ('deploy', 'rollback') or scope not in ('all', 'web', 'backend')
            or data.get('action') != action or data.get('scope') != scope or data.get('napcatUntouched') is not True
            or (action == 'rollback' and 'verifiedAssets' in data)
            or not re.fullmatch('[0-9]{8}T[0-9]{6}Z', data.get('stamp', ''))
            or (action == 'rollback' and data['stamp'] != stamp)):
        raise ValueError('Unexpected deployment receipt')
    dt.datetime.strptime(data['stamp'], '%Y%m%dT%H%M%SZ')
    if action == 'deploy' and (type(data.get('verifiedAssets')) is not int or data['verifiedAssets'] <= 0):
        raise ValueError('Missing deployment evidence')
    for section in ('web', 'backend'):
        if (section in data) != (scope in ('all', section)):
            raise ValueError('Receipt scope mismatch')
        if section not in data:
            continue
        result = data[section]
        if action == 'rollback' and section == 'backend':
            if result.get('healthz') != 200 or result.get('readyz') != 200:
                raise ValueError('Missing rollback readiness')
        elif result.get('status') != ('ok' if action == 'deploy' else 'rolled_back'):
            raise ValueError('Missing verified result')
        if any(value is not None and type(value) is not int and
               (not isinstance(value, str) or not re.fullmatch(r'[a-zA-Z0-9_./:+-]*', value)) for value in result.values()):
            raise ValueError('Unsafe summary value')
    return data


if __name__ == '__main__':
    try:
        env = os.environ
        data = read_receipt(Path(sys.argv[1]), env['CD_ACTION'], env['CD_SCOPE'], env.get('CD_ROLLBACK_STAMP', ''))
    except (OSError, ValueError, TypeError, RecursionError):
        raise SystemExit('Missing or invalid public deployment receipt') from None
    print('### Production Deployment Receipt (Public-Safe)\n\n| Field | Value |\n| :--- | :--- |')
    for name, value in data.items():
        if isinstance(value, dict):
            for key, item in value.items():
                print(f'| `{name}.{key}` | `{item}` |')
        else:
            print(f'| `{name}` | `{value}` |')
