"""Filesystem side of a stopped-writer deployment; no Docker or network access."""
import contextlib
import hashlib
import json
import os
from pathlib import Path, PurePosixPath, PureWindowsPath
import re
import shutil
import sqlite3
import stat
import tarfile
import tempfile

import deployment_volume as volume
from deployment_volume import DB_SUFFIXES, metadata, owner, plain, set_metadata


APP_FILES = ('docker-compose.yml', '.env', 'Dockerfile.app', 'app.tar.gz')
OFFICIAL = {'preset.feature.' + name for name in ('digest', 'documents', 'knowledge', 'music', 'personal-todo', 'poke',
            'profiles', 'scheduler', 'stickers', 'token-quota', 'vibes', 'voice', 'websearch')}
# 宿主内置的 9 枚 system.* 系统包；启动时由 HostDistributionSync 覆盖刷新。
BUILTIN_SYSTEM = frozenset({
    'system.agent', 'system.conversation', 'system.health-reporting', 'system.mcp-tools',
    'system.model-services', 'system.platform-feishu', 'system.platform-local',
    'system.platform-qq-official', 'system.platform-qq-private',
})
# 宿主运行期在插件根目录创建的临时解压影子目录（PluginPackageService.cs），优雅停机时自动清理。
RUNTIME_SHADOW_RE = re.compile(r'\.runtime-[0-9a-f]{32}')


def digest(path):
    checksum = hashlib.sha256()
    with path.open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            checksum.update(block)
    return checksum.hexdigest()


def vacuum_sqlite_snapshot(db_path, snapshot_path, *, isolate=False):
    suffixes = ('-wal', '-shm', '-journal')
    def isolated():
        snapshot_path.unlink(missing_ok=True)
        # WAL/journal recovery writes only to a private disk-backed copy of the stopped database.
        with tempfile.TemporaryDirectory(prefix='botagent-sqlite-snap-', dir=snapshot_path.parent) as tmp:
            copy = Path(tmp) / db_path.name
            for suffix in ('', *suffixes):
                src = Path(str(db_path) + suffix)
                if src.is_file(): copy_file(src, Path(str(copy) + suffix))
            with contextlib.closing(sqlite3.connect(copy)) as db:
                db.execute('PRAGMA wal_checkpoint(TRUNCATE)')
                db.execute('VACUUM INTO ?', (str(snapshot_path),))
    if isolate or any(Path(str(db_path) + s).is_file() for s in suffixes):
        isolated()
    else:
        snapshot_path.unlink(missing_ok=True)
        try:
            with contextlib.closing(sqlite3.connect(db_path.resolve().as_uri() + '?mode=ro', uri=True)) as db:
                db.execute('VACUUM INTO ?', (str(snapshot_path),))
        except sqlite3.OperationalError:
            isolated()
    os.chmod(snapshot_path, 0o600)
    with contextlib.closing(sqlite3.connect(snapshot_path)) as db:
        if db.execute('PRAGMA integrity_check').fetchone() != ('ok',):
            raise RuntimeError('SQLite snapshot failed integrity verification')
        return db.execute('PRAGMA user_version').fetchone()[0]


def archive_plugins_dir(plugins_dir, tar_path):
    count = 0
    with tarfile.open(tar_path, 'w') as tar:
        if plugins_dir.is_dir():
            for path in sorted(plugins_dir.rglob('*')):
                plain(path)
                tar.add(path, arcname=path.relative_to(plugins_dir).as_posix(), recursive=False)
                count += path.name in ('manifest.json', 'installed.json')
    os.chmod(tar_path, 0o600)
    return count


def log_offsets(root):
    result = {}
    for path in (root / 'logs/botagent.log', root / 'data/logs/botagent.log'):
        if path.is_file():
            st = path.stat()
            result[path] = (st.st_dev, st.st_ino, st.st_size, st.st_mtime_ns)
        else:
            result[path] = None
    return result


def deployment_log_result(offsets, disabled):
    if disabled:
        return {'logStatus': 'disabled', 'newErrorLines': None}
    counts = []
    for path, old in offsets.items():
        if not path.is_file():
            continue
        st = path.stat()
        if old == (st.st_dev, st.st_ino, st.st_size, st.st_mtime_ns) or not st.st_size:
            continue
        offset = old[2] if old and old[:2] == (st.st_dev, st.st_ino) and st.st_size > old[2] else 0
        with path.open('rb') as stream:
            stream.seek(offset)
            counts.append(sum(bool(re.search(rb'ERROR|Exception|Unhandled|Traceback', line)) for line in stream))
    if not counts:
        raise RuntimeError('No active log projection observed after startup')
    return {'logStatus': 'observed', 'newErrorLines': sum(counts)}


