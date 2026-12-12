"""Prepare an offline application-only Compose migration in a new private directory (requires PyYAML)."""
import argparse
import importlib
import json
import os
from pathlib import Path
import re
import sys

import yaml

migration = importlib.import_module('migrate-env-to-botagent')


def field(mapping, name):
    if not isinstance(mapping, yaml.MappingNode):
        raise ValueError('Expected an explicit Compose mapping')
    values = [v for k, v in mapping.value if k.value == name]
    if len(values) != 1:
        raise ValueError('Missing or ambiguous Compose field')
    return values[0]


def prepare(source, dest, service):
    if dest.exists() or dest.resolve().is_relative_to(source.resolve()):
        raise ValueError('Stage must be new and outside the deployment')
    env = migration._plan_env_transform((source / '.env').read_text(encoding='utf-8-sig'))
    if not env['ok']:
        raise ValueError('Unknown or conflicting environment keys')
    text = (source / 'docker-compose.yml').read_text(encoding='utf-8')
    node = field(field(field(yaml.compose(text, Loader=yaml.SafeLoader), 'services'), service), 'environment')
    if not isinstance(node, yaml.MappingNode) or node.flow_style:
        raise ValueError('Prepare an explicit application environment mapping')
    edits, seen = [], set()
    for key, value in node.value:
        if not isinstance(key, yaml.ScalarNode) or not isinstance(value, yaml.ScalarNode) or key.value == '<<':
            raise ValueError('Manually stage and verify non-scalar/merged environment entries')
        name = key.value
        if name.upper() in migration.DEAD_ENV_VARS:
            first, last = text.rfind('\n', 0, key.start_mark.index) + 1, text.find('\n', value.end_mark.index)
            if (text[first:key.start_mark.index].strip() or value.start_mark.index < key.end_mark.index
                    or value.end_mark.line != key.start_mark.line):
                raise ValueError('Retired application key must occupy its own explicit line')
            edits.append((first, len(text) if last < 0 else last + 1, ''))
            continue
        target = migration.resolve_legacy_key(name)
        if name.upper().startswith('QQCHAT_') and not target:
            raise ValueError('Unknown retired application environment key')
        if (target or name) in seen:
            raise ValueError('Ambiguous application environment target')
        seen.add(target or name)
        if not target:
            continue
        original = value.value
        def replace_ref(match):
            old = match[1]
            mapped = migration.resolve_legacy_key(old)
            if old.upper().startswith('QQCHAT_') and not mapped:
                raise ValueError('Unknown interpolation input')
            return '${' + (mapped or old)
        fallback = re.sub(r'\$\{([A-Za-z_][A-Za-z0-9_]*)', replace_ref, original)
        if not fallback.startswith('${' + target + ':') and fallback != '${' + target + '}':
            fallback = '${' + target + ':-' + fallback + '}'
        if key.start_mark.index < node.start_mark.index or value.end_mark.index > node.end_mark.index:
            raise ValueError('Shared YAML anchors must be staged manually')
        edits.extend([(key.start_mark.index, key.end_mark.index, target),
                      (value.start_mark.index, value.end_mark.index, json.dumps(fallback, ensure_ascii=False))])
    for start, end, replacement in sorted(edits, reverse=True):
        text = text[:start] + replacement + text[end:]
    remaining = field(field(field(yaml.compose(text, Loader=yaml.SafeLoader), 'services'), service), 'environment')
    if any(re.search(r'\$\{?QQCHAT_', value.value, re.IGNORECASE) for _, value in remaining.value):
        raise ValueError('Staged application still references a retired environment input')
    dest.mkdir(mode=0o700)
    for name, content in (('.env', env['newText']), ('docker-compose.yml', text)):
        with os.fdopen(os.open(dest / name, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), 'w', encoding='utf-8', newline='') as stream:
            stream.write(content)


if __name__ == '__main__':
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument('source', type=Path); ap.add_argument('stage', type=Path); ap.add_argument('--service', required=True)
    args = ap.parse_args()
    try:
        prepare(args.source, args.stage, args.service)
    except Exception as exc:
        sys.exit('Configuration preparation failed: ' + type(exc).__name__)
