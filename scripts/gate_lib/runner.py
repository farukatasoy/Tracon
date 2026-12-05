"""Executes gate commands: sequential and parallel blocks, test stages, and the single-gate lock."""
from __future__ import annotations

import concurrent.futures
import dataclasses
import datetime
import json
import os
import pathlib
import queue
import subprocess
import threading
import time
from collections.abc import Mapping, Sequence
from typing import Any, TYPE_CHECKING

from .commands import (
    Command,
    _record_measurement,
)
from .constants import (
    ARTIFACTS,
    MEASUREMENTS,
)
from .projects import (
    HEAVY_TEST_GROUP,
    _test_target,
)
from .trx import (
    failed_tests_from_trx,
    isolate_failed_tests,
    max_parallel_test_modules,
    record_test_durations,
    record_test_failures,
    report_module_times,
    reports_trx,
    require_executed_tests,
)

if TYPE_CHECKING:
    from .commands import (
        Runner,
    )


@dataclasses.dataclass(frozen=True)
class _Outcome:
    """What one executed command left behind. The main thread reports it; a worker never prints."""

    command: Command
    exit_code: int
    started: float
    finished: float
    output: str = ""
    notice: str = ""

    @property
    def seconds(self) -> float:
        return self.finished - self.started


INTERNAL_ERROR_EXIT_CODE = 70  # the runner itself failed on a worker thread (not a child's exit code)