def _is_runtime_shadow_dir(root, path):
    top = path.relative_to(root).parts[0]
    if not RUNTIME_SHADOW_RE.fullmatch(top):
        return False
    shadow = root / top
    plain(shadow)
    return shadow.is_dir()


def tree_hash(root, *, ignore_runtime_shadows=False):
    plain(root)
    entries = []
    for file in sorted(root.rglob('*')):
        plain(file)
        if ignore_runtime_shadows and _is_runtime_shadow_dir(root, file):
            continue
        entries.append([file.relative_to(root).as_posix(), digest(file) if file.is_file() else None])
    return hashlib.sha256(json.dumps(entries, ensure_ascii=True).encode()).hexdigest()


def file_set(root):
    for name in APP_FILES:
        path = root / name
        if path.exists() or path.is_symlink():
            plain(path)
            if not path.is_file():
                raise ValueError('Application input is not a regular file')
    return {name: digest(root / name) if (root / name).is_file() else None for name in APP_FILES}


def model_digest(model):
    return hashlib.sha256(json.dumps(model, sort_keys=True, separators=(',', ':')).encode('utf-8')).hexdigest()


def db_state(path, switches=False):
    plain(path)
    with contextlib.closing(sqlite3.connect(path.resolve().as_uri() + '?mode=ro', uri=True)) as db:
        version = db.execute('PRAGMA user_version').fetchone()[0]
        if not switches:
            return version, None
        row = db.execute('SELECT value FROM meta WHERE key=?', ('plugins_state',)).fetchone()
        values = json.loads(row[0]) if row else {}
        if not isinstance(values, dict) or any(type(v) is not bool for v in values.values()):
            raise ValueError('Invalid plugin switch state')
        return version, hashlib.sha256(json.dumps(values, sort_keys=True).encode()).hexdigest()


def credential_counts(path):
    with contextlib.closing(sqlite3.connect(path.resolve().as_uri() + '?mode=ro', uri=True)) as db:
        return list(db.execute('SELECT count(*), count(CASE WHEN secret_key_ref GLOB ? THEN 1 END), '
                               'count(CASE WHEN secret_key_ref=? THEN 1 END), count(CASE WHEN secret_key_ref=? THEN 1 END) '
                               'FROM model_providers', ('secret:*', 'env:QQCHAT_API_KEY', 'env:BOTAGENT_API_KEY')).fetchone())


def official_state(root, version=None, *, staged=False):
    ids = {p.name for p in root.iterdir() if p.name.startswith('preset.feature.') or staged}
    if ids != OFFICIAL:
        raise ValueError('Expected all thirteen official packages')
    result = {}
    for plugin in sorted(ids):
        folder = root / plugin
        plain(folder)
        metadata = folder / 'installed.json'
        plain(metadata)
        doc = json.loads(metadata.read_text(encoding='utf-8-sig'))
        execution = {k.lower(): v for k, v in doc.get('execution', doc).items()}
        active = {k.lower(): v for k, v in (execution.get('active') or {}).items()}
        ver, sha = active.get('version', ''), active.get('sha256', '').lower()
        if (execution.get('id') != plugin or active.get('id') != plugin or execution.get('pending')
                or execution.get('pendinguninstall') or not re.fullmatch(r'\d+\.\d+\.\d+', ver)
                or (version and ver != version) or (not version and not ver.startswith('2.'))
                or not re.fullmatch('[0-9a-f]{64}', sha)):
            raise ValueError('Unexpected active or pending plugin generation')
        if staged and (execution.get('previous') or active.get('minimumhostversion') != version):
            raise ValueError('Candidate must contain only an active, host-compatible release')
        rel = f'releases/{ver}-{sha}.zip'
        archive = folder / rel
        plain(archive.parent)
        plain(archive)
        if digest(archive) != sha:
            raise ValueError('Plugin archive digest mismatch')
        result[plugin] = (rel, digest(metadata))
    return result


