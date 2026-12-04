#!/usr/bin/env python3
"""Tracon validation gates.

The repository has several validation boundaries. This module is the single
executable source for their commands so CI, skills, and local development do
not grow subtly different copies of the same gate.

The implementation lives in ``scripts/gate_lib/``, one module per responsibility; this file is
the command line entry point and the import surface. Every name of ``gate_lib`` is readable as
``gate.<name>``, and assigning ``gate.<name>`` (a test patch) reaches the module that uses it.
"""
from __future__ import annotations

import pathlib
import sys
from collections.abc import Sequence

_SCRIPTS = str(pathlib.Path(__file__).resolve().parent)
if _SCRIPTS not in sys.path:
    sys.path.insert(0, _SCRIPTS)

import importlib  # noqa: E402

import gate_lib  # noqa: E402
from gate_lib.cli import RENAMED_COMMANDS, _run_stage, build_parser  # noqa: E402
from gate_lib.commands import PUBLIC, Extension  # noqa: E402
from gate_lib.runner import (  # noqa: E402
    GATE_ALREADY_RUNNING,
    GATE_LOCK,
    LOCKED_STAGES,
    acquire_gate_lock,
    release_gate_lock,
)

# Bound by name only: a module named like one of its functions (`scan`) must not hide it.
gate_lib.expose(__name__, (importlib.import_module(f"gate_lib.{part}") for part in (
    "constants", "commands", "vcs", "trx", "perf", "scan", "projects", "runner", "stages", "stability",
    "packages", "release", "remote", "cli",
)))


def main(argv: Sequence[str] | None = None, extension: Extension = PUBLIC) -> int:
    parser, subparsers = build_parser()
    arguments = list(sys.argv[1:] if argv is None else argv)
    requested = next((token for token in arguments if not token.startswith("-")), None)
    if requested in RENAMED_COMMANDS:
        parser.error(f"'{requested}' was renamed to '{RENAMED_COMMANDS[requested]}'")

    args = parser.parse_args(arguments)
    if args.stage in LOCKED_STAGES and not args.print_commands:
        holder = acquire_gate_lock(args.stage, GATE_LOCK)
        if holder is not None:
            print(f"❌ Another gate is running: {holder}. Two gates share `artifacts/` and break each other; "
                  f"wait for it, or stop it. The lock is {GATE_LOCK}.")
            return GATE_ALREADY_RUNNING
        try:
            return _run_stage(args, parser, subparsers, extension)
        finally:
            release_gate_lock(GATE_LOCK)
    return _run_stage(args, parser, subparsers, extension)


if __name__ == "__main__":
    sys.exit(main())
