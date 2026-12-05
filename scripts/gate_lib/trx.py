"""Test result (TRX) reading: executed and failed tests, module time budgets, duration records, isolated reruns."""
from __future__ import annotations

import dataclasses
import datetime
import gzip
import json
import os
import pathlib
import re
import subprocess
import time
from collections.abc import Iterable, Sequence
from typing import Any, TYPE_CHECKING

from .constants import (
    MEASUREMENTS,
    ROOT,
    TEST_DURATIONS_DIRECTORY,
    TEST_DURATIONS_KEEP,
    TEST_FAILURES_DIRECTORY,
    TEST_FAILURES_KEEP,
    TEST_MODULE_TIME_LIMITS_SECONDS,
    TEST_RESULTS_DIRECTORY,
)

if TYPE_CHECKING:
    from .commands import (
        Command,
        Runner,
    )


def reports_trx(command: Command) -> bool:
    """True for a `dotnet test` that was asked for TRX reports (the full-solution run)."""
    return command.args[:2] == ("dotnet", "test") and "--report-trx" in command.args


ZERO_TESTS_EXIT_CODE = 8  # MTP's own "zero tests" exit code


def require_executed_tests(since: float, root: pathlib.Path = ROOT) -> int:
    """0 if the run left TRX reports with tests in them, else `ZERO_TESTS_EXIT_CODE`.

    Exit code 0 does not mean "tests ran". If the run wrote no TRX at all
    (the path changed, a flag was swallowed) or the TRX files are empty, the gate returns
    RED, not green; it prints the detail so that "green" is read together with the count."""
    tests, modules = executed_tests_from_trx(since, root)
    if tests == 0:
        print(f"❌ The test run exited with code 0, but no executed test exists under {TEST_RESULTS_DIRECTORY}"
              f" ({modules} TRX). The gate does not count as green: a flag may have been swallowed or the TRX path may have changed.")
        return ZERO_TESTS_EXIT_CODE
    print(f"   {tests} tests, {modules} modules (TRX: {TEST_RESULTS_DIRECTORY})")
    return 0


def _trx_instant(value: str | None) -> float | None:
    """TRX timestamp (`2026-11-09T11:03:40.357499Z`) -> epoch seconds; `None` if it cannot be parsed.

    .NET can write up to seven fraction digits; `datetime` reads six, the rest is dropped."""
    match = re.fullmatch(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d+))?(Z|[+-]\d\d:\d\d)?", value or "")
    if match is None:
        return None
    stamp, fraction, zone = match.groups()
    text = stamp + "." + (fraction or "0")[:6].ljust(6, "0") + ("+00:00" if zone in (None, "Z") else zone)
    try:
        return datetime.datetime.fromisoformat(text).timestamp()
    except ValueError:
        return None


def trx_wall_seconds(tree: Any) -> float | None:
    """Wall time of one TRX: the span between `Times start` and `finish`, in seconds. `None` if unreadable."""
    times = tree.getroot().find(TRX_NS + "Times")
    if times is None:
        return None
    start, finish = _trx_instant(times.get("start")), _trx_instant(times.get("finish"))
    if start is None or finish is None or finish < start:
        return None
    return finish - start


def _record_module_time(
    stage: str, label: str, seconds: float, limit: int, measurement_path: pathlib.Path,
) -> None:
    """Append the row of one module that ran over its budget: module, wall time, budget.

    The row has the shape of every other measurement row plus `limit_seconds`. A file that cannot be written
    warns; the report is not a reason for the gate to fail."""
    row = {
        "utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "stage": stage,
        "command": f"gate.py module-time {label}",
        "duration_seconds": round(seconds, 3),
        "exit_code": 0,
        "limit_seconds": limit,
    }
    try:
        measurement_path.parent.mkdir(parents=True, exist_ok=True)
        with measurement_path.open("a", encoding="utf-8") as stream:
            stream.write(json.dumps(row, ensure_ascii=False) + "\n")
    except OSError as exception:
        print(f"   ⚠️ The over-budget row of {label} could not be written to {measurement_path}: {exception}")