def _execute(command: Command, runner: Runner, environment: Mapping[str, str], *, capture: bool) -> _Outcome:
    """Run one command. With `capture` its output is held back (stderr merged) instead of reaching the terminal."""
    options: dict[str, Any] = {"cwd": str(command.cwd), "env": environment, "check": False}
    if capture:
        options.update(
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace")
    started = time.monotonic()
    output = ""
    notice = ""
    try:
        result = runner(list(command.args), **options)
        exit_code = int(result.returncode)
        if capture and isinstance(result.stdout, str):
            output = result.stdout
    except FileNotFoundError as exception:
        notice = f"❌ Command not found: {exception.filename}"
        exit_code = 127
    except OSError as exception:
        notice = f"❌ Command could not run: {exception}"
        exit_code = 126
    return _Outcome(command, exit_code, started, time.monotonic(), output, notice)


def _report(stage: str, outcome: _Outcome, measurement_path: pathlib.Path) -> int:
    """Print what a command left, write its measurement row, and return its exit code. Main thread only."""
    if outcome.output:
        print(outcome.output, end="" if outcome.output.endswith("\n") else "\n", flush=True)
    if outcome.notice:
        print(outcome.notice)
    _record_measurement(
        stage, outcome.command, outcome.started, outcome.exit_code, measurement_path, finished=outcome.finished)
    if outcome.exit_code:
        print(f"❌ Exit {outcome.exit_code} ({outcome.seconds:.2f} s): {outcome.command.display}", flush=True)
    else:
        print(f"✅ {outcome.seconds:.2f} s", flush=True)
    return outcome.exit_code


def _blocks(commands: Sequence[Command]) -> list[list[Command]]:
    """Split a command list into blocks: neighbours that share a group name form one block, every other command is alone."""
    blocks: list[list[Command]] = []
    for command in commands:
        if command.group is not None and blocks and blocks[-1][0].group == command.group:
            blocks[-1].append(command)
        else:
            blocks.append([command])
    return blocks


def _lanes(block: Sequence[Command]) -> list[list[int]]:
    """Indexes of a block grouped by lane, in order of first appearance. A command without a lane is its own lane."""
    lanes: dict[tuple[str, object], list[int]] = {}
    for index, command in enumerate(block):
        key = ("lane", command.lane) if command.lane is not None else ("alone", index)
        lanes.setdefault(key, []).append(index)
    return list(lanes.values())


def _is_parallel(block: Sequence[Command]) -> bool:
    return block[0].group is not None and len(_lanes(block)) > 1


def _block_reports_trx(block: Sequence[Command]) -> bool:
    return any(reports_trx(command) for command in block)


def _group_heading(block: Sequence[Command]) -> str:
    return f"parallel group «{block[0].group}»: {len(_lanes(block))} lanes, {len(block)} commands"


def _print_plan(blocks: Sequence[Sequence[Command]]) -> None:
    """`--print-commands`: every command as `$ ...`; group and lane markers are `#` lines so a parser can skip them."""
    for block in blocks:
        parallel = _is_parallel(block)
        if parallel:
            print(f"# {_group_heading(block)}")
        lane = None
        for command in block:
            if parallel and command.lane is not None and command.lane != lane:
                lane = command.lane
                print(f"# lane {lane}")
            print(f"$ {command.display}")
        if parallel:
            print(f"# group end «{block[0].group}»")


GROUP_HEARTBEAT_SECONDS = 60.0
"""A running group says so this often: its output is held back, and a quiet terminal looks like a hang."""


def _label(command: Command) -> str:
    """A short name for a command in progress lines: the test target of a `dotnet test`, else the command, cut."""
    if command.args[:2] == ("dotnet", "test"):
        return pathlib.PurePath(_test_target(command.args)).stem
    text = command.display
    return text if len(text) <= 80 else text[:77] + "..."


def _run_sequential(
    stage: str, commands: Sequence[Command], runner: Runner, environment: Mapping[str, str],
    measurement_path: pathlib.Path,
) -> int:
    for command in commands:
        print(f"$ {command.display}", flush=True)
        exit_code = _report(stage, _execute(command, runner, environment, capture=False), measurement_path)
        if exit_code:
            return exit_code
    return 0


def _run_group(
    stage: str, block: Sequence[Command], runner: Runner, environment: Mapping[str, str],
    measurement_path: pathlib.Path,
) -> int:
    """Run a block's lanes at the same time and report it as if it had run in list order.

    - Output is held back per command and printed in list order, as soon as every command before it was printed.
    - Measurement rows are written here, on the calling thread, in list order.
    - The first non-zero exit code in LIST order is the result, whatever finished first.
    - The first command of every lane always starts, so the independent checks of a group all report. Once one
      command is red, a lane starts no FURTHER command, but a command that is already running is awaited: no
      child process is left behind.
    """
    lanes = _lanes(block)
    outcomes: list[_Outcome | None] = [None] * len(block)
    running: dict[int, float] = {}
    finished: queue.Queue[int] = queue.Queue()
    red = threading.Event()

    def work(lane: Sequence[int]) -> None:
        for position, index in enumerate(lane):
            if position == 0 or not red.is_set():
                running[index] = time.monotonic()
                try:
                    outcome = _execute(block[index], runner, environment, capture=True)
                except Exception as exception:  # a defect here must not leave the calling thread waiting
                    now = time.monotonic()
                    outcome = _Outcome(
                        block[index], INTERNAL_ERROR_EXIT_CODE, now, now,
                        notice=f"❌ The command runner crashed: {exception!r}")
                outcomes[index] = outcome
                running.pop(index, None)
                if outcome.exit_code:
                    red.set()
            finished.put(index)

    print(f"# {_group_heading(block)}; output prints in list order", flush=True)
    exit_code = 0
    group_started = time.monotonic()
    with concurrent.futures.ThreadPoolExecutor(max_workers=len(lanes)) as pool:
        for lane in lanes:
            pool.submit(work, lane)
        done: set[int] = set()
        printed = 0
        while printed < len(block):
            try:
                index = finished.get(timeout=GROUP_HEARTBEAT_SECONDS)
            except queue.Empty:
                names = ", ".join(_label(block[active]) for active in sorted(running))
                print(f"   … still running ({time.monotonic() - group_started:.0f} s): {names}", flush=True)
                continue
            done.add(index)
            early = outcomes[index]
            if index != printed and early is not None:
                print(f"   … finished, its output waits for its turn: {_label(early.command)}"
                      f" ({early.seconds:.1f} s, exit {early.exit_code})", flush=True)
            while printed in done:
                outcome = outcomes[printed]
                if outcome is None:
                    print(f"   ⏭ skipped (another command in the group is red): {block[printed].display}")
                else:
                    print(f"$ {outcome.command.display}")
                    result = _report(stage, outcome, measurement_path)
                    exit_code = exit_code or result
                printed += 1
    return exit_code


def _run_block(
    stage: str, block: Sequence[Command], runner: Runner, environment: Mapping[str, str],
    measurement_path: pathlib.Path,
) -> int:
    if _is_parallel(block):
        return _run_group(stage, block, runner, environment, measurement_path)
    return _run_sequential(stage, block, runner, environment, measurement_path)


TRX_CHECK = Command(("gate.py", "trx-check"))
"""Stands for the checks of a whole test run in the measurement file; a row exists only when they fail."""


def _run_test_stages(
    stage: str, blocks: Sequence[Sequence[Command]], runner: Runner, environment: Mapping[str, str],
    measurement_path: pathlib.Path,
) -> int:
    """Run test blocks one after another as ONE test run.

    The first red block ends the run, so a later and slower block never starts (fail fast). The checks over the
    TRX files then run once, over everything written since the first block began: the executed-test count, the
    module time report (it never changes the exit code), the duration record (one file per run) and, after a red
    run, the failure record (message and stack trace per failed test) and the isolated rerun.
    """
    since = time.time()
    exit_code = 0
    for block in blocks:
        # A red light stage (Core, the light modules) does not hide the next light stage: both are cheap, and two
        # reds found in one run cost one run instead of two. The heavy lanes are the expensive part and start only
        # when everything before them is green.
        if exit_code and _is_heavy(block):
            print("⏭️ The heavy test lanes do not start: an earlier test stage is red.")
            break
        exit_code = _run_block(stage, block, runner, environment, measurement_path) or exit_code
    if not exit_code:
        check_started = time.monotonic()
        exit_code = require_executed_tests(since)
        if exit_code:
            print(f"❌ Exit {exit_code}: TRX checks of the test run")
            _record_measurement(stage, TRX_CHECK, check_started, exit_code, measurement_path)
        else:
            report_module_times(since, stage=stage, measurement_path=measurement_path)
    record_test_durations(since)
    if exit_code:
        failures = failed_tests_from_trx(since)
        record_test_failures(failures, max_parallel_test_modules(command for block in blocks for command in block))
        isolate_failed_tests(failures, runner=runner)
    return exit_code


def _is_heavy(block: Sequence[Command]) -> bool:
    return any(command.group == HEAVY_TEST_GROUP for command in block)


def _is_build(block: Sequence[Command]) -> bool:
    return any(command.args[:2] == ("dotnet", "build") for command in block)


def run_commands(
    stage: str,
    commands: Sequence[Command],
    *,
    runner: Runner = subprocess.run,
    measurement_path: pathlib.Path = MEASUREMENTS,
    dry_run: bool = False,
    keep_going: bool = False,
) -> int:
    """Run commands in order and stop at the first non-zero exit code.

    Neighbours that share a `Command.group` run concurrently (see `_run_group`). Neighbouring blocks that ask for
    TRX reports are one test run: their checks run once, after the last of them.

    With `keep_going` a red block does not end the run: every later block still runs and the reds are listed
    together at the end, so one run shows every cheap failure instead of the first. The one exception is a red
    build: nothing after it can run on binaries that do not exist, so the run ends there and says what it skipped.
    The exit code is the first red one.
    """
    blocks = _blocks(commands)
    if dry_run:
        _print_plan(blocks)
        return 0

    environment = os.environ.copy()
    environment["MSBUILDDISABLENODEREUSE"] = "1"

    reds: list[tuple[str, int]] = []
    position = 0
    while position < len(blocks):
        first = blocks[position]
        if _block_reports_trx(first):
            end = position
            while end < len(blocks) and _block_reports_trx(blocks[end]):
                end += 1
            exit_code = _run_test_stages(stage, blocks[position:end], runner, environment, measurement_path)
            name = "the test run"
            position = end
        else:
            exit_code = _run_block(stage, first, runner, environment, measurement_path)
            name = " | ".join(_label(command) for command in first)
            position += 1
        if not exit_code:
            continue
        if not keep_going:
            return exit_code
        reds.append((name, exit_code))
        if _is_build(first):
            skipped = sum(len(block) for block in blocks[position:])
            print(f"⏭️ The build is red: {skipped} later command(s) need its output and were not run.")
            break
    if reds:
        print(f"❌ {len(reds)} red step(s) in this run:")
        for name, exit_code in reds:
            print(f"   - exit {exit_code}: {name}")
        return reds[0][1]
    return 0


GATE_LOCK = ARTIFACTS / "gate.lock"
LOCKED_STAGES = frozenset({"inner-loop", "preflight", "close", "stability"})
"""The stages that build or test in the shared `artifacts/` tree. Two of them at once delete each other's files."""
GATE_ALREADY_RUNNING = 2


def _process_is_alive(pid: int) -> bool:
    if pid <= 0:
        return False
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    except OSError:
        return False
    return True


def acquire_gate_lock(stage: str, path: pathlib.Path = GATE_LOCK, pid: int | None = None) -> str | None:
    """Take the lock of the gate for this process; return what holds it when another live gate does.

    Two gates at once share `artifacts/` (the contract sample's feed, the test binaries, the TRX files): one deleted
    the other's directory in the middle of its run, and the whole run was lost. A lock whose process is gone is
    taken over, so a killed gate never blocks the next one.
    """
    pid = os.getpid() if pid is None else pid
    path.parent.mkdir(parents=True, exist_ok=True)
    for _ in range(2):
        try:
            descriptor = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
        except FileExistsError:
            try:
                held = json.loads(path.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                held = {}
            holder = held.get("pid", 0) if isinstance(held, dict) else 0
            if isinstance(holder, int) and holder != pid and _process_is_alive(holder):
                return f"`{held.get('stage', '?')}` (pid {holder}, since {held.get('since', '?')})"
            path.unlink(missing_ok=True)
            continue
        with os.fdopen(descriptor, "w", encoding="utf-8") as handle:
            json.dump({
                "pid": pid, "stage": stage,
                "since": datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds")}, handle)
        return None
    return "a gate that keeps taking the lock"


def release_gate_lock(path: pathlib.Path = GATE_LOCK, pid: int | None = None) -> None:
    """Remove the lock when this process holds it."""
    pid = os.getpid() if pid is None else pid
    try:
        held = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return
    if isinstance(held, dict) and held.get("pid") == pid:
        path.unlink(missing_ok=True)