def permissions(path, identity):
    if identity is None:
        if os.name == 'posix':
            raise ValueError('Missing runtime ownership')
        return
    if os.name != 'posix':
        raise ValueError('POSIX recovery point requires POSIX filesystem')
    for p in [path, *(path.rglob('*') if path.is_dir() else ())]:
        plain(p)
        if owner(p) != identity:
            os.chown(p, *identity)
        os.chmod(p, 0o700 if p.is_dir() else (0o600 | (stat.S_IMODE(p.stat().st_mode) & 0o100)))


def extract_files(archive, destination):
    with tarfile.open(archive, 'r:*') as tar:
        for entry in tar:
            name = PurePosixPath(entry.name)
            if (not (entry.isdir() or entry.isreg()) or '..' in name.parts or name.is_absolute()
                    or '\\' in entry.name or PureWindowsPath(entry.name).drive):
                raise ValueError('Invalid deployment archive member')
            target = destination / name
            if entry.isdir():
                target.mkdir(mode=0o700, parents=True, exist_ok=True)
            else:
                target.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
                with tar.extractfile(entry) as source, target.open('xb') as dest:
                    shutil.copyfileobj(source, dest)
                os.chmod(target, 0o600 | (entry.mode & 0o100))


class Exchange:
    """Prepare beside each destination; undo earlier exchanges if a later rename fails."""

    def __init__(self):
        self.stack = contextlib.ExitStack()
        self.entries = []

    def prepare(self, dest, fill=None):
        if dest.is_symlink():
            raise ValueError('Refusing linked deployment destination')
        tmp = Path(self.stack.enter_context(tempfile.TemporaryDirectory(prefix='.botagent-exchange-', dir=dest.parent)))
        new = tmp / 'next'
        if fill:
            fill(new)
        self.entries.append((dest, new if fill else None, tmp / 'before'))

    def install(self):
        with contextlib.ExitStack() as undo:
            for dest, new, before in self.entries:
                if dest.exists():
                    os.replace(dest, before)
                    undo.callback(os.replace, before, dest)
                if new:
                    os.replace(new, dest)
                    undo.callback(os.replace, dest, new)
            undo.pop_all()

    def __enter__(self):
        return self

    def __exit__(self, *args):
        self.stack.close()


REGULAR_SCHEMA = 20


def regular_paths(runtime):
    # The host always appends data/ to its runtime root. Never infer a different root from existing files.
    if any(os.path.lexists(runtime / name) for name in ('botagent.db', 'plugins')):
        raise ValueError('Unexpected flat runtime data')
    db = volume.checked_path(runtime, 'data/botagent.db')
    plugins = volume.checked_path(runtime, 'data/plugins')
    if not db.is_file() or not plugins.is_dir() or db_state(db)[0] != REGULAR_SCHEMA:
        raise ValueError('Regular CD requires the current database and plugin layout')
    return db, plugins, '/data/data/plugins'


def require_host_version(version):
    if not isinstance(version, str) or not re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9]+(?:[.-][A-Za-z0-9]+)*)?', version):
        raise ValueError('Missing or invalid previous host version')
    return version


def check_regular_layout(app, runtime, web, service, mounts):
    for path in (app, runtime, web):
        if not path.is_absolute() or not path.is_dir() or path.resolve() != path or path == path.parent:
            raise ValueError('Invalid regular deployment path')
    if (app.is_relative_to(runtime) or web.is_relative_to(app) or app.is_relative_to(web)
            or web.is_relative_to(runtime) or runtime.is_relative_to(web)):
        raise ValueError('Overlapping deployment paths')
    if (service.get('environment', {}).get('BOTAGENT_DATA_DIR', '/data') != '/data'
            or any(os.path.lexists(runtime / path) for path in ('qqchat.db', 'data/qqchat.db'))):
        raise ValueError('Unsupported regular runtime layout')
    for rows, key in ((service.get('volumes', []), 'target'), (mounts, 'Destination')):
        bindings = [row for row in rows if row[key] == '/data' or row[key].startswith('/data/')]
        if len(bindings) != 1 or bindings[0][key] != '/data':
            raise ValueError('Ambiguous runtime mount')
        mount = bindings[0]
        if key == 'target':
            valid = mount['type'] == 'bind' and not mount.get('read_only') and Path(mount['source']) == runtime
        else:
            valid = mount['Type'] == 'bind' and mount['RW'] is True and Path(mount['Source']) == runtime
        if not valid:
            raise ValueError('Runtime bind mount mismatch')


