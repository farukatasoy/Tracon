"""Tests of the `gate.py` facade over `scripts/gate_lib/`: every name is readable, a patch reaches the parts."""
from __future__ import annotations

import importlib.util
import pathlib
import sys
import tempfile
import types
import unittest
from unittest import mock

from gate_test_support import gate

import gate_lib


class GateFacadeTests(unittest.TestCase):
    """`gate_lib.expose`: the contract `gate.<name>` keeps for CI, tooling and tests."""

    def test_no_two_parts_hold_different_objects_under_one_name(self):
        # A patch reaches only the parts that hold the facade's object: a part with its own `ROOT`
        # would keep the real value under a patched `gate.ROOT`, and its test would touch the repo.
        seen: dict[str, tuple[str, object]] = {}
        clashes = []
        for part in gate._FACADE_PARTS:
            for name, value in vars(part).items():
                if name.startswith("__"):
                    continue
                if name in seen and seen[name][1] is not value:
                    clashes.append(f"{name}: {seen[name][0]} and {part.__name__}")
                seen.setdefault(name, (part.__name__, value))
        self.assertEqual(clashes, [])

    def test_every_name_of_every_part_is_on_the_facade(self):
        for part in gate._FACADE_PARTS:
            for name, value in vars(part).items():
                if not name.startswith("__"):
                    self.assertIs(getattr(gate, name), value, f"{part.__name__}.{name}")

    def test_a_patch_on_the_facade_reaches_the_part_that_uses_it_and_is_restored(self):
        stages = sys.modules["gate_lib.stages"]
        original = stages.run_commands
        with mock.patch.object(gate, "run_commands") as patched:
            self.assertIs(stages.run_commands, patched)
            self.assertIs(sys.modules["gate_lib.runner"].run_commands, patched)
        self.assertIs(stages.run_commands, original)
        self.assertIs(gate.run_commands, original)

    def test_a_name_held_with_another_object_is_not_rebound(self):
        part = types.ModuleType("probe_part")
        part.ROOT = pathlib.Path("elsewhere")
        facade = types.ModuleType("probe_facade")
        facade.ROOT = pathlib.Path("here")
        sys.modules["probe_facade"] = facade
        try:
            gate_lib.expose("probe_facade", (part,))
            facade.ROOT = pathlib.Path("patched")
            self.assertEqual(part.ROOT, pathlib.Path("elsewhere"))
        finally:
            del sys.modules["probe_facade"]

    def test_an_entry_run_by_path_without_registration_is_refused_with_the_reason(self):
        with tempfile.TemporaryDirectory() as directory:
            entry = pathlib.Path(directory) / "unregistered_entry.py"
            entry.write_text("import gate_lib\ngate_lib.expose(__name__, ())\n", encoding="utf-8")
            spec = importlib.util.spec_from_file_location("unregistered_entry", entry)
            module = importlib.util.module_from_spec(spec)
            with self.assertRaisesRegex(ImportError, r"sys\.modules"):
                spec.loader.exec_module(module)


if __name__ == "__main__":
    unittest.main()
