"""Unit tests for the parallel unittest runner (`scripts/py_test_runner.py`)."""
from __future__ import annotations

import contextlib
import io
import pathlib
import tempfile
import unittest

import py_test_runner


class ParallelRunnerTests(unittest.TestCase):
    def test_passing_classes_run_in_parallel_and_exit_zero(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "alpha_test.py").write_text(
                "import unittest\n"
                "class FirstTests(unittest.TestCase):\n"
                "    def test_one(self): self.assertEqual(1 + 1, 2)\n"
                "class SecondTests(unittest.TestCase):\n"
                "    def test_two(self): self.assertTrue(True)\n",
                encoding="utf-8",
            )
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                code = py_test_runner.run_suite(root, workers=2)

        self.assertEqual(code, 0)
        self.assertIn("Ran 2 tests across 2 shards", err.getvalue())
        self.assertIn("OK", err.getvalue())

    def test_failing_class_exits_nonzero_and_prints_failure(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "beta_test.py").write_text(
                "import unittest\n"
                "class BrokenTests(unittest.TestCase):\n"
                "    def test_boom(self): self.assertEqual(1, 2)\n",
                encoding="utf-8",
            )
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                code = py_test_runner.run_suite(root, workers=1)

        self.assertEqual(code, 1)
        self.assertIn("FAILED: beta_test.BrokenTests", err.getvalue())
        self.assertIn("1 != 2", err.getvalue())

    def test_empty_directory_exits_nonzero(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                code = py_test_runner.run_suite(pathlib.Path(directory), workers=1)

        self.assertEqual(code, 1)
        self.assertIn("No tests matched", err.getvalue())

    def test_missing_directory_exits_two(self) -> None:
        err = io.StringIO()
        with contextlib.redirect_stderr(err):
            code = py_test_runner.run_suite(pathlib.Path("/nonexistent/tracon-py-runner-dir"), workers=1)

        self.assertEqual(code, 2)


if __name__ == "__main__":
    unittest.main()
