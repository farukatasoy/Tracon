"""The allocation gate: BenchmarkDotNet runs compared with the committed baseline."""
from __future__ import annotations

import json
import os
import pathlib
import shutil
import statistics
import subprocess
import time
from collections.abc import Iterable, Mapping
from typing import TYPE_CHECKING

from .constants import (
    ARTIFACTS,
    ROOT,
)

if TYPE_CHECKING:
    from .commands import (
        Runner,
    )


# -----------------------------------------------------------------------------
# `perf` - allocation gate
#
# The gate compares ALLOCATED BYTES, never wall-clock duration: on a shared CI
# runner, allocation is deterministic (same code -> same byte count) while
# duration moves with neighboring jobs. Duration is still recorded in
# bench/baseline.json, as information only - it never fails the gate.
# -----------------------------------------------------------------------------

PERFORMANCE_HOT_PATHS = (
    "src/Tracon.Core/Recording/RunEventWriter.cs",
    "src/Tracon.Core/Compilation/CompiledAgentCache.cs",
    "src/Tracon.Core/Diagnostics/ChatTelemetryLanes.cs",
    "src/Tracon.Sql.Shared/Stores/SqlRunStore.cs",
    # The in-memory store is the development default: its list query computes a tree total for each row of a page.
    "src/Tracon.Core/Storage/InMemoryRunStore.Queries.cs",
    # Every SQLite store call opens a connection: the open is a hot path of its own.
    "src/Tracon.Sqlite/Internal/SqliteDataSource.cs",
    "src/Tracon.Sqlite/Internal/SqliteDecimalFunctions.cs",
    "bench/",
)

BENCHMARK_PROJECT = ROOT / "bench" / "Tracon.Benchmarks" / "Tracon.Benchmarks.csproj"
BENCHMARK_BASELINE = ROOT / "bench" / "baseline.json"
BENCHMARK_REPORT_DIR = ARTIFACTS / "benchmarks" / "results"


def _is_hot_path(path: str, hot_path: str) -> bool:
    """A directory entry covers its tree; a `.cs` entry also covers the partial files of its class
    (`RunEventWriter.cs` covers `RunEventWriter.Append.cs`)."""
    if hot_path.endswith("/"):
        return path.startswith(hot_path)
    if hot_path.endswith(".cs") and path.endswith(".cs") and path.startswith(hot_path[:-len(".cs")] + "."):
        return True
    return path == hot_path


def performance_gate_triggered(paths: Iterable[str]) -> bool:
    """Whether any of the benchmarked hot paths (or the benchmark project
    itself) changed - the allocation gate only runs when it can move."""
    return any(_is_hot_path(path, hot_path) for path in paths for hot_path in PERFORMANCE_HOT_PATHS)


class BaselineError(Exception):
    """Raised when bench/baseline.json is missing or malformed - always
    surfaced as a clear message, never a bare traceback."""


def load_baseline(path: pathlib.Path = BENCHMARK_BASELINE) -> dict:
    try:
        text = path.read_text(encoding="utf-8")
    except OSError as exception:
        raise BaselineError(f"{path}: the baseline could not be read: {exception}") from exception

    try:
        document = json.loads(text)
    except json.JSONDecodeError as exception:
        raise BaselineError(f"{path}: the baseline is not valid JSON: {exception}") from exception

    if not isinstance(document, dict) or not isinstance(document.get("benchmarks"), dict):
        raise BaselineError(f"{path}: the baseline lacks the expected 'benchmarks' key")

    return document


