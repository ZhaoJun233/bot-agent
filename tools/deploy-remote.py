#!/usr/bin/env python3
"""Remote atomic dual-rollback deployment and rollback engine for BotAgent."""
from __future__ import annotations

import argparse
import contextlib
import datetime as dt
import importlib
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import subprocess
import sys
import tempfile
import time
from typing import NamedTuple
import urllib.error
import urllib.request

sys.path.insert(0, str(Path(__file__).resolve().parent))
import deployment_point as point
from deployment_point import archive_plugins_dir, deployment_log_result, digest as sha256_file, log_offsets, vacuum_sqlite_snapshot


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


_NO_REDIRECT_OPENER = urllib.request.build_opener(_NoRedirect())


def docker_bin() -> str:
    return os.environ.get('BOTAGENT_DOCKER_BIN', 'docker')


def run_proc(cmd: list[str], *, cwd: Path | None = None, env: dict[str, str] | None = None, timeout: int = 300) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        cmd,
        cwd=str(cwd) if cwd else None,
        env=env,
        capture_output=True,
        text=True,
        encoding='utf-8',
        errors='replace',
        timeout=timeout,
    )


def docker(args: list[str], *, timeout: int = 300) -> subprocess.CompletedProcess[str]:
    return run_proc([docker_bin(), *args], timeout=timeout)


def log_step(msg: str, site_host: str = '', public_safe: bool = False) -> None:
    text = msg.replace(site_host, '<redacted-host>') if (public_safe and site_host) else msg
    print(text, flush=True)


def verify_sha256sums(bundle_dir: Path) -> dict[str, str]:
    sums_path = bundle_dir / 'SHA256SUMS.txt'
    if not sums_path.is_file():
        raise RuntimeError('Missing SHA256SUMS.txt in bundle directory')
    verified: dict[str, str] = {}
    for raw in sums_path.read_text(encoding='utf-8').splitlines():
        line = raw.strip()
        if not line:
            continue
        parts = line.split(None, 1)
        if len(parts) != 2:
            raise RuntimeError(f'Malformed SHA256SUMS.txt line: {line}')
        expected, name = parts[0].lower(), parts[1].strip().lstrip('*')
        target = bundle_dir / name
        if not target.is_file():
            raise RuntimeError(f'Missing bundle asset listed in SHA256SUMS.txt: {name}')
        actual = sha256_file(target)
        if actual != expected:
            raise RuntimeError(f'SHA256 mismatch for {name}: expected {expected}, got {actual}')
        verified[name] = actual
    if not verified:
        raise RuntimeError('SHA256SUMS.txt contains no entries')
    return verified


def resolve_bundle_assets(bundle_dir: Path) -> tuple[Path | None, Path | None, Path | None]:
    app_tar = next(iter(sorted(bundle_dir.glob('botagent-*-linux-x64.tar.gz'))), None)
    if app_tar is None and (bundle_dir / 'app.tar.gz').is_file():
        app_tar = bundle_dir / 'app.tar.gz'
    web_tar = next(iter(sorted(bundle_dir.glob('botagent-*-web.tar.gz'))), None)
    if web_tar is None and (bundle_dir / 'web.tar.gz').is_file():
        web_tar = bundle_dir / 'web.tar.gz'
    dockerfile = bundle_dir / 'Dockerfile.app.txt'
    if not dockerfile.is_file():
        alt = bundle_dir / 'Dockerfile.app'
        dockerfile = alt if alt.is_file() else None
    return app_tar, web_tar, dockerfile


class Topology(NamedTuple):
    app: str = 'botagent-bot'
    napcat: str = 'botagent-napcat'
    project: str = 'botagent'
    service: str = 'botagent'
    repository: str = 'botagent-agent'

    def validate(self) -> None:
        if (not all(re.fullmatch(r'[a-zA-Z0-9][a-zA-Z0-9_.-]*', name) for name in (self.app, self.napcat, self.service))
                or not re.fullmatch(r'[a-z0-9][a-z0-9_-]*', self.project)
                or not re.fullmatch(r'(?:[a-z0-9][a-z0-9.-]*:[0-9]+/)?[a-z0-9]+(?:[._/-][a-z0-9]+)*', self.repository)
                or self.app == self.napcat or self.service.lower() == 'napcat'):
            raise ValueError('Invalid or protected deployment target')

    def compose(self, app_dir: Path, *args: str, config_dir: Path | None = None) -> subprocess.CompletedProcess[str]:
        env = dict(os.environ, COMPOSE_REMOVE_ORPHANS='0', BOTAGENT_DEPLOY_APP_DIR=str(app_dir), BOTAGENT_DEPLOY_APP_CONTAINER=self.app,
                   BOTAGENT_DEPLOY_NAPCAT_CONTAINER=self.napcat, BOTAGENT_DEPLOY_COMPOSE_PROJECT=self.project,
                   BOTAGENT_DEPLOY_COMPOSE_SERVICE=self.service, BOTAGENT_DEPLOY_IMAGE_REPOSITORY=self.repository)
        directory = config_dir or app_dir
        envfile = ['--env-file', str(directory / '.env')] if (directory / '.env').is_file() else []
        return run_proc([docker_bin(), 'compose', '-p', self.project, '--project-directory', str(app_dir), *envfile,
                         '-f', str(directory / 'docker-compose.yml'), *args], cwd=app_dir, env=env, timeout=120)

    def model(self, app_dir: Path, config_dir=None, *, historical=False):
        self.validate()
        config = self.compose(app_dir, 'config', '--format', 'json', config_dir=config_dir)
        if config.returncode != 0:
            raise RuntimeError('Cannot resolve deployment Compose configuration')
        model = json.loads(config.stdout)
        service = model.get('services', {}).get(self.service, {})
        if (model.get('name') != self.project or service.get('container_name') != self.app
                or service.get('image') != self.repository + ':latest'):
            raise RuntimeError('Deployment Compose target mismatch')
        environment = service.get('environment', {})
        if not isinstance(environment, dict) or (not historical and any(k.upper().startswith('QQCHAT_') for k in environment)):
            raise RuntimeError('Retired or invalid rendered application environment; stage the application service migration')
        return model

    def check_target(self, app_dir: Path, *, historical=False):
        model = self.model(app_dir, historical=historical)
        self.check_owner()
        return model

    def check_owner(self):
        self.validate()
        fmt = '{{.Name}} {{index .Config.Labels "com.docker.compose.project"}} {{index .Config.Labels "com.docker.compose.service"}}'
        owner = docker(['inspect', '--format', fmt, self.app], timeout=20)
        if owner.returncode != 0 or owner.stdout.strip() != f'/{self.app} {self.project} {self.service}':
            raise RuntimeError('Container does not belong to the selected Compose service')

    def transition(self, app_dir, stage):
        migration = importlib.import_module('migrate-env-to-botagent')
        old = self.check_target(app_dir, historical=True)
        new = self.model(app_dir, stage)
        before = old['services'][self.service].pop('environment', {})
        after = new['services'][self.service].pop('environment', {})
        if old != new:
            raise ValueError('Transition changed fields outside the application environment')
        expected_keys = set()
        for key, value in before.items():
            if key.upper() in migration.DEAD_ENV_VARS:
                continue
            name = migration.resolve_legacy_key(key) or key
            expected_keys.add(name)
            if name not in after or (value not in ('', None) and after[name] != value):
                raise ValueError('Transition lost or changed an effective application setting')
        if set(after) != expected_keys:
            raise ValueError('Transition introduced an unexpected application setting')
        text = (stage / '.env').read_text(encoding='utf-8-sig')
        plan = migration._plan_env_transform(text)
        if not plan['ok'] or plan['changed']:
            raise ValueError('Staged env is not canonical')
        return after

    def check_running_environment(self, app_dir, runtime):
        expected = self.model(app_dir, historical=True)['services'][self.service].get('environment', {})
        if not any(key.upper().startswith('QQCHAT_') for key in expected):
            raise ValueError('Transition needs the untouched old application environment')
        result = docker(['inspect', '--format', '{{json .Config.Env}}', self.app], timeout=20)
        actual = dict(item.split('=', 1) for item in json.loads(result.stdout)) if result.returncode == 0 else {}
        if any(actual.get(key) != value for key, value in expected.items()):
            raise ValueError('Old Compose no longer describes the running application environment')
        root = actual.get('BOTAGENT_DATA_DIR') or actual.get('QQCHAT_DATA_DIR') or '/data'
        mounts = docker(['inspect', '--format', '{{json .Mounts}}', self.app], timeout=20)
        bindings = [m for m in json.loads(mounts.stdout) if m.get('Destination') == root] if not mounts.returncode else []
        if (root != '/data' or len(bindings) != 1 or bindings[0].get('Type') != 'bind' or bindings[0].get('RW') is not True
                or Path(bindings[0]['Source']).resolve() != runtime.resolve()):
            raise ValueError('Transition requires the running writable runtime bind mount')

    def recreate(self, app_dir: Path, networks: list[str]) -> list[str]:
        res = self.compose(app_dir, 'up', '-d', '--no-deps', '--no-build', '--pull', 'never', self.service)
        if res.returncode != 0:
            raise RuntimeError('Failed to recreate application service')
        current = container_networks(self.app)
        missing = [net for net in networks if net not in current]
        for net in missing:
            docker_checked(['network', 'connect', net, self.app])
        return missing


