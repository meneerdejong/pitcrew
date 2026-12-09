"""Linux dirfd/rename durability experiment; never use this fixture for real updates."""
import ctypes
import errno
import os
import re
import stat

_libc = ctypes.CDLL(None, use_errno=True)
_renameat2 = getattr(_libc, 'renameat2', None)
if _renameat2 is not None:
    _renameat2.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
    _renameat2.restype = ctypes.c_int

_DIRECTORY = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC
_CREATE = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC
_READ = os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW | os.O_CLOEXEC
_NAME = re.compile(r'\A(?:pending|ready)-[a-f0-9]{32}\Z')
_FILES = ('package.bin', 'receipt.bin')


class PublicationUncertain(OSError):
    """The rename may already be visible; the destination must not be blindly removed."""


def _valid_name(name, prefix):
    if not isinstance(name, str) or not _NAME.fullmatch(name) or not name.startswith(prefix + '-'):
        raise ValueError('Invalid fixture-generated name')


def _check_dir(fd):
    s = os.fstat(fd)
    if not stat.S_ISDIR(s.st_mode) or s.st_uid != os.geteuid() or stat.S_IMODE(s.st_mode) != 0o700:
        raise OSError('Directory is not private and owned by this user')


def _check_file(fd):
    s = os.fstat(fd)
    if (not stat.S_ISREG(s.st_mode) or s.st_uid != os.geteuid() or
            stat.S_IMODE(s.st_mode) != 0o600 or s.st_nlink != 1):
        raise OSError('File is not a private, single-link regular file')


def open_root(path):
    """Caller provides an already trusted root; this does not secure its ancestors."""
    fd = os.open(path, _DIRECTORY)
    try:
        _check_dir(fd)
        return fd
    except BaseException:
        os.close(fd)
        raise


def prepare(rootfd, pending, package, receipt):
    """Create two exclusive synthetic files and sync them and their private directory."""
    _check_dir(rootfd)
    _valid_name(pending, 'pending')
    os.mkdir(pending, 0o700, dir_fd=rootfd)
    stagedir = os.open(pending, _DIRECTORY, dir_fd=rootfd)
    try:
        _check_dir(stagedir)
        for name, content in zip(_FILES, (package, receipt), strict=True):
            if not isinstance(content, bytes) or not content:
                raise ValueError('Fixture content must be nonempty bytes')
            fd = os.open(name, _CREATE, 0o600, dir_fd=stagedir)
            try:
                _check_file(fd)
                with os.fdopen(fd, 'wb', closefd=False) as stream:
                    stream.write(content)
                    stream.flush()
                os.fsync(fd)
            finally:
                os.close(fd)
        os.fsync(stagedir)
        # Persisting the parent here makes an abandoned staging name recoverable after a crash.
        os.fsync(rootfd)
    finally:
        os.close(stagedir)


def discard(rootfd, pending):
    """Remove only an identifiable private staging directory and its known regular files."""
    _check_dir(rootfd)
    _valid_name(pending, 'pending')
    directory = os.open(pending, _DIRECTORY, dir_fd=rootfd)
    try:
        _check_dir(directory)
        names = os.listdir(directory)
        if not set(names).issubset(_FILES):
            raise OSError('Unexpected staging entry; leave it for inspection')
        identity = os.fstat(directory)
        for name in names:
            fd = os.open(name, _READ, dir_fd=directory)
            try:
                _check_file(fd)
            finally:
                os.close(fd)
        named = os.stat(pending, dir_fd=rootfd, follow_symlinks=False)
        if (identity.st_dev, identity.st_ino) != (named.st_dev, named.st_ino):
            raise OSError('Staging directory changed; leave it for inspection')
        # Never discover extra names again for deletion: an entry added after validation
        # must cause rmdir to fail, rather than becoming an unreviewed deletion target.
        for name in names:
            os.unlink(name, dir_fd=directory)
        os.fsync(directory)
        os.rmdir(pending, dir_fd=rootfd)
        os.fsync(rootfd)
    finally:
        os.close(directory)


def commit(rootfd, pending, ready, before_sync=None):
    """Commit inside one parent; rename failures never fall back to copying or overwriting."""
    _check_dir(rootfd)
    _valid_name(pending, 'pending')
    _valid_name(ready, 'ready')
    if _renameat2 is None:
        raise OSError(errno.ENOSYS, 'renameat2 unavailable')
    # Open and validate immediately before rename. Another same-UID process can still swap the
    # source name; this fixture does not claim to prevent a hostile actor under the same UID.
    stagedir = os.open(pending, _DIRECTORY, dir_fd=rootfd)
    try:
        _check_dir(stagedir)
        _read_pair(stagedir, sync=True)  # Never publish incomplete, linked or unexpected entries.
        os.fsync(stagedir)
        identity = os.fstat(stagedir)
        named = os.stat(pending, dir_fd=rootfd, follow_symlinks=False)
        if (identity.st_dev, identity.st_ino) != (named.st_dev, named.st_ino):
            raise OSError('Staging directory changed before publication')
        os.fsync(rootfd)
    finally:
        os.close(stagedir)
    definite_failure = False
    try:
        # Treat even an asynchronous interruption in the narrow interval around the syscall
        # as uncertain. Only a definite non-EINTR failure proves rename did not complete.
        result = _renameat2(rootfd, os.fsencode(pending), rootfd, os.fsencode(ready), 1)  # RENAME_NOREPLACE
        if result != 0:
            number = ctypes.get_errno()
            definite_failure = number != errno.EINTR
            raise OSError(number, os.strerror(number))
        if before_sync is not None:
            before_sync()
        os.fsync(rootfd)
    except BaseException as error:
        if definite_failure:
            raise
        raise PublicationUncertain('Rename may be visible but directory sync is not confirmed') from error


def read_ready(rootfd, ready):
    """Read only the fixture pair through the anchored parent. No authenticity is implied."""
    _check_dir(rootfd)
    _valid_name(ready, 'ready')
    directory = os.open(ready, _DIRECTORY, dir_fd=rootfd)
    try:
        _check_dir(directory)
        return _read_pair(directory)
    finally:
        os.close(directory)


def _read_pair(directory, sync=False):
    if set(os.listdir(directory)) != set(_FILES):
        raise OSError('Incomplete or unexpected fixture entries')
    contents = []
    for name in _FILES:
        fd = os.open(name, _READ, dir_fd=directory)
        try:
            _check_file(fd)
            with os.fdopen(fd, 'rb', closefd=False) as stream:
                data = stream.read(4097)
            if not 0 < len(data) <= 4096:
                raise OSError('Invalid fixture file length')
            if sync:
                os.fsync(fd)
            contents.append(data)
        finally:
            os.close(fd)
    return tuple(contents)