def write_baseline(benchmarks: Mapping[str, Mapping[str, float]], path: pathlib.Path = BENCHMARK_BASELINE) -> None:
    document = {
        "measuredAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "benchmarks": {name: dict(entry) for name, entry in sorted(benchmarks.items())},
    }
    path.write_text(json.dumps(document, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def parse_benchmark_report(report: Mapping) -> dict[str, dict[str, float]]:
    """Extract {full benchmark name: {allocatedBytes, meanNanoseconds}} from a
    BenchmarkDotNet FULL JSON export (`--exporters json`)."""
    parsed: dict[str, dict[str, float]] = {}
    for entry in report.get("Benchmarks", []):
        name = entry.get("FullName") or f"{entry.get('Type')}.{entry.get('Method')}"
        memory = entry.get("Memory") or {}
        statistics = entry.get("Statistics") or {}
        parsed[name] = {
            "allocatedBytes": memory.get("BytesAllocatedPerOperation"),
            "meanNanoseconds": statistics.get("Mean"),
        }
    return parsed


def compare_allocations(
    baseline: Mapping[str, Mapping[str, float]],
    current: Mapping[str, Mapping[str, float]],
) -> tuple[int, list[str]]:
    """Compare CURRENT allocation against BASELINE. Zero tolerance: an increase
    is red; a decrease is a warning (the baseline is now stale), never red -
    the gate must not silently measure against a loose old number forever."""
    messages: list[str] = []
    exit_code = 0

    for name in sorted(set(baseline) | set(current)):
        if name not in current:
            messages.append(f"❌ {name}: not produced in this run (it is in the baseline - it may have been removed)")
            exit_code = 1
            continue
        if name not in baseline:
            messages.append(f"❌ {name}: not in the baseline - add it with 'gate.py perf --update'")
            exit_code = 1
            continue

        baseline_bytes = baseline[name]["allocatedBytes"]
        current_bytes = current[name]["allocatedBytes"]

        # A benchmark BenchmarkDotNet could not build or run still appears in
        # the report, with no measurement (2026-10-11: a second project of the
        # same name under .claude/worktrees). Comparing None crashed the gate.
        if current_bytes is None:
            messages.append(
                f"❌ {name}: produced no measurement - see the error in the BenchmarkDotNet output "
                "(for example a second Tracon.Benchmarks.csproj with the same name)")
            exit_code = 1
            continue

        if current_bytes > baseline_bytes:
            messages.append(
                f"❌ {name}: allocation grew ({baseline_bytes} B → {current_bytes} B, +{current_bytes - baseline_bytes} B)")
            exit_code = 1
        elif current_bytes < baseline_bytes:
            messages.append(
                f"⚠️ {name}: allocation shrank ({baseline_bytes} B → {current_bytes} B) - "
                "update the baseline: 'python3 scripts/gate.py perf --update'")
        else:
            messages.append(f"✅ {name}: {current_bytes} B")

    return exit_code, messages


def _run_benchmark_project(
    *,
    runner: Runner = subprocess.run,
    report_dir: pathlib.Path = BENCHMARK_REPORT_DIR,
) -> subprocess.CompletedProcess[str]:
    # BenchmarkDotNet writes ONE *-report-full.json PER BENCHMARK CLASS, not
    # one combined file for the whole run. A stale file from a renamed or
    # removed benchmark class must not linger and get merged into `current` -
    # the whole results directory is cleared before every run.
    if report_dir.exists():
        shutil.rmtree(report_dir)

    environment = os.environ.copy()
    environment["MSBUILDDISABLENODEREUSE"] = "1"
    return runner(
        ["dotnet", "run", "-c", "Release", "--project", str(BENCHMARK_PROJECT),
         "--", "--filter", "*", "--exporters", "json"],
        cwd=str(ROOT), env=environment, check=False)


def _benchmark_report_files(report_dir: pathlib.Path = BENCHMARK_REPORT_DIR) -> list[pathlib.Path]:
    return sorted(report_dir.glob("*-report-full.json")) if report_dir.exists() else []


def performance_gate(
    *,
    update: bool = False,
    runner: Runner = subprocess.run,
    baseline_path: pathlib.Path = BENCHMARK_BASELINE,
    report_dir: pathlib.Path = BENCHMARK_REPORT_DIR,
) -> int:
    try:
        baseline_document = {} if update else load_baseline(baseline_path)
    except BaselineError as exception:
        print(f"❌ {exception}")
        return 1

    result = _run_benchmark_project(runner=runner, report_dir=report_dir)
    if result.returncode:
        print(f"❌ The benchmark run exited with {result.returncode}")
        return result.returncode

    report_files = _benchmark_report_files(report_dir)
    if not report_files:
        print(f"❌ BenchmarkDotNet JSON report not found ({report_dir})")
        return 1

    current: dict[str, dict[str, float]] = {}
    for report_path in report_files:
        current.update(parse_benchmark_report(json.loads(report_path.read_text(encoding="utf-8"))))

    if update:
        write_baseline(current, baseline_path)
        display_path = baseline_path.relative_to(ROOT) if ROOT in baseline_path.parents else baseline_path
        print(f"✅ baseline updated: {display_path}")
        for name, entry in sorted(current.items()):
            print(f"  {name}: {entry['allocatedBytes']} B")
        return 0

    exit_code, messages = compare_allocations(baseline_document["benchmarks"], current)
    for message in messages:
        print(message)
    return exit_code