def docker_checked(args: list[str]) -> None:
    if docker(args, timeout=60).returncode:
        raise RuntimeError(f'Docker {args[0]} failed')


def container_identity(name: str) -> str | None:
    res = docker(['inspect', '--format', '{{.Name}} {{.Id}} {{.State.StartedAt}} {{.RestartCount}}', name], timeout=20)
    if res.returncode != 0:
        return None
    fields = res.stdout.strip().split()
    if len(fields) != 4 or fields[0] != '/' + name or not fields[3].isdigit():
        raise RuntimeError('Incomplete or aliased protected container identity')
    return res.stdout.strip()


def container_image_id(name: str) -> str:
    res = docker(['inspect', '--format', '{{.Image}}', name], timeout=20)
    if res.returncode != 0 or not res.stdout.strip():
        raise RuntimeError(f'Cannot inspect image ID for container {name}')
    return res.stdout.strip()


def container_networks(name: str) -> list[str]:
    res = docker(['inspect', '--format', '{{json .NetworkSettings.Networks}}', name], timeout=20)
    if res.returncode != 0 or not res.stdout.strip():
        raise RuntimeError('Cannot capture application network membership')
    data = json.loads(res.stdout)
    if not isinstance(data, dict):
        raise RuntimeError('Invalid application network membership')
    return sorted(data)


def check_free_space(path: Path, min_free_mb: int) -> None:
    check_path = path if path.exists() else path.parent
    usage = shutil.disk_usage(check_path)
    free_mb = usage.free // (1024 * 1024)
    if free_mb < min_free_mb:
        raise RuntimeError(f'Insufficient free disk space at {check_path}: {free_mb} MiB < {min_free_mb} MiB')


def read_caddy_cookie(caddyfile: Path) -> str:
    if not caddyfile.is_file():
        return ''
    text = caddyfile.read_text(encoding='utf-8', errors='replace')
    m = re.search(r'@authed\s+header\s+Cookie\s+([^\s\n]+)', text)
    if not m:
        return ''
    return m.group(1).strip('*"\'')


def http_request(url: str, *, host_header: str = '', cookie: str = '', timeout: int = 8) -> tuple[int, dict[str, str], str]:
    headers: dict[str, str] = {}
    if host_header:
        headers['Host'] = host_header
    if cookie:
        headers['Cookie'] = cookie
    req = urllib.request.Request(url, headers=headers, method='GET')
    try:
        with _NO_REDIRECT_OPENER.open(req, timeout=timeout) as resp:
            body = resp.read(65536).decode('utf-8', errors='replace')
            return resp.status, {k.lower(): v for k, v in resp.headers.items()}, body
    except urllib.error.HTTPError as err:
        body = err.read(65536).decode('utf-8', errors='replace') if err.fp else ''
        return err.code, {k.lower(): v for k, v in err.headers.items()}, body


def find_js_entry_ref(web_dir: Path) -> str:
    index_path = web_dir / 'index.html'
    if not index_path.is_file():
        raise RuntimeError(f'Missing deployed index.html at {index_path}')
    html = index_path.read_text(encoding='utf-8')
    m = re.search(r'(?:src|href)="(/web/assets/[^"]+\.js)"', html)
    if not m:
        raise RuntimeError('No /web/assets/*.js reference found in deployed index.html')
    return m.group(1)


def copy_tree_clean(src: Path, dst: Path) -> None:
    if dst.exists():
        shutil.rmtree(dst)
    shutil.copytree(src, dst)


def restore_web_backup(backup_web: Path, web_dir: Path) -> None:
    if not backup_web.is_dir():
        raise RuntimeError(f'Web rollback directory missing: {backup_web}')
    copy_tree_clean(backup_web, web_dir)


def cleanup_status(operation, *args) -> str:
    # Only maintenance runs here. Never publish command arguments, paths or exception text.
    try:
        operation(*args)
    except (subprocess.TimeoutExpired, TimeoutError):
        return 'timeout'
    except PermissionError:
        return 'permission_denied'
    except OSError:
        return 'io_error'
    except subprocess.SubprocessError:
        return 'failed'
    return 'ok'


def cleanup_docker(args: list[str], timeout: int) -> subprocess.CompletedProcess[str]:
    result = docker(args, timeout=timeout)
    result.check_returncode()
    return result


class TemporaryResources:
    def __init__(self):
        self.container = ''
        self.directories: list[tuple[str, Path]] = []

    def release(self, receipt: dict) -> None:
        if self.container:
            status = cleanup_status(cleanup_docker, ['rm', '-f', self.container], 20)
            receipt.get('backend', {})['containerCleanup'] = 'ok' if status == 'ok' else 'rm_' + status
        for section, path in self.directories:
            status = cleanup_status(shutil.rmtree, path)
            result = receipt.get(section, {})
            if result.get('temporaryCleanup', 'ok') == 'ok':
                result['temporaryCleanup'] = status


