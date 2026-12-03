"""Serialize Linux Android verification before touching shared host resources."""
from contextlib import contextmanager
import os
from pathlib import Path
import stat

from host import BlockedError

HOST_LOCK = Path("/tmp/catchlogr-android-e2e.lock")


@contextmanager
def host_lock():
    """Hold a host-wide lease from before startup through teardown."""
    import fcntl

    descriptor = open_lock_file()
    try:
        if not stat.S_ISREG(os.fstat(descriptor).st_mode):
            raise BlockedError(f"Invalid host lock file: {HOST_LOCK}")
        try:
            fcntl.flock(descriptor, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as error:
            raise BlockedError(
                "Host busy: another Catchlogr E2E run owns the shared emulator and test ports. Retry when it ends."
            ) from error
        yield
    finally:
        os.close(descriptor)


def open_lock_file():
    """Use one persistent inode that later runs can lock without writing it."""
    flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
    try:
        return os.open(HOST_LOCK, flags)
    except FileNotFoundError:
        return os.open(HOST_LOCK, flags | os.O_CREAT, 0o644)
