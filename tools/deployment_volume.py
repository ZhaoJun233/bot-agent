"""Ownership boundary for the stopped application bind mount. Paths are relative to that mount."""
import os
from pathlib import Path
import stat
import subprocess
import sys
import tempfile


APP_ID = (10001, 10001)
DB_SUFFIXES = ('', '-wal', '-shm', '-journal')


def plain(path):
    info = path.lstat()
    if stat.S_ISLNK(info.st_mode) or getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise ValueError('Linked deployment input')
    if not (stat.S_ISREG(info.st_mode) or stat.S_ISDIR(info.st_mode)):
        raise ValueError('Unsupported deployment input')


def owner(path, require_app=False, *, allow_root=False):
    if os.name != 'posix':
        return None
    info = path.stat()
    identity = (info.st_uid, info.st_gid)
    if require_app and identity != APP_ID and not (allow_root and identity == (0, 0)):
        raise ValueError('Runtime volume requires UID 10001 and GID 10001 or an explicitly authorized root owner')
    return list(identity)


def metadata(path, *, runtime=False, allow_root=False):
    plain(path)
    info = path.stat()
    if runtime and stat.S_ISREG(info.st_mode) and info.st_nlink != 1:
        raise ValueError('Multiply linked runtime file')
    identity = owner(path, runtime, allow_root=allow_root)
    return [*identity, stat.S_IMODE(info.st_mode)] if identity is not None else None


def validate_metadata(info, *, runtime=False):
    if os.name != 'posix' and info is None:
        return
    if (os.name != 'posix' or not isinstance(info, list) or len(info) != 3
            or any(type(n) is not int or n < 0 for n in info) or info[2] > 0o7777
            or (runtime and tuple(info[:2]) not in (APP_ID, (0, 0)))):
        raise ValueError('Invalid POSIX recovery metadata')


def set_metadata(path, info):
    validate_metadata(info)
    if info is not None:
        if owner(path) != info[:2]:
            os.chown(path, *info[:2])
        if stat.S_IMODE(path.stat().st_mode) != info[2]:
            os.chmod(path, info[2])
        if metadata(path) != info:
            raise OSError('Runtime ownership or mode verification failed')


def checked_path(root, name):
    root_resolved = root.resolve()
    path = root / name
    if path.resolve() != root_resolved / name or not path.resolve().is_relative_to(root_resolved):
        raise ValueError('Linked or escaping runtime layout')
    plain(path)
    # 拒绝跨设备嵌套子挂载点，保证属主迁移与回滚严格限定在同一挂载卷内。
    if path.lstat().st_dev != root_resolved.lstat().st_dev:
        raise ValueError('Cross-device runtime layout')
    return path


def external_paths(db_name):
    data = Path(db_name).parent
    return {'.', data.as_posix(), 'logs', 'logs/botagent.log', (data / 'logs').as_posix(),
            (data / 'logs/botagent.log').as_posix()}


def inventory(root, db, plugins, *, allow_root):
    db_name = db.relative_to(root).as_posix()
    if db.parent != plugins.parent or db_name not in ('botagent.db', 'data/botagent.db') or plugins.name != 'plugins':
        raise ValueError('Database and plugins must share the active data directory')
    names = {db_name, plugins.relative_to(root).as_posix()}
    if not checked_path(root, plugins.relative_to(root)).is_dir():
        raise ValueError('Missing plugin directory')
    for name in external_paths(db_name) | {db_name + suffix for suffix in DB_SUFFIXES}:
        if os.path.lexists(root / name):
            names.add(name)
    for path in plugins.rglob('*'):
        names.add(path.relative_to(root).as_posix())
    result = {}
    for name in sorted(names):
        path = checked_path(root, name)
        if name in external_paths(db_name) and path.is_file() != name.endswith('/botagent.log'):
            raise ValueError('Unexpected runtime log or data directory type')
        if name.startswith(db_name) and not path.is_file():
            raise ValueError('Invalid SQLite file type')
        result[name] = metadata(path, runtime=True, allow_root=allow_root)
    return result


def adopt_external(root, paths, db_name):
    for name in sorted(external_paths(db_name) | {db_name + suffix for suffix in DB_SUFFIXES}):
        if name not in paths:
            continue
        path = checked_path(root, name)
        original = paths[name]
        if metadata(path, runtime=True, allow_root=True) != original:
            raise ValueError('Runtime metadata changed after cold snapshot')
        if original is not None:
            mode = 0o700 if path.is_dir() else 0o600
            set_metadata(path, [*APP_ID, mode])


def _probe(plugins, files):
    if (os.geteuid(), os.getegid(), os.getgroups()) != (*APP_ID, []):
        raise RuntimeError('Unexpected probe identity')
    for name in files:
        os.close(os.open(name, os.O_RDWR))
    for directory in {plugins, os.path.dirname(files[0]) or '.'}:
        if not os.access(directory, os.R_OK | os.W_OK | os.X_OK):
            raise OSError('Runtime directory is inaccessible')
        with tempfile.TemporaryFile(dir=directory) as stream:
            stream.write(b'x')
            stream.seek(0)
            if stream.read() != b'x':
                raise OSError('Runtime write probe failed')


def verify_access(root, db_name, plugins_name, paths):
    if os.name != 'posix':
        return
    # stdin and cwd are inherited handles. The deployment script and bind mount can both have private host ancestors.
    identity = {} if (os.geteuid(), os.getegid(), os.getgroups()) == (*APP_ID, []) else dict(user=10001, group=10001, extra_groups=[])
    files = [db_name + suffix for suffix in DB_SUFFIXES if db_name + suffix in paths]
    with Path(__file__).open('rb') as script:
        subprocess.run([sys.executable, '-I', '-', plugins_name, *files], stdin=script, cwd=root, check=True, **identity)


if __name__ == '__main__':
    _probe(sys.argv[1], sys.argv[2:])