def deploy_web_stage(
    web_tar: Path,
    bundle_dir: Path,
    app_dir: Path,
    web_dir: Path,
    stamp: str,
    site_host: str,
    caddyfile: Path,
    caddy_url: str,
    public_safe: bool,
    *, snapshot_prepared: bool = False, temporary: TemporaryResources | None = None,
) -> dict[str, object]:
    if not site_host:
        raise RuntimeError('DEPLOY_SITE_HOST is required when deploying web assets')
    rollback_parent = app_dir / f'rollback-web-{stamp}'
    rollback_parent.mkdir(parents=True, exist_ok=snapshot_prepared)
    os.chmod(rollback_parent, 0o700)
    backup_web = rollback_parent / 'web'
    if snapshot_prepared and not backup_web.is_dir():
        raise RuntimeError('Missing prepared web rollback point')
    if web_dir.is_dir() and not snapshot_prepared:
        shutil.copytree(web_dir, backup_web)

    stage_dir = web_dir.parent / f'.botagent-web-stage-{stamp}'
    try:
        if stage_dir.exists():
            shutil.rmtree(stage_dir)
        stage_dir.mkdir(parents=True, exist_ok=True)
        point.extract_files(web_tar, stage_dir)
        for root, dirs, files in os.walk(stage_dir):
            os.chmod(root, 0o755)
            for d in dirs:
                os.chmod(Path(root) / d, 0o755)
            for f in files:
                os.chmod(Path(root) / f, 0o644)

        copy_tree_clean(stage_dir, web_dir)

        verify_src = bundle_dir / 'verify-web-deploy.sh'
        if not verify_src.is_file() and (bundle_dir.parent / 'tools/verify-web-deploy.sh').is_file():
            verify_src = bundle_dir.parent / 'tools/verify-web-deploy.sh'
        if not verify_src.is_file() and (Path(__file__).resolve().parent / 'verify-web-deploy.sh').is_file():
            verify_src = Path(__file__).resolve().parent / 'verify-web-deploy.sh'
        verify_dst = app_dir / 'verify-web-deploy.sh'
        if verify_src.is_file():
            shutil.copyfile(verify_src, verify_dst)
            os.chmod(verify_dst, 0o755)
        if not verify_dst.is_file():
            raise RuntimeError(f'Missing verify-web-deploy.sh at {verify_dst}')

        verify_bin = os.environ.get('BOTAGENT_VERIFY_WEB_BIN', 'bash')
        verify_env = dict(os.environ, CADDYFILE=str(caddyfile), BASE=caddy_url.rstrip('/'))
        res = run_proc([verify_bin, str(verify_dst), str(web_dir), site_host], env=verify_env, timeout=60)
        if res.returncode != 0:
            raise RuntimeError(f'verify-web-deploy.sh failed (rc={res.returncode})')

        entry_js = find_js_entry_ref(web_dir)
        base = caddy_url.rstrip('/')
        unauth_code, unauth_headers, _ = http_request(base + entry_js, host_header=site_host)
        cache_ctl = unauth_headers.get('cache-control', '')
        if unauth_code != 303 or 'no-store' not in cache_ctl.lower():
            raise RuntimeError(f'Unauthenticated asset gate check failed: status={unauth_code}, cache={cache_ctl!r}')

        cookie = read_caddy_cookie(caddyfile)
        if not cookie:
            raise RuntimeError('Unable to read @authed Cookie from Caddyfile for 404 gate check')
        missing_code, _, _ = http_request(base + '/web/assets/__botagent_cd_missing__.js', host_header=site_host, cookie=cookie)
        if missing_code != 404:
            raise RuntimeError(f'Missing asset 404 gate check failed: status={missing_code}')

        log_step(f'[web] verified ({entry_js}, unauth=303 no-store, missing=404)', site_host, public_safe)
        return {
            'status': 'ok',
            'rollbackDir': str(rollback_parent),
            'entryJs': entry_js,
            'unauthStatus': unauth_code,
            'missingStatus': missing_code,
            'indexSha256': sha256_file(web_dir / 'index.html'),
        }
    except Exception:
        if backup_web.is_dir():
            restore_web_backup(backup_web, web_dir)
        raise
    finally:
        if temporary is None:
            cleanup_status(shutil.rmtree, stage_dir)
        else:
            temporary.directories.append(('web', stage_dir))


def resolve_runtime_root(app_dir: Path, data_dir: Path) -> Path:
    if data_dir == app_dir and (app_dir / 'data').is_dir():
        return app_dir / 'data'
    return data_dir


def resolve_plugins_paths(runtime_root: Path) -> tuple[Path, str]:
    if (runtime_root / 'data/plugins').is_dir():
        return runtime_root / 'data/plugins', '/data/data/plugins'
    if (runtime_root / 'plugins').is_dir():
        return runtime_root / 'plugins', '/data/plugins'
    if (runtime_root / 'data').is_dir():
        return runtime_root / 'data/plugins', '/data/data/plugins'
    return runtime_root / 'plugins', '/data/plugins'


def find_sqlite_db(runtime_root: Path) -> Path | None:
    candidates = (runtime_root / 'data' / 'botagent.db', runtime_root / 'botagent.db')
    for path in candidates:
        if path.is_file() and path.stat().st_size > 0:
            return path
    for path in candidates:
        if path.is_file():
            return path
    return None


def require_transition_for_old_db(database):
    if database and point.db_state(database)[0] == 19:
        raise ValueError('Schema 19 cutover requires an explicit complete transition stage')


def transition_paths(runtime):
    databases = [runtime / name for name in ('botagent.db', 'data/botagent.db') if os.path.lexists(runtime / name)]
    plugins = [runtime / name for name in ('plugins', 'data/plugins') if os.path.lexists(runtime / name)]
    if len(databases) != 1 or len(plugins) != 1 or databases[0].parent != plugins[0].parent:
        raise ValueError('Transition requires a single matching active database and plugin directory')
    db = point.volume.checked_path(runtime, databases[0].relative_to(runtime))
    packages = point.volume.checked_path(runtime, plugins[0].relative_to(runtime))
    return db, packages, '/data/' + packages.relative_to(runtime).as_posix()


def check_regular_target(target, app, runtime, web):
    service = target.check_target(app)['services'][target.service]
    result = docker(['inspect', '--format', '{{json .Mounts}}', target.app], timeout=20)
    if result.returncode:
        raise ValueError('Cannot verify the running data mount')
    point.check_regular_layout(app, runtime, web, service, json.loads(result.stdout))
    point.regular_paths(runtime)


def rollback_inputs(target: Topology, rollback_dir: Path, networks: list[str]) -> tuple[str, str, dict]:
    if not rollback_dir.is_dir():
        raise RuntimeError('Missing backend rollback directory')
    prev_tag = f'{target.repository}:prev-release-{rollback_dir.name.removeprefix("rollback-release-")}'
    check_tag = docker(['image', 'inspect', '--format', '{{.Id}}', prev_tag], timeout=20)
    if check_tag.returncode != 0 or not check_tag.stdout.strip():
        raise RuntimeError(f'Missing rollback image tag {prev_tag}; refusing unsafe fallback to :prev')
    image = check_tag.stdout.strip()
    record = point.read_record(rollback_dir, target._asdict(), image)
    networks = record['networks']
    if not isinstance(networks, list) or not all(isinstance(n, str) and re.fullmatch(r'[a-zA-Z0-9][a-zA-Z0-9_.-]*', n) for n in networks):
        raise ValueError('Invalid rollback networks')
    return prev_tag, image, record


def restore_backend_from_rollback(
    rollback_dir: Path, app_dir: Path, data_dir: Path, networks: list[str], health_url: str, timeout_sec: int, target: Topology,
    web_dir: Path | None = None,
) -> dict[str, object]:
    target.check_owner()
    prev_tag, image_id, record = rollback_inputs(target, rollback_dir, networks)
    if record['transition'] and (web_dir is None or record['web'] is None):
        raise ValueError('Cross-version rollback requires the bound web and backend set')
    before = container_identity(target.napcat)
    runtime = resolve_runtime_root(app_dir, data_dir)
    if record['transition'] and (record['protected'] != before or record['runtime'] != str(runtime.resolve())
                                  or record['webRoot'] != str(web_dir.resolve())):
        raise ValueError('Transition recovery target drifted')
    if point.model_digest(target.model(app_dir, rollback_dir, historical=True)) != record['modelSha']:
        raise ValueError('Saved configuration does not reproduce the old Compose model')
    docker_checked(['stop', '--time', '30', target.app])
    point.restore_files(rollback_dir, app_dir, runtime, record, web_dir)
    docker_checked(['tag', prev_tag, target.repository + ':latest'])
    try:
        target.recreate(app_dir, record['networks'])
        if container_image_id(target.app) != image_id or not set(record['networks']).issubset(container_networks(target.app)):
            raise RuntimeError('Rollback running identity mismatch')
        readiness = wait_backend_ready(target, before, health_url, record['oldVersion'], min(timeout_sec, 90), False)
        return {'restoredImageTag': prev_tag, **readiness}
    except Exception:
        docker_checked(['stop', '--time', '30', target.app])
        raise


