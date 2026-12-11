"""Filesystem side of a stopped-writer deployment; no Docker or network access."""
import contextlib
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import stat
import tarfile
import tempfile


APP_FILES = ('docker-compose.yml', '.env', 'Dockerfile.app', 'app.tar.gz')
OFFICIAL = {'preset.feature.' + name for name in ('digest', 'documents', 'knowledge', 'music', 'personal-todo', 'poke',
            'profiles', 'scheduler', 'stickers', 'token-quota', 'vibes', 'voice', 'websearch')}


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def vacuum_sqlite_snapshot(db_path, snapshot_path):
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
    if any(Path(str(db_path) + s).is_file() for s in suffixes):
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


def plain(path):
    if path.is_symlink() or (hasattr(path, 'is_junction') and path.is_junction()):
        raise ValueError('Linked deployment input')
    mode = path.stat().st_mode
    if not (stat.S_ISREG(mode) or stat.S_ISDIR(mode)):
        raise ValueError('Unsupported deployment input')


def tree_hash(root):
    plain(root)
    entries = []
    for file in sorted(root.rglob('*')):
        plain(file)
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


def owner(path, require_app=False):
    if os.name != 'posix':
        return None
    info = path.stat()
    if require_app and info.st_uid != 10001:
        raise ValueError('Runtime volume owner must be UID 10001')
    return [info.st_uid, info.st_gid]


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


def extract_plugins(archive, destination):
    with tarfile.open(archive, 'r') as tar:
        for entry in tar:
            if not (entry.isdir() or entry.isreg()) or not (destination / entry.name).resolve().is_relative_to(destination.resolve()):
                raise ValueError('Invalid plugin archive member')
            tar.extract(entry, destination, filter='data')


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


def read_record(directory, topology, image):
    record = json.loads((directory / 'deployment-target.json').read_text(encoding='utf-8'))
    if record.get('topology') != topology:
        raise ValueError('Rollback point belongs to a different deployment topology')
    if (record.get('format') != 2 or record['image'] != image or record['stamp'] != directory.name.removeprefix('rollback-release-')
            or record['files'] != file_set(directory) or not record['files']['docker-compose.yml']
            or record['pluginsTar'] != digest(directory / 'plugins-before.tar')
            or (record['database'] is not None and record['database']['sha256'] != digest(directory / 'botagent.db'))):
        raise ValueError('Incomplete or altered rollback set')
    if record['web'] is not None and tree_hash(directory.parent / ('rollback-web-' + record['stamp']) / 'web') != record['web']:
        raise ValueError('Web rollback point mismatch')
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


def restore_files(directory, app, runtime, record, web_dir=None):
    with Exchange() as change:
        for name in APP_FILES:
            src = directory / name
            change.prepare(app / name, (lambda p, s=src: copy_file(s, p)) if record['files'][name] else None)
        plugins = runtime_path(runtime, record['pluginsPath'], ('plugins', 'data/plugins'))
        def unpack(path):
            path.mkdir()
            extract_plugins(directory / 'plugins-before.tar', path)
            permissions(path, record['pluginOwner'])
            if tree_hash(path) != record['pluginsTree']:
                raise ValueError('Restored plugin tree differs from snapshot')
        change.prepare(plugins, unpack if record['pluginsExisted'] else None)
        db = record['database']
        target = runtime_path(runtime, record['databasePath'], ('botagent.db', 'data/botagent.db'))
        def restore_db(path):
            copy_file(directory / 'botagent.db', path)
            permissions(path, db['owner'])
            if db_state(path, record['transition']) != (db['version'], db['switches']):
                raise ValueError('Restored database generation or switches differ')
        for suffix in ('-wal', '-shm', '-journal'):
            change.prepare(Path(str(target) + suffix))
        change.prepare(target, restore_db if db else None)
        if web_dir is not None:
            if record['web'] is None:
                raise ValueError('Missing bound web rollback point')
            change.prepare(web_dir, lambda p: shutil.copytree(directory.parent / ('rollback-web-' + record['stamp']) / 'web', p))
        change.install()
