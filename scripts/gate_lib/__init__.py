"""Implementation modules of ``scripts/gate.py``.

``gate.py`` is the one executable entry point and the one import surface: CI, local tooling and
tests keep writing ``gate.<name>``. The code lives here, one module per responsibility, and the
modules depend on each other in one direction only::

    constants -> commands, vcs, trx, perf -> scan, projects -> runner -> stages, stability
    -> packages -> release, remote -> cli -> gate.py

``expose`` binds an entry module to these parts: every name of every part is readable on the
entry module, and assigning a name on the entry module (``mock.patch.object(gate, ...)``, or a
plain assignment) rebinds it in every part that holds the same object. Without that second half
a patched ``gate.run_commands`` would no longer reach ``stages``, which imported its own binding.
"""
from __future__ import annotations

import sys
import types
from collections.abc import Iterable

_MISSING = object()


class _FacadeModule(types.ModuleType):
    """A module whose assignments also reach the implementation modules that share the binding."""

    def __setattr__(self, name: str, value: object) -> None:
        previous = self.__dict__.get(name, _MISSING)
        super().__setattr__(name, value)
        if previous is _MISSING:
            return
        for part in self.__dict__.get("_FACADE_PARTS", ()):
            namespace = vars(part)
            # Only the same object is rebound: a part that holds another value under the same
            # name means something else by it.
            if namespace.get(name, _MISSING) is previous:
                setattr(part, name, value)


def expose(entry_name: str, parts: Iterable[types.ModuleType]) -> None:
    """Make ``sys.modules[entry_name]`` the facade of ``parts`` (see the module docstring)."""
    entry = sys.modules.get(entry_name)
    if entry is None:
        raise ImportError(
            f"{entry_name} must be in sys.modules before it runs: a loader that executes it by path "
            "registers it first (sys.modules[spec.name] = module), as the import system does.")
    namespace = vars(entry)
    parts = tuple(parts)
    for part in parts:
        for name, value in vars(part).items():
            if not name.startswith("__"):
                namespace.setdefault(name, value)
    namespace["_FACADE_PARTS"] = parts
    entry.__class__ = _FacadeModule