def prune_old_rollbacks(app_dir: Path, prefix: str, keep: int, protected: set[str]) -> None:
    if keep <= 0:
        return
    # A surviving backend record can require its web tree even for backend-only recovery.
    if prefix == 'rollback-web-':
        protected = protected | {'rollback-web-' + p.name.removeprefix('rollback-release-')
                                 for p in app_dir.glob('rollback-release-*') if p.is_dir()}
    dirs = sorted(
        [p for p in app_dir.iterdir() if p.is_dir() and not p.is_symlink() and p.name.startswith(prefix) and p.name not in protected],
        key=lambda p: p.name,
        reverse=True,
    )
    for old in dirs[keep:]:
        shutil.rmtree(old)
        if prefix == 'rollback-release-':
            pair = app_dir / ('rollback-web-' + old.name.removeprefix(prefix))
            if pair.is_dir() and not pair.is_symlink() and not (pair / 'web-target.json').exists():
                shutil.rmtree(pair)


def rollback_cleanup(app_dir: Path, prefix: str, stamp: str, keep: int) -> str:
    if keep <= 0:
        return 'disabled'
    return cleanup_status(prune_old_rollbacks, app_dir, prefix, keep, {prefix + stamp})


def prune_old_image_tags(app_dir: Path, keep_candidates: int, keep_rollbacks: int, protected_tags: set[str], repository: str, result: dict) -> None:
    res = cleanup_docker(['images', repository, '--format', '{{.Repository}}:{{.Tag}}'], 20)
    prev_tags: set[str] = set()
    candidate_tags: set[str] = set()
    for line in res.stdout.splitlines():
        ref = line.split('\t', 1)[0].strip()
        if ':' not in ref:
            continue
        repo, tag = ref.rsplit(':', 1)
        if repo != repository:
            continue
        if tag.startswith('prev-release-'):
            prev_tags.add(ref)
        elif tag.startswith('candidate-'):
            candidate_tags.add(ref)

    to_remove: list[str] = []
    if keep_rollbacks > 0:
        surviving_prev = {
            f'{repository}:prev-release-{p.name.removeprefix("rollback-release-")}'
            for p in app_dir.iterdir()
            if p.is_dir() and p.name.startswith('rollback-release-')
        }
        to_remove.extend(sorted(ref for ref in prev_tags if ref not in surviving_prev and ref not in protected_tags))
    if keep_candidates > 0:
        ordered_candidates = sorted(candidate_tags, reverse=True)
        keep_candidate_set = set(ordered_candidates[:keep_candidates]) | protected_tags
        to_remove.extend(ref for ref in ordered_candidates if ref not in keep_candidate_set)

    for old_ref in to_remove:
        status = cleanup_status(cleanup_docker, ['rmi', old_ref], 30)
        if status == 'ok':
            result['prunedImageTags'].append(old_ref)
        else:
            result['imageCleanup'] = 'rmi_' + status
            if status == 'timeout':
                break


def wait_backend_ready(
    target: Topology,
    napcat_before: str | None,
    health_url: str,
    expected_version: str,
    timeout_sec: int,
    allow_unready: bool,
) -> dict[str, object]:
    deadline = time.monotonic() + timeout_sec
    last_reason = 'starting'
    while time.monotonic() < deadline:
        if napcat_before is not None:
            napcat_now = container_identity(target.napcat)
            if napcat_now != napcat_before:
                raise RuntimeError('Protected container identity changed unexpectedly')

        insp = docker(['inspect', '--format', '{{.State.Status}} {{.State.Health.Status}}', target.app], timeout=15)
        if insp.returncode != 0:
            last_reason = 'inspect_failed'
            time.sleep(2)
            continue
        health_state = insp.stdout.strip()
        if health_state != 'running healthy':
            last_reason = f'container={health_state}'
            time.sleep(2)
            continue

        try:
            h_code, _, h_body = http_request(health_url.rstrip('/') + '/healthz', timeout=5)
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            last_reason = f'healthz_err={type(exc).__name__}'
            time.sleep(2)
            continue
        if h_code != 200:
            last_reason = f'healthz={h_code}'
            time.sleep(2)
            continue
        try:
            h_json = json.loads(h_body)
        except json.JSONDecodeError:
            h_json = {}
        actual_ver = str(h_json.get('version', ''))
        if not actual_ver:
            last_reason = 'business_version_unavailable'
            time.sleep(2)
            continue
        if expected_version and actual_ver != expected_version:
            raise RuntimeError(f'Deployed version mismatch: expected {expected_version}, got {actual_ver}')

        if allow_unready:
            return {'version': actual_ver or expected_version, 'healthz': 200, 'readyz': 'skipped'}

        try:
            r_code, _, r_body = http_request(health_url.rstrip('/') + '/readyz', timeout=5)
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            last_reason = f'readyz_err={type(exc).__name__}'
            time.sleep(2)
            continue
        if r_code == 200:
            try:
                r_json = json.loads(r_body)
            except json.JSONDecodeError:
                r_json = {}
            if r_json.get('ready') is True and r_json.get('onebot') == 'connected':
                return {'version': actual_ver or expected_version, 'healthz': 200, 'readyz': 200}
            last_reason = 'readyz_payload_not_connected'
        else:
            last_reason = f'readyz={r_code}'
        time.sleep(2)
    raise RuntimeError(f'Backend readiness timeout: {last_reason}')


def _parse_plugin_preflight_entries(stdout: str, *, expected_compatible: bool) -> tuple[dict[str, dict[str, object]], int]:
    """严格解析 --check-plugin-state 的 JSON 报告；任何畸形、缺字段或重复 ID 均抛出 ValueError。"""
    try:
        report = json.loads(stdout)
    except json.JSONDecodeError as exc:
        raise ValueError('Malformed plugin-state preflight report') from exc
    if not isinstance(report, dict) or report.get('compatible') is not expected_compatible:
        raise ValueError('Unexpected plugin-state preflight compatibility flag')
    reader_ver = report.get('candidateReaderVersion')
    if type(reader_ver) is not int or reader_ver < 1:
        raise ValueError('Invalid candidateReaderVersion in plugin-state preflight report')
    entries = report.get('entries')
    if not isinstance(entries, list) or not entries:
        raise ValueError('Empty or invalid entries in plugin-state preflight report')
    by_id: dict[str, dict[str, object]] = {}
    for entry in entries:
        if not isinstance(entry, dict):
            raise ValueError('Invalid entry in plugin-state preflight report')
        plugin_id = entry.get('id')
        if not isinstance(plugin_id, str) or not plugin_id or plugin_id in by_id:
            raise ValueError('Duplicate or invalid plugin id in preflight report')
        if type(entry.get('compatible')) is not bool:
            raise ValueError('Invalid compatible flag in preflight report')
        if expected_compatible and entry['compatible'] is not True:
            raise ValueError('Inconsistent compatible entry in preflight report')
        by_id[plugin_id] = entry
    return by_id, reader_ver