def report_module_times(
    since: float,
    root: pathlib.Path = ROOT,
    limits: dict[str, int] | None = None,
    *,
    stage: str = "test",
    measurement_path: pathlib.Path = MEASUREMENTS,
) -> list[str]:
    """Print the wall time of every module; return the modules over their budget (`label 526 s > 500 s`).

    This is a report: it never changes an exit code. The wall time of every module is printed on every run, so
    getting close to a budget shows before it is passed. A module over its budget gets a `⏱️` line and one row
    in the measurement file. A module without a budget is only reported (`no limit`). A TRX whose time cannot
    be read warns. Time variance is not checked here; `stability` reports it."""
    limits = TEST_MODULE_TIME_LIMITS_SECONDS if limits is None else limits
    results = root / TEST_RESULTS_DIRECTORY
    measured: list[tuple[float, str, int | None]] = []
    for project, trx, tree in _recent_trx_reports(since, root):
        label = trx.parent.relative_to(results).as_posix()
        seconds = trx_wall_seconds(tree)
        if seconds is None:
            print(f"   ⚠️ {label}: the TRX duration could not be read, the time budget was not checked")
            continue
        measured.append((seconds, label, limits.get(project)))
    if measured:
        print("   ⏱️  Module times (TRX wall time; a module without a budget is only reported):")
    exceeded: list[str] = []
    for seconds, label, limit in sorted(measured, key=lambda row: (-row[0], row[1])):
        if limit is None:
            print(f"      {label}: {seconds:.0f} s · no limit")
            continue
        headroom = limit - seconds
        remaining = f"left {headroom:.0f} s ({100 * headroom / limit:.0f}%)" if headroom >= 0 else f"EXCEEDED by {-headroom:.0f} s"
        print(f"      {label}: {seconds:.0f} s · limit {limit} s · {remaining}")
        if seconds > limit:
            exceeded.append(f"{label} {seconds:.0f} s > {limit} s")
            _record_module_time(stage, label, seconds, limit, measurement_path)
    if exceeded:
        print(f"⏱️ Over the time budget (a report; the exit code stays with the tests): {'; '.join(exceeded)}.")
        print("   → Read it before you go on: measure which test got slower"
              f" ({TEST_DURATIONS_DIRECTORY}/, time per test). A machine that was slow that day"
              " (format and build took at least 4 times their normal time) explains it. Do not raise"
              " a budget to make the line go away.")
    return exceeded


TRX_NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"


@dataclasses.dataclass(frozen=True)
class FailedTest:
    """A failed test, the output directory whose executable produced it, and what the TRX says about the failure.

    `message` and `stack_trace` come from the result's `Output/ErrorInfo`; a result without them keeps empty text.
    Each is cut at `FAILURE_TEXT_LIMIT` characters."""

    project: str
    output: str
    name: str
    message: str = ""
    stack_trace: str = ""

    @property
    def label(self) -> str:
        """`Project` for a single-framework project, `Project (net10.0)` for one leg of a multi-targeted one."""
        framework = self.output.removeprefix("release").removeprefix("_")
        return f"{self.project} ({framework})" if framework else self.project


def _recent_trx_reports(since: float, root: pathlib.Path) -> Iterable[tuple[str, pathlib.Path, Any]]:
    """Every TRX written after `since`: (project, file, parsed tree).

    The layout is `--results-directory-layout per-module`,
    `<TEST_RESULTS_DIRECTORY>/<project>/<tfm>_<arch>/*.trx`. An unreadable file
    is skipped; with no TRX at all it yields nothing (the caller reads that as "zero tests")."""
    import xml.etree.ElementTree as elementtree

    for trx in sorted((root / TEST_RESULTS_DIRECTORY).glob("*/*/*.trx")):
        try:
            if trx.stat().st_mtime < since:
                continue
            tree = elementtree.parse(trx)
        except (OSError, elementtree.ParseError):
            continue
        yield trx.relative_to(root / TEST_RESULTS_DIRECTORY).parts[0], trx, tree


