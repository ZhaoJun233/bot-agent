"""Validate CD inputs before CI polling, publication or production approval."""
import datetime
import os
from pathlib import PurePosixPath
import re


TAG = re.compile(r'refs/tags/v(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[A-Za-z0-9]+(?:[.-][A-Za-z0-9]+)*)?')


def route(event, ref, action, scope, stamp, publish, protected):
    tag = TAG.fullmatch(ref)
    if publish not in ('false', '') or scope not in ('all', 'backend', 'web'):
        raise ValueError('Unsupported image request or scope')
    if event == 'push' and tag and not action and scope == 'all' and not stamp:
        return 'preview' if '-' in ref else 'release'
    if event == 'workflow_dispatch':
        if action == 'rollback' and ref == 'refs/heads/main' and protected == 'true':
            if re.fullmatch('[0-9]{8}T[0-9]{6}Z', stamp):
                datetime.datetime.strptime(stamp, '%Y%m%dT%H%M%SZ')
                return action
        if not stamp:
            if action == 'deploy' and tag and '-' not in ref:
                return action
            if action == 'build-only' and scope == 'all' and (tag or ref in ('refs/heads/main', 'refs/heads/dev', 'refs/heads/Zhaodev')):
                return action
    raise ValueError('Unsupported CD event, ref or action')


def check_config(env):
    if env.get('DEPLOY_TRANSITION_DIR') or env.get('DEPLOY_MIGRATE_ROOT_OWNER'):
        raise ValueError('Migration requires independent approval outside CD')
    fields = ('APP_DIR', 'APP_CONTAINER', 'NAPCAT_CONTAINER', 'COMPOSE_PROJECT', 'COMPOSE_SERVICE', 'IMAGE_REPOSITORY')
    supplied = [bool(env.get('DEPLOY_' + k)) for k in fields]
    if any(supplied) and not all(supplied):
        raise ValueError('Partial deployment topology')
    app = env.get('DEPLOY_APP_DIR') or '/opt/botagent'
    web = env.get('DEPLOY_WEB_DIR') or '/var/www/botagent-web'
    data = env.get('DEPLOY_DATA_DIR') or app + '/data'
    for value in (app, web, data):
        path = PurePosixPath(value)
        if not path.is_absolute() or path.anchor != '/' or path == path.parent or '..' in path.parts or str(path) != value:
            raise ValueError('Unsupported deployment root')
    if app == data or any(PurePosixPath(web).is_relative_to(root) or PurePosixPath(root).is_relative_to(web) for root in (app, data)):
        raise ValueError('Overlapping deployment roots')


if __name__ == '__main__':
    env = os.environ
    if env.get('CD_CONFIG') == 'true':
        check_config(env)
    else:
        mode = route(env['GITHUB_EVENT_NAME'], env['GITHUB_REF'], env['CD_ACTION'], env['CD_SCOPE'],
                     env['CD_STAMP'], env['CD_PUBLISH'], env['GITHUB_REF_PROTECTED'])
        print('mode=' + mode)