def _verify_transition_candidate_preflight(
    preflight_res: subprocess.CompletedProcess[str],
    verify_res: subprocess.CompletedProcess[str],
    plugins_dir: Path,
) -> None:
    """过渡模式候选插件预检校验：仅豁免旧宿主已验过的内置 system.* 因历史契约哈希报 plugin_metadata_unreadable。"""
    if verify_res.returncode == 0:
        return
    if verify_res.returncode != 3:
        raise RuntimeError('Candidate reader rejected staged plugins')
    try:
        old_entries, _ = _parse_plugin_preflight_entries(preflight_res.stdout, expected_compatible=True)
        cand_entries, cand_reader_ver = _parse_plugin_preflight_entries(verify_res.stdout, expected_compatible=False)
    except ValueError:
        raise RuntimeError('Candidate reader rejected staged plugins') from None

    # 候选与旧宿主报告均必须完整覆盖磁盘上所有非隐藏插件目录（含全部 13 枚官方插件与任意第三方插件）。
    disk_ids = {p.name for p in plugins_dir.iterdir() if p.is_dir() and not p.name.startswith('.')}
    if set(cand_entries) != disk_ids or set(old_entries) != disk_ids or not (point.OFFICIAL <= set(cand_entries)):
        raise RuntimeError('Candidate reader rejected staged plugins')

    incompatible = [entry for entry in cand_entries.values() if entry['compatible'] is False]
    if not incompatible:
        raise RuntimeError('Candidate reader rejected staged plugins')

    for plugin_id, entry in cand_entries.items():
        if entry['compatible'] is True:
            allowed_codes = ('readable',) if plugin_id in point.OFFICIAL else ('readable', 'no_state')
            if entry.get('code') not in allowed_codes:
                raise RuntimeError('Candidate reader rejected staged plugins')
            continue
        if plugin_id not in point.BUILTIN_SYSTEM or entry.get('code') != 'plugin_metadata_unreadable':
            raise RuntimeError('Candidate reader rejected staged plugins')
        old_entry = old_entries.get(plugin_id)
        if old_entry is None or old_entry.get('compatible') is not True or old_entry.get('code') != 'readable':
            raise RuntimeError('Candidate reader rejected staged plugins')
        cand_fp = entry.get('fingerprint')
        if (not isinstance(cand_fp, str) or not re.fullmatch(r'sha256:[0-9a-f]{64}', cand_fp)
                or old_entry.get('fingerprint') != cand_fp):
            raise RuntimeError('Candidate reader rejected staged plugins')
        recovery = entry.get('recovery')
        if (not isinstance(recovery, dict) or recovery.get('id') != plugin_id
                or type(recovery.get('formatVersion')) is not int or recovery['formatVersion'] < 1
                or recovery.get('pending') is not None or recovery.get('pendingUninstall') is not False
                or type(recovery.get('minimumReaderVersion')) is not int
                or not (1 <= recovery['minimumReaderVersion'] <= cand_reader_ver)):
            raise RuntimeError('Candidate reader rejected staged plugins')


