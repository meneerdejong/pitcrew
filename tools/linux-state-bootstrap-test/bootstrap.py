"""Synthetic XDG bootstrap experiment; NEVER use for real state or installation."""
import ctypes
import errno
import os
import platform
import re
import stat
import uuid

_LIBC = ctypes.CDLL(None, use_errno=True)
_LIBC.syscall.restype = ctypes.c_long
_RENAME = _LIBC.renameat2
_RENAME.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
_RENAME.restype = ctypes.c_int
_OPENAT2 = 437
_DIR = os.O_RDONLY | os.O_DIRECTORY | os.O_CLOEXEC
_RESOLVE = 0x01 | 0x02 | 0x04 | 0x08  # NO_XDEV, NO_MAGICLINKS, NO_SYMLINKS, BENEATH
_ID = re.compile(r'^[a-f0-9]{32}$')

class OpenHow(ctypes.Structure):
    _fields_ = [('flags', ctypes.c_uint64), ('mode', ctypes.c_uint64), ('resolve', ctypes.c_uint64)]

class Uncertain(OSError):
    """A stage may remain or publication may have occurred; do not delete blindly."""
    def __init__(self, message, pending, candidate):
        super().__init__(message + ': ' + pending)
        self.pending = pending
        self.candidate = candidate

class AlreadyInitialized(FileExistsError):
    """An existing final was preserved; the named private stage may remain."""
    def __init__(self, pending):
        super().__init__('fixture identity already exists; stage may remain: ' + pending)
        self.pending = pending


def _check_dir(fd):
    s = os.fstat(fd)
    if not stat.S_ISDIR(s.st_mode) or s.st_uid != os.geteuid() or stat.S_IMODE(s.st_mode) != 0o700:
        raise PermissionError('fixture requires an owned 0700 directory')


def _openat2(parent, name, flags):
    if platform.machine() != 'x86_64':
        raise OSError(errno.ENOSYS, 'fixture only implements x86_64 openat2')
    how = OpenHow(flags, 0, _RESOLVE)
    result = _LIBC.syscall(_OPENAT2, parent, os.fsencode(name), ctypes.byref(how), ctypes.sizeof(how))
    if result < 0:
        number = ctypes.get_errno()
        raise OSError(number, os.strerror(number), name)
    return result


def _components(path):
    if not isinstance(path, str) or not path.startswith('/') or '\0' in path:
        raise ValueError('absolute synthetic path required')
    parts = path[1:].split('/')
    if not parts or any(p in ('', '.', '..') for p in parts):
        raise ValueError('invalid synthetic path component')
    return parts


def selected_state(xdg, home):
    # XDG relative/empty values are ignored, not interpreted as host paths.
    if xdg and xdg.startswith('/'):
        _components(xdg)
        return xdg
    _components(home)
    return home + '/.local/state'


def _base(rootfd, path, before_open=None, opener=_openat2):
    _check_dir(rootfd)
    fd = os.dup(rootfd)
    try:
        for index, part in enumerate(_components(path)):
            if before_open is not None:
                before_open(index, fd, part)
            nextfd = opener(fd, part, _DIR)
            os.close(fd)
            fd = nextfd
            _check_dir(fd)
        return fd
    except BaseException:
        os.close(fd)
        raise


def _read_identity(basefd, expected):
    directory = _openat2(basefd, 'pitcrew-fixture', _DIR)
    try:
        _check_dir(directory)
        marker = _openat2(directory, 'identity', os.O_RDONLY | os.O_CLOEXEC | os.O_NONBLOCK)
        try:
            s = os.fstat(marker)
            if not stat.S_ISREG(s.st_mode) or s.st_uid != os.geteuid() or stat.S_IMODE(s.st_mode) != 0o600 or s.st_nlink != 1:
                raise PermissionError('invalid identity marker')
            data = os.read(marker, 64)
            if data != expected.encode('ascii'):
                raise PermissionError('identity mismatch')
        finally:
            os.close(marker)
    finally:
        os.close(directory)


def bootstrap(rootfd, xdg, home, *, first_setup, expected_identity=None,
              before_open=None, opener=_openat2, after_rename=None):
    """All paths are virtual under rootfd; rootfd MUST be a disposable private fixture.

    first_setup is an independent caller decision; an existing installation passes its
    independently retained identity. No fallback, cleanup, or recovery is attempted.
    """
    if type(first_setup) is not bool:
        raise ValueError('first_setup must be an explicit boolean')
    if first_setup:
        if expected_identity is not None:
            raise ValueError('first setup cannot have an existing identity')
    elif not isinstance(expected_identity, str) or not _ID.fullmatch(expected_identity):
        raise ValueError('independent previous identity required')
    base = _base(rootfd, selected_state(xdg, home), before_open, opener)
    try:
        if not first_setup:
            _read_identity(base, expected_identity)
            return expected_identity
        identity = uuid.uuid4().hex
        pending = 'pending-' + uuid.uuid4().hex
        try:
            os.mkdir(pending, 0o700, dir_fd=base)
            stage = _openat2(base, pending, _DIR)
            try:
                _check_dir(stage)
                marker = os.open('identity', os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600, dir_fd=stage)
                try:
                    s = os.fstat(marker)
                    if not stat.S_ISREG(s.st_mode) or s.st_uid != os.geteuid() or stat.S_IMODE(s.st_mode) != 0o600 or s.st_nlink != 1:
                        raise PermissionError('invalid new marker')
                    data = identity.encode('ascii')
                    if os.write(marker, data) != len(data):
                        raise OSError('short marker write')
                    os.fsync(marker)
                finally:
                    os.close(marker)
                os.fsync(stage)
                os.fsync(base)
            finally:
                os.close(stage)
        except BaseException as error:
            raise Uncertain('stage may remain', pending, identity) from error
        try:
            result = _RENAME(base, os.fsencode(pending), base, b'pitcrew-fixture', 1)
            number = ctypes.get_errno() if result != 0 else 0
        except BaseException as error:
            raise Uncertain('publication may have occurred', pending, identity) from error
        if number == errno.EEXIST:
            raise AlreadyInitialized(pending)
        if result != 0:
            error = OSError(number or errno.EIO, os.strerror(number or errno.EIO))
            raise Uncertain('publication may have occurred', pending, identity) from error
        try:
            if after_rename is not None:
                after_rename()
            os.fsync(base)
        except BaseException as error:
            raise Uncertain('publication may have occurred', pending, identity) from error
        return identity
    finally:
        os.close(base)
