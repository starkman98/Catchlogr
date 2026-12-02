"""Allocate per-run evidence and bound the local evidence store across worktrees."""
from contextlib import contextmanager
import os
from pathlib import Path
import re
import shutil
import time
import uuid

from host import ROOT

MAX_AGE = 7 * 86400
MAX_BYTES = 100 * 1024**2


@contextmanager
def run_evidence(ci):
    """Keep CI artifact paths and apply local retention to completed runs."""
    state = Path(os.environ.get("XDG_STATE_HOME") or Path.home() / ".local/state")
    base = ROOT / "artifacts/e2e" if ci else state / "catchlogr/android-e2e"
    base.mkdir(parents=True, exist_ok=True, mode=0o700)
    artifacts = base / uuid.uuid4().hex
    artifacts.mkdir(mode=0o700)
    try:
        yield artifacts
    finally:
        if not ci:
            prune_runs(base, artifacts)


def files_in(directory):
    """Enumerate regular files without following evidence symlinks."""
    return (path for path in directory.rglob("*") if not path.is_symlink() and path.is_file())


def prune_runs(base, current):
    """Remove expired runs and then discard oldest runs to meet the byte cap."""
    runs = sorted(
        (path.stat().st_mtime, path) for path in base.iterdir()
        if re.fullmatch(r"[a-f0-9]{32}", path.name) and not path.is_symlink() and path.is_dir()
    )
    cutoff = time.time() - MAX_AGE
    for modified, path in runs:
        if modified >= cutoff:
            break
        shutil.rmtree(path)

    old_runs = [path for modified, path in runs if modified >= cutoff and path != current]
    prune_size(old_runs, current)


def prune_size(old_runs, current):
    """Prefer retaining the latest runs and always preserve the current result."""
    older = [(path, size_of(path)) for path in old_runs]
    total = size_of(current) + sum(size for _, size in older)
    for path, size in older:
        if total <= MAX_BYTES:
            return
        shutil.rmtree(path)
        total -= size

    if total > MAX_BYTES:
        remove_oversized_capture(current)


def size_of(directory):
    """Count the bytes in one run's on-disk files."""
    return sum(file.stat().st_size for file in files_in(directory))


def remove_oversized_capture(current):
    """Keep the short result even if one run generated oversized evidence."""
    for file in files_in(current):
        if file != current / "result.json":
            file.unlink()