def deploy_backend_stage(
    target: Topology,
    app_tar: Path,
    dockerfile_src: Path,
    app_dir: Path,
    data_dir: Path,
    stamp: str,
    napcat_before: str | None,
    health_url: str,
    expected_version: str,
    timeout_sec: int,
    allow_unready: bool,
    stage: Path | None = None,
    web_dir: Path | None = None,
    adopt_web=None,
    *, migrate_root_owner=False, regular_cd=False, temporary: TemporaryResources | None = None,
) -> dict[str, object]:
    if migrate_root_owner and not stage:
        raise ValueError('Owner migration requires an explicit complete transition stage')
    current_image = container_image_id(target.app)
    prior_networks = container_networks(target.app)

    rollback_dir = app_dir / f'rollback-release-{stamp}'
    rollback_dir.mkdir(parents=True, exist_ok=False)
    os.chmod(rollback_dir, 0o700)

    scratch_ctx = app_dir / f'.deploy-ctx-{stamp}'
    preflight_dir = app_dir / f'.deploy-preflight-{stamp}'
    scratch_ctx.mkdir(parents=True, exist_ok=True)
    preflight_dir.mkdir(parents=True, exist_ok=True)
    os.chmod(scratch_ctx, 0o700)
    os.chmod(preflight_dir, 0o700)

    candidate_tag = f'{target.repository}:candidate-{stamp}'
    candidate_container = ''
    stopped = False
    adopted = False
    try:
        shutil.copyfile(app_tar, scratch_ctx / 'app.tar.gz')
        shutil.copyfile(dockerfile_src, scratch_ctx / 'Dockerfile.app')
        iid_file = scratch_ctx / 'image.iid'

        build_res = docker(['build', '-f', str(scratch_ctx / 'Dockerfile.app'), '-t', candidate_tag, '--iidfile', str(iid_file), str(scratch_ctx)], timeout=600)
        if build_res.returncode != 0:
            raise RuntimeError(f'Candidate docker build failed: {build_res.stderr[-400:]}')
        candidate_image = iid_file.read_text(encoding='utf-8').strip()

        create_res = docker(['create', '--network', 'none', '--entrypoint', '/bin/true', candidate_tag], timeout=30)
        if create_res.returncode != 0 or not create_res.stdout.strip():
            raise RuntimeError('Failed to create candidate inspection container')
        candidate_container = create_res.stdout.strip().splitlines()[-1]
        cp_res = docker(['cp', f'{candidate_container}:/app/BotAgent.Headless.dll', str(preflight_dir / 'candidate.dll')], timeout=30)
        if cp_res.returncode != 0:
            raise RuntimeError('Failed to extract BotAgent.Headless.dll from candidate image')
        # Bind only the binary: UID 10001 cannot traverse the host's private 0700 scratch directory.
        os.chmod(preflight_dir / 'candidate.dll', 0o644)

        runtime_root = resolve_runtime_root(app_dir, data_dir)
        if stage:
            live_db, plugins_dir, container_plugins_dir = transition_paths(runtime_root)
        elif regular_cd:
            live_db, plugins_dir, container_plugins_dir = point.regular_paths(runtime_root)
        else:
            plugins_dir, container_plugins_dir = resolve_plugins_paths(runtime_root)
            live_db = find_sqlite_db(runtime_root)
        config_before = point.file_set(app_dir)
        saved_web = app_dir / f'rollback-web-{stamp}' / 'web'
        saved_web_hash = point.tree_hash(saved_web) if saved_web.is_dir() else None
        cold_inputs = None
        old_version = ''
        if stage:
            if (not live_db or not saved_web_hash or not web_dir or point.tree_hash(web_dir) != saved_web_hash
                    or expected_version != '0.1.0' or allow_unready or napcat_before is None or not all(config_before.values())):
                raise ValueError('Transition requires complete old application, database, web and protected identities')
            point.plain(stage)
            target.check_running_environment(app_dir, runtime_root)
            point.volume.inventory(runtime_root, live_db, plugins_dir, allow_root=migrate_root_owner)
            cold_inputs = point.tree_hash(stage)
            settings = target.transition(app_dir, stage)
            staged = point.official_state(stage / 'plugins', expected_version, staged=True)
            old_plugins = point.official_state(plugins_dir)
            old_tree = point.tree_hash(plugins_dir, ignore_runtime_shadows=True)
            old_db_state = point.db_state(live_db, True)
            old_credentials = point.credential_counts(live_db)
            if old_db_state[0] != 19:
                raise ValueError('Transition source must still be schema 19')
            old_version = wait_backend_ready(target, napcat_before, health_url, '', timeout_sec, False)['version']
            if not re.fullmatch(r'2\.\d+\.\d+', old_version):
                raise ValueError('Transition source host version is not the old generation')
        else:
            settings = target.check_target(app_dir)['services'][target.service].get('environment', {})
            require_transition_for_old_db(live_db)
            if regular_cd:
                ready = wait_backend_ready(target, napcat_before, health_url, '', timeout_sec, False)
                old_version = point.require_host_version(ready['version'])
        model_sha = point.model_digest(target.model(app_dir, historical=True))
        if container_image_id(target.app) != current_image or container_identity(target.napcat) != napcat_before:
            raise RuntimeError('Deployment source identity changed before stop')
        docker_checked(['tag', current_image, target.repository + ':prev'])
        docker_checked(['tag', current_image, f'{target.repository}:prev-release-{stamp}'])

        offsets = log_offsets(runtime_root)

        docker_checked(['stop', '--time', '30', target.app])
        stopped = True

        if (point.file_set(app_dir) != config_before or container_image_id(target.app) != current_image
                or container_networks(target.app) != prior_networks or container_identity(target.napcat) != napcat_before
                or point.model_digest(target.model(app_dir, historical=True)) != model_sha):
            raise RuntimeError('Source configuration changed before snapshot')
        if adopt_web and not stage and point.tree_hash(web_dir) != saved_web_hash:
            raise ValueError('Web changed before snapshot')
        if stage and (point.tree_hash(stage) != cold_inputs
                      or point.tree_hash(plugins_dir, ignore_runtime_shadows=True) != old_tree
                      or point.official_state(plugins_dir) != old_plugins
                      or point.tree_hash(web_dir) != saved_web_hash):
            raise RuntimeError('Transition input changed before snapshot')
        db_info = None
        if regular_cd:
            point.regular_paths(runtime_root)
        if stage:
            paths = point.volume.inventory(runtime_root, live_db, plugins_dir, allow_root=migrate_root_owner)
            volume_sha = point.save_volume(rollback_dir, app_dir, live_db, paths)
        if live_db:
            snapshot = rollback_dir / 'botagent.db'
            source = rollback_dir / 'sqlite-before' / live_db.name if stage else live_db
            user_version = vacuum_sqlite_snapshot(source, snapshot, isolate=bool(stage))
            state = point.db_state(snapshot, bool(stage))
            if regular_cd and (user_version != point.REGULAR_SCHEMA or state[0] != point.REGULAR_SCHEMA):
                raise ValueError('Unsupported regular snapshot generation')
            if stage and (state != old_db_state or point.credential_counts(snapshot) != old_credentials):
                raise RuntimeError('Cold database did not match the source metadata')
            db_info = dict(version=user_version, switches=state[1], sha256=sha256_file(snapshot), owner=point.owner(live_db))
        plugin_manifests = archive_plugins_dir(plugins_dir, rollback_dir / 'plugins-before.tar')
        for name, sha in config_before.items():
            if sha:
                point.copy_file(app_dir / name, rollback_dir / name)
        db_dest = live_db or runtime_root / ('data/botagent.db' if (runtime_root / 'data').is_dir() else 'botagent.db')
        record = dict(format=2, stamp=stamp, transition=bool(stage), oldVersion=old_version, topology=target._asdict(),
                      networks=prior_networks, image=current_image, files=config_before, database=db_info,
                      databasePath=db_dest.relative_to(runtime_root).as_posix(), pluginsPath=plugins_dir.relative_to(runtime_root).as_posix(),
                      pluginsTar=sha256_file(rollback_dir / 'plugins-before.tar'), pluginsExisted=plugins_dir.is_dir(),
                      pluginsTree=point.tree_hash(plugins_dir) if plugins_dir.is_dir() else None,
                      pluginOwner=point.owner(plugins_dir) if plugins_dir.is_dir() else None, web=saved_web_hash,
                      runtime=str(runtime_root.resolve()), webRoot=str(web_dir.resolve()) if web_dir else None, protected=napcat_before,
                      modelSha=model_sha)
        if stage:
            record.update(format=3, volumeSha256=volume_sha)
        (rollback_dir / 'deployment-target.json').write_text(json.dumps(record), encoding='utf-8')
        rollback_inputs(target, rollback_dir, prior_networks)
        if stage:
            with point.Exchange() as exchange:
                for name in ('.env', 'docker-compose.yml'):
                    exchange.prepare(app_dir / name, lambda p, n=name: point.copy_file(stage / n, p))
                def stage_packages(dest):
                    shutil.copytree(plugins_dir, dest)
                    for plugin, (rel, _) in staged.items():
                        for part in ('installed.json', rel):
                            shutil.copyfile(stage / 'plugins' / plugin / part, dest / plugin / part)
                    if os.name == 'posix':
                        point.permissions(dest, list(point.volume.APP_ID))
                    if point.official_state(dest, expected_version) != staged:
                        raise ValueError('Staged plugin generation drifted')
                exchange.prepare(plugins_dir, stage_packages)
                if point.tree_hash(stage) != cold_inputs:
                    raise ValueError('Candidate stage changed during adoption')
                adopted = True
                exchange.install()
            target.check_target(app_dir)
            point.volume.adopt_external(runtime_root, paths, record['databasePath'])
            point.volume.verify_access(runtime_root, record['databasePath'], record['pluginsPath'], paths)

        # Both readers open the adopted private tree without capabilities, including an older image that defaults to root.
        reader_user = ['--user', '10001:10001'] if stage else []
        preflight_res = docker(
            [
                'run',
                '--rm',
                *reader_user,
                '--network',
                'none',
                '--read-only',
                '--cap-drop',
                'ALL',
                '--security-opt',
                'no-new-privileges',
                '--volumes-from',
                target.app + ':ro',
                '--mount',
                f'type=bind,src={preflight_dir / "candidate.dll"},dst=/candidate.dll,readonly',
                '--entrypoint',
                'dotnet',
                current_image,
                '/app/BotAgent.Headless.dll',
                '--check-plugin-state',
                container_plugins_dir,
                '--candidate',
                '/candidate.dll',
            ],
            timeout=60,
        )
        if preflight_res.returncode != 0:
            raise RuntimeError(f'Offline plugin-state preflight rejected candidate (rc={preflight_res.returncode})')
        if stage:
            verify = docker(['run', '--rm', *reader_user, '--network', 'none', '--read-only', '--cap-drop', 'ALL', '--security-opt',
                             'no-new-privileges', '--volumes-from', target.app + ':ro', '--entrypoint', 'dotnet', candidate_image,
                             '/app/BotAgent.Headless.dll', '--check-plugin-state', container_plugins_dir,
                             '--candidate', '/app/BotAgent.Headless.dll'], timeout=60)
            _verify_transition_candidate_preflight(preflight_res, verify, plugins_dir)

        adopted = True
        shutil.copyfile(app_tar, app_dir / 'app.tar.gz')
        shutil.copyfile(dockerfile_src, app_dir / 'Dockerfile.app')
        os.chmod(app_dir / 'app.tar.gz', 0o644)
        os.chmod(app_dir / 'Dockerfile.app', 0o644)

        target.check_target(app_dir)
        docker_checked(['tag', candidate_image, target.repository + ':latest'])
        adopted = True
        reattached = target.recreate(app_dir, prior_networks)

        ready_info = wait_backend_ready(target, napcat_before, health_url, expected_version, timeout_sec, allow_unready)
        running_image = container_image_id(target.app)
        if running_image != candidate_image:
            raise RuntimeError(f'Running image mismatch: expected {candidate_image}, got {running_image}')
        if regular_cd:
            point.regular_paths(runtime_root)
        if stage and (point.db_state(live_db, True) != (20, db_info['switches']) or point.official_state(plugins_dir, expected_version) != staged):
            raise RuntimeError('Adopted database, switches or plugin generation mismatch')
        if stage:
            total, secrets, legacy, canonical = old_credentials
            if point.credential_counts(live_db) != [total, secrets, 0, canonical + legacy]:
                raise RuntimeError('Provider credential reference counts changed unexpectedly')
        logs = deployment_log_result(offsets, settings.get('BOTAGENT_LOG_FILE') == '0')
        if stage and (logs['newErrorLines'] != 0 or not adopt_web):
            raise RuntimeError('Cross-version deployment requires verified logs and web')
        if adopt_web:
            adopt_web()
        return {
            'status': 'ok',
            'rollbackDir': str(rollback_dir),
            'previousImage': current_image,
            'candidateImage': candidate_image,
            'runningImage': running_image,
            'sqliteUserVersion': db_info['version'] if db_info else None,
            'pluginManifestsBackedUp': plugin_manifests,
            'extraNetworksReattached': reattached,
            **logs,
            **ready_info,
        }
    except Exception:
        if adopted:
            restore_backend_from_rollback(rollback_dir, app_dir, data_dir, prior_networks, health_url, timeout_sec, target, web_dir)
        elif stopped:
            docker_checked(['start', target.app])
        raise
    finally:
        resources = temporary or TemporaryResources()
        resources.container = candidate_container
        resources.directories.extend([('backend', scratch_ctx), ('backend', preflight_dir)])
        if temporary is None:
            resources.release({})


