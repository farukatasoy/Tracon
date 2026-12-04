#!/usr/bin/env python3
"""Run unittest suites in parallel across worker processes.

Standard `python3 -m unittest discover` executes every test serially on one CPU core.
Suites with many subprocess-heavy tests spend minutes waiting on a single thread while
the other cores sit idle. This runner discovers the same test modules, shards classes
without custom `setUpClass`/`tearDownClass` into small method chunks so large classes
do not create a straggler tail, and runs every shard in a `ProcessPoolExecutor`.

The exit code is 0 only when at least one test ran and every test passed. Every failure,
error, and unexpected success prints its full traceback.
"""
from __future__ import annotations

import argparse
import concurrent.futures
import contextlib
import fnmatch
import importlib
import io
import os
import pathlib
import sys
import time
import unittest
from collections.abc import Sequence

DEFAULT_MAX_WORKERS = 8
SHARD_METHOD_CHUNK = 4


def _has_class_fixture(cls: type[unittest.TestCase]) -> bool:
    return (
        cls.setUpClass.__func__ is not unittest.TestCase.setUpClass.__func__  # type: ignore[attr-defined]
        or cls.tearDownClass.__func__ is not unittest.TestCase.tearDownClass.__func__  # type: ignore[attr-defined]
    )


def _iter_tests(suite: unittest.TestSuite) -> list[unittest.TestCase]:
    found: list[unittest.TestCase] = []
    for item in suite:
        if isinstance(item, unittest.TestSuite):
            found.extend(_iter_tests(item))
        else:
            found.append(item)
    return found


def _discover_tasks(
    start_dir: pathlib.Path, pattern: str,
) -> list[tuple[str, str, tuple[str, ...]]]:
    """Return `(module_name, qualname, method_names)` work items."""
    resolved = start_dir.resolve()
    inserted = False
    if str(resolved) not in sys.path:
        sys.path.insert(0, str(resolved))
        inserted = True
    try:
        loader = unittest.TestLoader()
        tasks: list[tuple[str, str, tuple[str, ...]]] = []
        for entry in sorted(resolved.iterdir()):
            if not entry.is_file() or not fnmatch.fnmatch(entry.name, pattern):
                continue
            if not entry.name.endswith(".py"):
                continue
            module_name = entry.stem
            module = importlib.import_module(module_name)
            suite = loader.loadTestsFromModule(module)
            by_class: dict[type[unittest.TestCase], list[str]] = {}
            for test in _iter_tests(suite):
                cls = test.__class__
                if cls.__module__ != module_name:
                    continue
                by_class.setdefault(cls, []).append(test._testMethodName)
            for cls, methods in sorted(by_class.items(), key=lambda kv: kv[0].__qualname__):
                if _has_class_fixture(cls) or len(methods) <= SHARD_METHOD_CHUNK:
                    tasks.append((module_name, cls.__qualname__, tuple(methods)))
                else:
                    for offset in range(0, len(methods), SHARD_METHOD_CHUNK):
                        chunk = tuple(methods[offset:offset + SHARD_METHOD_CHUNK])
                        tasks.append((module_name, cls.__qualname__, chunk))
        # Longest-first heuristic: launch bigger shards first.
        tasks.sort(key=lambda item: (-len(item[2]), item[0], item[1]))
        return tasks
    finally:
        if inserted:
            try:
                sys.path.remove(str(resolved))
            except ValueError:
                pass


def _run_task(
    start_dir_str: str, module_name: str, qualname: str, methods: tuple[str, ...],
) -> tuple[str, int, int, int, int, str]:
    """Execute one shard of a TestCase class in an isolated worker process."""
    if start_dir_str not in sys.path:
        sys.path.insert(0, start_dir_str)
    module = importlib.import_module(module_name)
    target: object = module
    for part in qualname.split("."):
        target = getattr(target, part)
    suite = unittest.TestSuite(target(name) for name in methods)  # type: ignore[operator]
    stream = io.StringIO()
    runner = unittest.TextTestRunner(stream=stream, verbosity=1)
    with contextlib.redirect_stdout(stream):
        result = runner.run(suite)
    label = f"{module_name}.{qualname}"
    output = stream.getvalue() if not result.wasSuccessful() else ""
    return (
        label,
        result.testsRun,
        len(result.failures),
        len(result.errors),
        len(result.skipped),
        output,
    )


def run_suite(
    start_dir: pathlib.Path,
    pattern: str = "*_test.py",
    workers: int | None = None,
) -> int:
    """Discover and execute matching unittest modules in parallel."""
    resolved = start_dir.resolve()
    if not resolved.is_dir():
        print(f"Test directory not found: {start_dir}", file=sys.stderr)
        return 2

    started = time.monotonic()
    tasks = _discover_tasks(resolved, pattern)
    if not tasks:
        print(f"No tests matched '{pattern}' in {start_dir}", file=sys.stderr)
        return 1

    cpu_count = os.cpu_count() or 1
    max_workers = max(1, min(workers or min(DEFAULT_MAX_WORKERS, cpu_count), len(tasks)))
    total_run = 0
    total_failures = 0
    total_errors = 0
    total_skipped = 0
    failed_outputs: list[tuple[str, str]] = []

    if max_workers == 1:
        results = [_run_task(str(resolved), mod, cls, methods) for mod, cls, methods in tasks]
    else:
        with concurrent.futures.ProcessPoolExecutor(max_workers=max_workers) as pool:
            futures = [
                pool.submit(_run_task, str(resolved), mod, cls, methods)
                for mod, cls, methods in tasks
            ]
            results = [future.result() for future in futures]

    for label, ran, failures, errors, skipped, output in results:
        total_run += ran
        total_failures += failures
        total_errors += errors
        total_skipped += skipped
        if output:
            failed_outputs.append((label, output))

    elapsed = time.monotonic() - started
    for label, output in failed_outputs:
        print(f"=== FAILED: {label} ===", file=sys.stderr)
        print(output, file=sys.stderr)

    status = "OK" if not failed_outputs else f"FAILED (failures={total_failures}, errors={total_errors})"
    skipped_note = f" (skipped={total_skipped})" if total_skipped else ""
    print(
        f"Ran {total_run} tests across {len(tasks)} shards in {elapsed:.2f}s "
        f"({max_workers} workers) — {status}{skipped_note}",
        file=sys.stderr,
    )
    if total_run == 0 or failed_outputs:
        return 1
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("-s", "--start-directory", required=True, help="directory to discover tests in")
    parser.add_argument("-p", "--pattern", default="*_test.py", help="filename glob pattern (default: *_test.py)")
    parser.add_argument("--workers", type=int, default=None, help="maximum parallel worker processes")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    return run_suite(pathlib.Path(args.start_directory), pattern=args.pattern, workers=args.workers)


if __name__ == "__main__":
    sys.exit(main())