def _trx_output_directory(tree: Any) -> str:
    """Name of the output folder of the test binary under `artifacts/bin/<project>/`.

    The TRX carries each module's DLL path as `codeBase`; the folder name is `release` or,
    in a multi-targeted project, `release_<tfm>`. The path is read from the TRX itself, not
    from the DECLARED framework: a stale `release/` folder cannot make the wrong binary
    run. Without `codeBase` the `release` folder of a single-target project is assumed;
    `codeBase` is always present in live TRX files, so this branch never lands on a
    multi-targeted leg."""
    for method in tree.getroot().iter(TRX_NS + "TestMethod"):
        code_base = method.get("codeBase")
        if code_base:
            parts = re.split(r"[\\/]", code_base)
            if len(parts) >= 2 and (parts[-2] == "release" or parts[-2].startswith("release_")):
                return parts[-2]
    return "release"


#: The most characters kept of one failure's message and of its stack trace. A fixture that cannot start fails every
#: test of its project with the same long text; the cut keeps such a record readable and small.
FAILURE_TEXT_LIMIT = 4000


def _failure_text(result: Any, tag: str) -> str:
    """The text of `Output/ErrorInfo/<tag>` of one TRX result, cut at `FAILURE_TEXT_LIMIT`; empty if there is none."""
    node = result.find(f"{TRX_NS}Output/{TRX_NS}ErrorInfo/{TRX_NS}{tag}")
    text = (node.text or "") if node is not None else ""
    if len(text) <= FAILURE_TEXT_LIMIT:
        return text
    return text[:FAILURE_TEXT_LIMIT] + f"\n… cut: {len(text) - FAILURE_TEXT_LIMIT} more characters"


def failed_tests_from_trx(since: float, root: pathlib.Path = ROOT) -> list[FailedTest]:
    """Every failed test in every TRX written after `since`.

    Each TFM leg of a multi-targeted project is a SEPARATE TRX; the leg's
    binary (`release_<tfm>`) is read from the TRX. Without that, the failed tests of those
    projects would vanish SILENTLY and the isolated rerun would never trigger.

    The TRX is no longer next to the binary, it lives under `TEST_RESULTS_DIRECTORY`.
    Scanning the old path finds NO failed test at all and the gate says "nothing to run in
    isolation" - red stays red, but the diagnosis disappears silently."""
    failures: list[FailedTest] = []
    for project, _, tree in _recent_trx_reports(since, root):
        output = _trx_output_directory(tree)
        for result in tree.getroot().iter(TRX_NS + "UnitTestResult"):
            if result.get("outcome") not in (None, "Passed", "NotExecuted"):
                name = result.get("testName")
                if name:
                    failures.append(FailedTest(
                        project, output, name, _failure_text(result, "Message"), _failure_text(result, "StackTrace")))
    return failures


def executed_tests_from_trx(since: float, root: pathlib.Path = ROOT) -> tuple[int, int]:
    """(executed test count, module count) from the TRX files written after `since`.

    In MTP mode a wrong flag (such as `-maxcpucount`) can end with an exit code
    WITHOUT running any test; the reverse is true too - a run with exit code 0
    and no TRX looks "green". This count is the gate against that silence."""
    tests = 0
    modules = 0
    for _, _, tree in _recent_trx_reports(since, root):
        modules += 1
        tests += sum(1 for _ in tree.getroot().iter(TRX_NS + "UnitTestResult"))
    return tests, modules


def _trx_duration_ms(value: str | None) -> int | None:
    """A TRX duration in the form `HH:MM:ss.fffffff`; `None` if it cannot be parsed."""
    match = re.fullmatch(r"(\d+):(\d\d):(\d\d(?:\.\d+)?)", value or "")
    if match is None:
        return None
    hours, minutes, seconds = match.groups()
    return round((int(hours) * 3600 + int(minutes) * 60 + float(seconds)) * 1000)