def receipt_json(receipt: dict[str, object], public_safe: bool) -> str:
    if not public_safe:
        return json.dumps(receipt, indent=2)
    # Topology overrides can identify a private registry, host directory or network.
    visible = {k: receipt[k] for k in ('action', 'scope', 'stamp', 'verifiedAssets', 'napcatUntouched') if k in receipt}
    for section in ('web', 'backend'):
        result = receipt.get(section)
        if isinstance(result, dict):
            keys = ('status', 'rollbackCleanup', 'containerCleanup', 'temporaryCleanup', 'imageCleanup',
                    'entryJs', 'unauthStatus', 'missingStatus', 'indexSha256', 'previousImage', 'candidateImage', 'logStatus',
                    'runningImage', 'sqliteUserVersion', 'pluginManifestsBackedUp', 'newErrorLines', 'healthz', 'readyz', 'version')
            visible[section] = {k: result[k] for k in keys if k in result}
    return json.dumps(visible, indent=2)


@contextlib.contextmanager
def receipt_directory(path: Path, public_safe: bool):
    # Pin every component. A sudo caller controls the staging directory and may rename it.
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
    parent = path.absolute().parent
    if '..' in parent.parts or path.name in ('', '..'):
        raise ValueError('Invalid receipt destination')
    with contextlib.ExitStack() as stack:
        fd = None
        for part in parent.parts:
            fd = os.open(part, flags, dir_fd=fd)
            stack.callback(os.close, fd)
        directory = os.fstat(fd)
        owner = directory.st_uid
        sudo_uid = os.environ.get('SUDO_UID') if os.geteuid() == 0 else None
        if stat.S_IMODE(directory.st_mode) != 0o700 or sudo_uid not in (None, str(owner)):
            raise PermissionError('Expected a private receipt directory owned by the caller')
        if owner != os.geteuid() and (os.geteuid() != 0 or not public_safe or parent.parent != Path('/tmp')
                                     or path.name != 'receipt.json'):
            raise PermissionError('Unsafe receipt handoff')
        try:
            old = os.stat(path.name, dir_fd=fd, follow_symlinks=False)
        except FileNotFoundError:
            old = None
        if old and (not stat.S_ISREG(old.st_mode) or old.st_nlink != 1 or old.st_uid != owner):
            raise PermissionError('Unsafe receipt target')
        yield fd, owner


def write_posix_receipt(path: Path, text: str, public_safe: bool) -> None:
    with receipt_directory(path, public_safe) as (directory, owner):
        name = '.receipt-' + secrets.token_hex(16)
        fd = os.open(name, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600, dir_fd=directory)
        try:
            with os.fdopen(fd, 'wb') as stream:
                stream.write((text + '\n').encode('utf-8'))
                stream.flush()
                # Only transfer the freshly created inode, never chown a caller-controlled path.
                os.fchmod(fd, 0o600)
                if owner != os.geteuid():
                    os.fchown(fd, owner, -1)
                os.fsync(fd)
                if not os.path.samestat(os.fstat(fd), os.stat(name, dir_fd=directory, follow_symlinks=False)):
                    raise PermissionError('Receipt temporary file changed')
                os.replace(name, path.name, src_dir_fd=directory, dst_dir_fd=directory)
                os.fsync(directory)
        except BaseException:
            with contextlib.suppress(FileNotFoundError):
                os.unlink(name, dir_fd=directory)
            raise


