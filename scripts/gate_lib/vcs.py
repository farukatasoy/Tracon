"""Git helpers shared by the stages: running git and listing changed paths."""
from __future__ import annotations

import subprocess

from .constants import (
    ROOT,
)


def _git(*args: str) -> list[str] | None:
    try:
        result = subprocess.run(["git", *args], cwd=ROOT, capture_output=True, text=True, check=False)
    except OSError:
        return None
    if result.returncode:
        return None
    return [line for line in result.stdout.splitlines() if line.strip()]


def changed_paths(base: str = "HEAD") -> list[str] | None:
    """Include the base..working-tree range plus untracked paths.

    `base` defaults to HEAD (uncommitted changes only, used by `inner-loop`);
    `close` passes its own `--base` so the performance gate's trigger check
    (see `performance_gate_triggered`) sees the WHOLE change set, not just, not just
    what happens to be uncommitted at closing time.
    """
    paths: set[str] = set()
    for arguments in (("diff", "--name-only", base), ("status", "--porcelain")):
        result = _git(*arguments)
        if result is None:
            return None
        if arguments[0] == "diff":
            paths.update(result)
        else:
            paths.update(line[3:].strip('"') for line in result if line.startswith("?? "))
    return sorted(paths)