def web_binding(app, runtime, web, stamp, topology):
    backup = app / ('rollback-web-' + stamp) / 'web'
    return dict(stamp=stamp, topology=topology, runtime=str(runtime), webRoot=str(web), web=tree_hash(backup))


def bind_web_backup(app, runtime, web, stamp, topology):
    path = app / ('rollback-web-' + stamp) / 'web-target.json'
    with path.open('x', encoding='utf-8') as stream:
        json.dump(web_binding(app, runtime, web, stamp, topology), stream)


def check_regular_recovery(app, runtime, web, stamp, scope, topology, record):
    regular_paths(runtime)
    if record is None:
        path = app / ('rollback-web-' + stamp) / 'web-target.json'
        if scope != 'web' or not path.is_file() or path.is_symlink() or (
                json.loads(path.read_text(encoding='utf-8')) != web_binding(app, runtime, web, stamp, topology)):
            raise ValueError('Unbound web rollback point')
        return
    if (record['format'] != 2 or record['transition'] is not False or record.get('runtime') != str(runtime)
            or record['topology'] != topology or record['stamp'] != stamp
            or (scope != 'backend' and (not record['web'] or record.get('webRoot') != str(web)))):
        raise ValueError('Incompatible regular rollback point')
    require_host_version(record.get('oldVersion'))
    snapshot = app / ('rollback-release-' + stamp) / 'botagent.db'
    if (record['databasePath'] != 'data/botagent.db' or record['pluginsPath'] != 'data/plugins'
            or not record.get('pluginsExisted') or record['database'] is None
            or record['database']['version'] != REGULAR_SCHEMA or db_state(snapshot)[0] != REGULAR_SCHEMA):
        raise ValueError('Incompatible regular rollback layout')


def read_record(directory, topology, image):
    record = json.loads((directory / 'deployment-target.json').read_text(encoding='utf-8'))
    if record.get('topology') != topology:
        raise ValueError('Rollback point belongs to a different deployment topology')
    if (record.get('format') not in (2, 3) or record['image'] != image or record['stamp'] != directory.name.removeprefix('rollback-release-')
            or record['files'] != file_set(directory) or not record['files']['docker-compose.yml']
            or record['pluginsTar'] != digest(directory / 'plugins-before.tar')
            or (record['database'] is not None and record['database']['sha256'] != digest(directory / 'botagent.db'))):
        raise ValueError('Incomplete or altered rollback set')
    if record['web'] is not None and tree_hash(directory.parent / ('rollback-web-' + record['stamp']) / 'web') != record['web']:
        raise ValueError('Web rollback point mismatch')
    if record['format'] == 3:
        record['volume'] = read_volume(directory, record)
    elif (directory / 'volume.json').exists() or (directory / 'sqlite-before').exists() or 'volumeSha256' in record:
        raise ValueError('Incomplete transition recovery metadata')
    return record


def runtime_path(root, relative, choices):
    if relative not in choices:
        raise ValueError('Unexpected runtime layout')
    path = root / relative
    if path.resolve() != root.resolve() / relative:
        raise ValueError('Linked runtime layout')
    return path


def copy_file(source, path, mode=0o600):
    shutil.copyfile(source, path)
    os.chmod(path, mode)


def save_volume(directory, app, db, paths):
    raw = directory / 'sqlite-before'
    raw.mkdir(mode=0o700)
    files = {}
    for suffix in DB_SUFFIXES:
        source = db.with_name(db.name + suffix)
        if source.is_file():
            dest = raw / source.name
            copy_file(source, dest)
            files[source.name] = digest(dest)
            if files[source.name] != digest(source):
                raise ValueError('Cold database files changed during capture')
    config = {name: metadata(app / name) for name in APP_FILES if (app / name).is_file()}
    path = directory / 'volume.json'
    path.write_text(json.dumps(dict(paths=paths, sqlite=files, config=config), sort_keys=True), encoding='utf-8')
    os.chmod(path, 0o600)
    return digest(path)