def record_test_durations(since: float, root: pathlib.Path = ROOT) -> pathlib.Path | None:
    """Record the time per test from the TRX files written after `since`.

    Test times must not drift between iterations; measuring that needs the
    per-test time of every full run. The TRX is overwritten by the next run, this
    record is not: `artifacts/test-durations/<utc>.json.gz`, the last 20 runs.

    It is only a report: it does NOT CHANGE THE EXIT CODE. It warns if it cannot write. Two
    results with the same name (`[Theory]` rows that show the same name) keep the longest."""
    results = root / TEST_RESULTS_DIRECTORY
    modules: dict[str, dict[str, int]] = {}
    for _, trx, tree in _recent_trx_reports(since, root):
        tests = modules.setdefault(trx.parent.relative_to(results).as_posix(), {})
        for result in tree.getroot().iter(TRX_NS + "UnitTestResult"):
            name = result.get("testName")
            duration = _trx_duration_ms(result.get("duration"))
            if name and duration is not None:
                tests[name] = max(duration, tests.get(name, 0))
    if not modules:
        return None

    stamp = time.strftime("%Y%m%dT%H%M%SZ", time.gmtime())
    directory = root / TEST_DURATIONS_DIRECTORY
    path = directory / f"{stamp}.json.gz"
    try:
        directory.mkdir(parents=True, exist_ok=True)
        with gzip.open(path, "wt", encoding="utf-8") as file:
            json.dump({"utc": stamp, "modules": modules}, file, ensure_ascii=False, separators=(",", ":"))
        for old in sorted(directory.glob("*.json.gz"))[:-TEST_DURATIONS_KEEP]:
            old.unlink()
    except OSError as exception:
        print(f"⚠️ The test duration record could not be written: {exception}")
        return None
    print(f"⏱️  Test durations: {path.relative_to(root).as_posix()}")
    return path


def max_parallel_test_modules(commands: Iterable[Command]) -> dict[str, int]:
    """The `--max-parallel-test-modules` value of each test command, keyed by the project it runs.

    A `--project tests/<P>/<P>.csproj` command is keyed by `<P>`; a `--solution` command is keyed by `"*"` and
    stands for every project no `--project` command names. Solution commands with different values leave `"*"`
    out: the value of such a project is not known."""
    values: dict[str, int] = {}
    solution_values: set[int] = set()
    for command in commands:
        args = command.args
        if "--max-parallel-test-modules" not in args:
            continue
        index = args.index("--max-parallel-test-modules")
        try:
            value = int(args[index + 1])
        except (IndexError, ValueError):
            continue
        if "--project" in args and args.index("--project") + 1 < len(args):
            values[pathlib.PurePath(args[args.index("--project") + 1]).stem] = value
        elif "--solution" in args:
            solution_values.add(value)
    if len(solution_values) == 1:
        values["*"] = solution_values.pop()
    return values


def _load_average() -> list[float] | None:
    """The 1, 5 and 15 minute load average, or `None` where the system has none (Windows)."""
    try:
        return [round(value, 2) for value in os.getloadavg()]
    except (AttributeError, OSError):
        return None


def record_test_failures(
    failures: Sequence[FailedTest],
    parallel_modules: dict[str, int] | None = None,
    root: pathlib.Path = ROOT,
) -> pathlib.Path | None:
    """Keep the evidence of a red test run: `artifacts/test-failures/<utc>.json`, the last `TEST_FAILURES_KEEP` runs.

    The TRX is overwritten by the next run of the same module, and the isolated rerun starts a new process: without
    this record the message and stack trace of a test that failed once under load are gone. Each failure carries its
    module, test name, message and stack trace, and the `--max-parallel-test-modules` value it ran with; the run
    carries the load average at the time of writing.

    It is only a report: it does NOT CHANGE THE EXIT CODE. It warns if it cannot write. No failure, no file."""
    if not failures:
        return None
    parallel_modules = parallel_modules or {}
    stamp = time.strftime("%Y%m%dT%H%M%SZ", time.gmtime())
    record = {
        "utc": stamp,
        "load_average": _load_average(),
        "failures": [
            {
                "module": failure.label,
                "test": failure.name,
                "message": failure.message,
                "stack_trace": failure.stack_trace,
                "max_parallel_test_modules": parallel_modules.get(failure.project, parallel_modules.get("*")),
            }
            for failure in failures
        ],
    }
    directory = root / TEST_FAILURES_DIRECTORY
    path = directory / f"{stamp}.json"
    try:
        directory.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(record, ensure_ascii=False, indent=1), encoding="utf-8")
        for old in sorted(directory.glob("*.json"))[:-TEST_FAILURES_KEEP]:
            old.unlink()
    except OSError as exception:
        print(f"⚠️ The test failure record could not be written: {exception}")
        return None
    print(f"🧾 Test failures: {path.relative_to(root).as_posix()} ({len(failures)})")
    return path


