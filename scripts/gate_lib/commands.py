"""The command model of the gates: `Command`, `ScanCheck`, the `Extension` seam and timing records."""
from __future__ import annotations

import dataclasses
import json
import pathlib
import shlex
import subprocess
import time
from collections.abc import Callable, Sequence

from .constants import (
    ROOT,
)


@dataclasses.dataclass(frozen=True)
class Command:
    """A command executed by a gate."""

    args: tuple[str, ...]
    cwd: pathlib.Path = ROOT
    group: str | None = None
    """Commands that carry the same group name and follow each other form one block that runs concurrently.

    The group does not change what a command is: `display` and the measurement row stay the same."""
    lane: str | None = None
    """Inside a group, commands of one lane run one after another; every lane runs beside the others.

    A command without a lane is a lane of its own."""

    @property
    def display(self) -> str:
        command = shlex.join(self.args)
        if self.cwd != ROOT:
            command = f"(cd {shlex.quote(self.cwd.relative_to(ROOT).as_posix())} && {command})"
        return command


Runner = Callable[..., subprocess.CompletedProcess[str]]


def _no_commands(base: str) -> tuple[Command, ...]:
    return ()


def _generic_tag_hint(version: str) -> str:
    return f"Push the tag v{version} on the commit its packages name (the `commit` of their nuspec)."


@dataclasses.dataclass(frozen=True)
class ScanCheck:
    """One more finding class for `scan`: a heading and the function that returns its violations.

    The function gets the repository root and returns the violations; an empty result is clean. It must
    fail red, not skip: a check that cannot run returns a violation that says so.
    """

    heading: str
    violations: Callable[[pathlib.Path], Sequence[str]]


@dataclasses.dataclass(frozen=True)
class Extension:
    """Steps a wrapper adds around the public gates.

    The public tree runs every gate in this file with none. A repository that holds
    more than the public tree (extra scan roots, extra checks) passes its own
    extension to `main`, so this file never has to name those steps.
    """

    program: str = "scripts/gate.py"
    """The entry point the closing run calls for `scan`, so the wrapper scans its own roots."""
    generation: tuple[Command, ...] = ()
    """Generators that run before the public ones."""
    after_scan: Callable[[str], Sequence[Command]] = _no_commands
    """Checks that run after `scan`; the argument is the `close --base` commit."""
    fast_after_scan: Callable[[str, Sequence[int] | None], Sequence[Command]] | None = None
    """Fast local checks that run alongside `scan` in the first read-only group so cheap errors fail immediately."""
    slow_after_scan: Callable[[str, Sequence[str] | None, bool], Sequence[Command]] | None = None
    """Network or test checks that run in the second read-only group only after the fast local group is green."""
    scan_checks: tuple[ScanCheck, ...] = ()
    """More finding classes for `scan` itself, so they run before a commit and before `after_scan`."""
    sync_roots: tuple[str, ...] = ()
    doc_reference_roots: tuple[str, ...] = ()
    ci_remote: str = "origin"
    """The git remote whose CI run `remote-state` reads. A repository that mirrors its code elsewhere names the mirror."""
    tag_hint: Callable[[str], str] = _generic_tag_hint
    """What `remote-state` tells the maintainer to do about a release that is on nuget.org but has no tag; the argument is the version."""
    record_dirs: tuple[str, ...] = ()
    """Directory names that hold records of past runs. The credential-shape scan walks them, but the local
    setup phrase (a database password in a reproduction recipe) is legitimate there and is not searched for."""


PUBLIC = Extension()


def _record_measurement(
    stage: str,
    command: Command,
    started: float,
    exit_code: int,
    measurement_path: pathlib.Path,
    *,
    finished: float | None = None,
) -> None:
    """Append one row. `finished` is the monotonic end of a command that ran on another thread.

    The file is a report: a measurement file that cannot be written warns and never changes a command's result."""
    row = {
        "utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "stage": stage,
        "command": command.display,
        "duration_seconds": round((time.monotonic() if finished is None else finished) - started, 3),
        "exit_code": exit_code,
    }
    try:
        measurement_path.parent.mkdir(parents=True, exist_ok=True)
        with measurement_path.open("a", encoding="utf-8") as stream:
            stream.write(json.dumps(row, ensure_ascii=False) + "\n")
    except OSError as exception:
        print(f"   ⚠️ The measurement row of {command.display} could not be written to {measurement_path}: {exception}")