def read_volume(directory, record):
    path = directory / 'volume.json'
    plain(path)
    if not record['transition'] or digest(path) != record['volumeSha256']:
        raise ValueError('Altered runtime ownership manifest')
    result = json.loads(path.read_text(encoding='utf-8'))
    db, plugins = record['databasePath'], record['pluginsPath']
    if db not in ('botagent.db', 'data/botagent.db') or Path(db).with_name('plugins').as_posix() != plugins:
        raise ValueError('Invalid recovery volume layout')
    raw = directory / 'sqlite-before'
    plain(raw)
    files = result['sqlite']
    if ('botagent.db' not in files or not set(files) <= {'botagent.db' + s for s in DB_SUFFIXES}
            or set(files) != {p.name for p in raw.iterdir()}):
        raise ValueError('Incomplete cold database file set')
    for name, sha in files.items():
        plain(raw / name)
        if digest(raw / name) != sha:
            raise ValueError('Altered cold database bytes')
    expected = {'.', Path(db).parent.as_posix(), plugins} | {(Path(db).parent / n).as_posix() for n in files}
    with tarfile.open(directory / 'plugins-before.tar', 'r') as tar:
        expected.update(plugins + '/' + entry.name for entry in tar)
    paths = result['paths']
    if not expected <= set(paths) <= expected | volume.external_paths(db):
        raise ValueError('Incomplete runtime ownership paths')
    for info in paths.values():
        volume.validate_metadata(info, runtime=True)
    if set(result['config']) != {name for name, sha in record['files'].items() if sha}:
        raise ValueError('Incomplete configuration metadata')
    for info in result['config'].values():
        volume.validate_metadata(info)
    return result


def restore_files(directory, app, runtime, record, web_dir=None):
    saved = record.get('volume') or (read_volume(directory, record) if record['format'] == 3 else None)
    with Exchange() as change, contextlib.ExitStack() as undo_metadata:
        for name in APP_FILES:
            def restore_app(path, name=name):
                copy_file(directory / name, path)
                if saved:
                    set_metadata(path, saved['config'][name])
            change.prepare(app / name, restore_app if record['files'][name] else None)
        plugins = runtime_path(runtime, record['pluginsPath'], ('plugins', 'data/plugins'))
        def unpack(path):
            path.mkdir()
            extract_files(directory / 'plugins-before.tar', path)
            if tree_hash(path) != record['pluginsTree']:
                raise ValueError('Restored plugin tree differs from snapshot')
            if saved:
                for item in [*sorted(path.rglob('*'), reverse=True), path]:
                    key = (Path(record['pluginsPath']) / item.relative_to(path)).as_posix()
                    set_metadata(item, saved['paths'][key])
            else:
                permissions(path, record['pluginOwner'])
        change.prepare(plugins, unpack if record['pluginsExisted'] else None)
        db = record['database']
        target = runtime_path(runtime, record['databasePath'], ('botagent.db', 'data/botagent.db'))
        def restore_db(path):
            copy_file(directory / 'botagent.db', path)
            permissions(path, db['owner'])
            if db_state(path, record['transition']) != (db['version'], db['switches']):
                raise ValueError('Restored database generation or switches differ')
        for suffix in DB_SUFFIXES:
            dst = target.with_name(target.name + suffix)
            if saved:
                def restore_exact(p, name=dst.name, key=record['databasePath'] + suffix):
                    copy_file(directory / 'sqlite-before' / name, p)
                    if digest(p) != saved['sqlite'][name]:
                        raise ValueError('Restored SQLite bytes differ')
                    set_metadata(p, saved['paths'][key])
                change.prepare(dst, restore_exact if dst.name in saved['sqlite'] else None)
            else:
                change.prepare(dst, restore_db if db and not suffix else None)
        if web_dir is not None:
            if record['web'] is None:
                raise ValueError('Missing bound web rollback point')
            change.prepare(web_dir, lambda p: shutil.copytree(directory.parent / ('rollback-web-' + record['stamp']) / 'web', p))
        if saved:
            for name in sorted(volume.external_paths(record['databasePath']) & saved['paths'].keys()):
                # 候选运行期可能轮转删除既有 botagent.log，回滚时缺失则跳过；若为悬空符号链接仍由 lexists 拦入 checked_path。
                if name.endswith('/botagent.log') and not os.path.lexists(runtime / name):
                    continue
                path = volume.checked_path(runtime, name)
                undo_metadata.callback(set_metadata, path, metadata(path, runtime=True, allow_root=True))
                set_metadata(path, saved['paths'][name])
        change.install()
        undo_metadata.pop_all()