def _first_failure_line(output: str) -> str:
    """The first line of the error under the first `failed <test>` line of a test binary's output; empty if none.

    The binary prints `failed <name> (<time>)`, an optional `from <binary>` line, then the exception message."""
    lines = output.splitlines()
    for index, line in enumerate(lines):
        if not line.lstrip().startswith("failed "):
            continue
        for following in lines[index + 1:]:
            text = following.strip()
            if text and not text.startswith("from "):
                return text
        return ""
    return ""


#: How many failed tests the isolated rerun takes. A fixture that cannot start (a container, a port) fails every test
#: of its project at once; one container per rerun then kept a gate busy for hours. A sample tells the two causes
#: apart; the rest is only named.
ISOLATED_RERUN_LIMIT = 20


def isolate_failed_tests(
    failures: Sequence[FailedTest],
    *,
    runner: Runner = subprocess.run,
    root: pathlib.Path = ROOT,
) -> list[tuple[str, str, bool]]:
    """Rerun the first `ISOLATED_RERUN_LIMIT` failed tests ALONE and print the verdict.

    This is the three-step manual aid used while a defect is investigated. In this repo the
    class "fails in the full run, passes in isolation" was recorded SEVEN times, the seventh
    one on 2026-09-04. Every time the two causes were told apart BY HAND - most often by
    running the FULL suite a second time (~9 minutes, measured: 553 s). An isolated run
    takes seconds (measured: 2.5 s).

    🚨 It does NOT CHANGE THE EXIT CODE. This is a diagnosis, not a loosening of the gate:
    red stays red. All it gives is what the next step is. Under each verdict it prints the first line of the full
    run's message (from the TRX) and, when the isolated run failed too, the first error line of that run.
    """
    verdicts: list[tuple[str, str, bool]] = []
    lines: list[tuple[FailedTest, bool, str]] = []
    for failure in failures[:ISOLATED_RERUN_LIMIT]:
        executable = root / "artifacts" / "bin" / failure.project / failure.output / failure.project
        # The TRX name of a `[Theory]` carries the arguments too, and they can contain
        # a DOT: `...A_provider_name_is_matched(savedAs: "a.b")`. The argument tail is
        # dropped FIRST, THEN the last segment is taken - the reverse order would put an
        # argument into the filter instead of the method name.
        method = failure.name.split("(", 1)[0].rsplit(".", 1)[-1]
        if not executable.exists():
            print(f"   ⚠️ {failure.label}: no built binary, the isolated run was skipped")
            continue
        environment = os.environ.copy()
        environment["MSBUILDDISABLENODEREUSE"] = "1"
        result = runner(
            [str(executable), "--filter-method", f"*{method}*"],
            cwd=str(root), env=environment, check=False,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace")
        passed = int(result.returncode) == 0
        output = getattr(result, "stdout", None)
        isolated_line = "" if passed or not isinstance(output, str) else _first_failure_line(output)
        verdicts.append((failure.label, failure.name, passed))
        lines.append((failure, passed, isolated_line))

    if not verdicts:
        return verdicts
    print("\n🔬 Isolated rerun (diagnosis — does NOT change the exit code):")
    for failure, passed, isolated_line in lines:
        print(f"   {'✅ PASSED in isolation' if passed else '❌ FAILED in isolation too'}  {failure.label} · {failure.name}")
        full_run_line = next((text.strip() for text in failure.message.splitlines() if text.strip()), "")
        if full_run_line:
            print(f"      full run: {full_run_line}")
        if isolated_line:
            print(f"      isolated: {isolated_line}")
    skipped = len(failures) - ISOLATED_RERUN_LIMIT
    if skipped > 0:
        print(f"   ⚠️ {skipped} more failed tests were not rerun (limit {ISOLATED_RERUN_LIMIT})."
              " When most of a project is red, read the first failure's exception in the log:"
              " a fixture that did not start fails every test the same way.")
    if all(passed for _, _, passed in verdicts):
        print("   → All passed in isolation: the test carries a time, order, or shared-resource"
              " assumption, or there is a product race that shows only under load.")
        print("   → STOP: do not rerun the suite. Waiting for green is not a fix."
              " Find out which cause it is and fix the root cause.")
    else:
        print("   → A test that fails in isolation too is a REAL regression;"
              " investigate the root cause.")
    return verdicts