def save_receipt(destination: str, receipt: dict, public_safe: bool) -> str:
    text = receipt_json(receipt, public_safe)
    if destination and os.name == 'posix':
        write_posix_receipt(Path(destination), text, public_safe)
    elif destination:
        path = Path(destination)
        stream = tempfile.NamedTemporaryFile(dir=path.parent, delete=False)
        try:
            with stream:
                stream.write((text + '\n').encode('utf-8'))
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(stream.name, path)
        except BaseException:
            Path(stream.name).unlink(missing_ok=True)
            raise
    return text


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='command', required=True)

    for cmd_name in ('deploy', 'rollback'):
        p = sub.add_parser(cmd_name)
        if cmd_name == 'deploy':
            p.add_argument('--bundle-dir', required=True)
            p.add_argument('--transition-dir', type=Path, help='Separate prepared .env, application Compose and compatible official plugin set')
            p.add_argument('--migrate-root-owner', action='store_true', help='Allow a stopped transition volume owned by 0:0 to move to 10001:10001')
            p.add_argument('--expected-version', default='')
            p.add_argument('--min-free-mb', type=int, default=1024)
            p.add_argument('--keep-rollbacks', type=int, default=5)
        else:
            p.add_argument('--stamp', required=True)
        p.add_argument('--app-dir', default='/opt/botagent')
        p.add_argument('--app-container', default=Topology().app)
        p.add_argument('--napcat-container', default=Topology().napcat)
        p.add_argument('--compose-project', default=Topology().project)
        p.add_argument('--compose-service', default=Topology().service)
        p.add_argument('--image-repository', default=Topology().repository)
        p.add_argument('--web-dir', default='/var/www/botagent-web')
        p.add_argument('--data-dir', default='')
        p.add_argument('--regular-cd', action='store_true')
        p.add_argument('--scope', choices=('all', 'backend', 'web'), default='all')
        p.add_argument('--caddyfile', default='/etc/caddy/Caddyfile')
        p.add_argument('--health-url', default='http://127.0.0.1:8080')
        p.add_argument('--caddy-url', default='http://127.0.0.1:8081')
        p.add_argument('--timeout-sec', type=int, default=180)
        p.add_argument('--allow-missing-napcat', action='store_true')
        p.add_argument('--allow-unready', action='store_true')
        p.add_argument('--public-log-safe', action='store_true')
        p.add_argument('--receipt-out', default='')

    args = parser.parse_args(argv)
    app_dir = Path(args.app_dir)
    web_dir = Path(args.web_dir)
    data_dir = Path(args.data_dir) if args.data_dir else app_dir
    site_host = os.environ.get('DEPLOY_SITE_HOST', '').strip()
    public_safe = bool(args.public_log_safe)
    if args.receipt_out and os.name == 'posix':
        with receipt_directory(Path(args.receipt_out), public_safe):
            pass

    target = Topology(args.app_container, args.napcat_container, args.compose_project, args.compose_service, args.image_repository)
    target.validate()
    stage = getattr(args, 'transition_dir', None)
    if getattr(args, 'migrate_root_owner', False) and not stage:
        raise ValueError('Owner migration requires an explicit complete transition stage')
    if args.regular_cd:
        if stage or args.allow_unready or args.allow_missing_napcat or not args.data_dir or data_dir == app_dir:
            raise ValueError('Regular CD requires a dedicated runtime and all safety gates')
        if args.command == 'rollback':
            if not re.fullmatch(r'[0-9]{8}T[0-9]{6}Z', args.stamp):
                raise ValueError('Invalid rollback stamp')
            dt.datetime.strptime(args.stamp, '%Y%m%dT%H%M%SZ')
        check_regular_target(target, app_dir, data_dir, web_dir)
    if stage:
        stage = stage.resolve(strict=True)
        if (args.scope != 'all' or args.allow_unready or args.allow_missing_napcat or args.expected_version != '0.1.0'
                or any(stage.is_relative_to(p.resolve()) or p.resolve().is_relative_to(stage) for p in (app_dir, data_dir, web_dir))):
            raise ValueError('Transition stage must be separate, with all components and safety gates enabled')
    napcat_before = container_identity(target.napcat)
    if napcat_before is None and not args.allow_missing_napcat:
        raise RuntimeError('Protected container not found; aborting deployment')
    if args.scope in ('all', 'backend'):
        if stage:
            target.transition(app_dir, stage)
        elif args.command == 'rollback':
            target.check_owner()
        else:
            target.check_target(app_dir)

    if args.command == 'rollback':
        stamp = args.stamp.strip()
        if not re.fullmatch(r'[0-9]{8}T[0-9]{6}Z', stamp):
            raise ValueError('Invalid rollback stamp')
        receipt: dict[str, object] = {'action': 'rollback', 'stamp': stamp, 'scope': args.scope}
        rollback_dir = app_dir / f'rollback-release-{stamp}'
        if args.regular_cd:
            record = rollback_inputs(target, rollback_dir, [])[2] if rollback_dir.is_dir() else None
            point.check_regular_recovery(app_dir, data_dir, web_dir, stamp, args.scope, target._asdict(), record)
        if args.scope == 'web':
            if rollback_dir.is_dir() and rollback_inputs(target, rollback_dir, [])[2]['transition']:
                raise ValueError('Cross-version rollback cannot restore only web')
            backup_web = app_dir / f'rollback-web-{stamp}/web'
            restore_web_backup(backup_web, web_dir)
            receipt['web'] = {'status': 'rolled_back', 'from': str(backup_web)}
        if args.scope in ('all', 'backend'):
            prior_nets = container_networks(target.app)
            receipt['backend'] = restore_backend_from_rollback(rollback_dir, app_dir, data_dir, prior_nets, args.health_url, args.timeout_sec, target,
                                                              web_dir if args.scope == 'all' else None)
            if args.scope == 'all':
                receipt['web'] = {'status': 'rolled_back'}
        if container_identity(target.napcat) != napcat_before:
            raise RuntimeError('Protected container identity changed during rollback')
        receipt['napcatUntouched'] = napcat_before is not None
        out_json = save_receipt(args.receipt_out, receipt, public_safe)
        log_step(out_json, site_host, public_safe)
        return 0

    bundle_dir = Path(args.bundle_dir)
    verified_sums = verify_sha256sums(bundle_dir)
    app_tar, web_tar, dockerfile_src = resolve_bundle_assets(bundle_dir)
    if args.scope in ('all', 'backend') and (app_tar is None or dockerfile_src is None):
        raise RuntimeError('Missing linux-x64 tarball or Dockerfile.app in bundle')
    if args.scope in ('all', 'web') and web_tar is None:
        raise RuntimeError('Missing web tarball in bundle')
    if any(asset and sha256_file(asset) != verified_sums.get(asset.name) for asset in (app_tar, web_tar, dockerfile_src)):
        raise ValueError('Selected release asset is not bound to the checksum file')

    if not stage and args.scope in ('all', 'backend'):
        require_transition_for_old_db(find_sqlite_db(resolve_runtime_root(app_dir, data_dir)))

    check_free_space(app_dir, args.min_free_mb)
    stamp = dt.datetime.now(dt.timezone.utc).strftime('%Y%m%dT%H%M%SZ')
    receipt = {
        'action': 'deploy',
        'stamp': stamp,
        'scope': args.scope,
        'verifiedAssets': len(verified_sums),
        'napcatUntouched': napcat_before is not None,
    }

    prepare_web = bool(stage) or args.regular_cd
    defer_web = prepare_web and args.scope == 'all'
    temporary = TemporaryResources()
    web_backup_dir: Path | None = None
    def publish_web():
        nonlocal web_backup_dir
        web_result = deploy_web_stage(
            web_tar,
            bundle_dir,
            app_dir,
            web_dir,
            stamp,
            site_host,
            Path(args.caddyfile),
            args.caddy_url,
            public_safe,
            snapshot_prepared=prepare_web,
            temporary=temporary,
        )
        web_backup_dir = Path(str(web_result['rollbackDir'])) / 'web'
        receipt['web'] = web_result

    try:
        if args.scope in ('all', 'web') and web_tar is not None:
            if prepare_web:
                backup = app_dir / f'rollback-web-{stamp}'
                backup.mkdir(mode=0o700)
                point.tree_hash(web_dir)
                shutil.copytree(web_dir, backup / 'web')
                if args.regular_cd and args.scope == 'web':
                    point.bind_web_backup(app_dir, data_dir, web_dir, stamp, target._asdict())
            if not defer_web:
                publish_web()

        if args.scope in ('all', 'backend') and app_tar is not None and dockerfile_src is not None:
            try:
                backend_result = deploy_backend_stage(target, app_tar, dockerfile_src, app_dir, data_dir, stamp,
                                                      napcat_before, args.health_url, args.expected_version.strip(),
                                                      args.timeout_sec, args.allow_unready, stage, web_dir if defer_web else None,
                                                      publish_web if defer_web else None, migrate_root_owner=args.migrate_root_owner,
                                                      regular_cd=args.regular_cd, temporary=temporary)
            except Exception:
                if not defer_web and web_backup_dir and web_backup_dir.is_dir():
                    restore_web_backup(web_backup_dir, web_dir)
                raise
            receipt['backend'] = backend_result

        if container_identity(target.napcat) != napcat_before:
            raise RuntimeError('Protected container identity changed after deployment')
        # A killed cleanup must leave a complete, verified receipt without claiming maintenance succeeded.
        for section in ('backend', 'web'):
            if section in receipt:
                receipt[section]['rollbackCleanup'] = 'pending'
        save_receipt(args.receipt_out, receipt, public_safe=True)
    finally:
        temporary.release(receipt)

    if 'backend' in receipt:
        backend_result['rollbackCleanup'] = rollback_cleanup(app_dir, 'rollback-release-', stamp, args.keep_rollbacks)
        if backend_result['rollbackCleanup'] in ('ok', 'disabled'):
            backend_result.update(prunedImageTags=[], imageCleanup='ok')
            status = cleanup_status(
                prune_old_image_tags, app_dir, 2, args.keep_rollbacks,
                {f'{target.repository}:candidate-{stamp}', f'{target.repository}:prev-release-{stamp}'}, target.repository,
                backend_result,
            )
            if status != 'ok':
                backend_result['imageCleanup'] = 'images_' + status
    if web_backup_dir:
        receipt['web']['rollbackCleanup'] = rollback_cleanup(app_dir, 'rollback-web-', stamp, args.keep_rollbacks)

    out_json = save_receipt(args.receipt_out, receipt, public_safe)
    log_step(out_json, site_host, public_safe)
    return 0


if __name__ == '__main__':
    try:
        raise SystemExit(main())
    except Exception as exc:
        if '--public-log-safe' not in sys.argv:
            raise
        # Docker and filesystem exceptions can contain operator-supplied private paths, tags or credentials.
        print(f'Deployment failed ({type(exc).__name__}); inspect details privately on the target.', file=sys.stderr)
        raise SystemExit(1) from None
