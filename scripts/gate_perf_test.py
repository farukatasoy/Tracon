"""Tests of the allocation gate and the capacity command."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class PerformanceGateTests(unittest.TestCase):
    """`scripts/gate.py perf` - PURE Python tests of the comparison and baseline
    reading logic. The real benchmark run that needs `dotnet run` and the
    deliberate-regression run are not covered here."""

    def test_growing_allocation_turns_red_and_names_the_method_and_bytes(self):
        baseline = {"A": {"allocatedBytes": 100, "meanNanoseconds": 1.0}}
        current = {"A": {"allocatedBytes": 132, "meanNanoseconds": 1.0}}

        exit_code, messages = gate.compare_allocations(baseline, current)

        self.assertEqual(exit_code, 1)
        self.assertTrue(any("A" in message and "132" in message and "+32" in message for message in messages))

    def test_shrinking_allocation_stays_green_but_warns_to_update(self):
        baseline = {"A": {"allocatedBytes": 100, "meanNanoseconds": 1.0}}
        current = {"A": {"allocatedBytes": 80, "meanNanoseconds": 1.0}}

        exit_code, messages = gate.compare_allocations(baseline, current)

        self.assertEqual(exit_code, 0)
        self.assertTrue(any("update the baseline" in message for message in messages))

    def test_equal_allocation_passes(self):
        baseline = {"A": {"allocatedBytes": 100, "meanNanoseconds": 1.0}}
        current = {"A": {"allocatedBytes": 100, "meanNanoseconds": 1.0}}

        exit_code, _messages = gate.compare_allocations(baseline, current)

        self.assertEqual(exit_code, 0)

    def test_benchmark_missing_from_the_baseline_turns_red(self):
        exit_code, messages = gate.compare_allocations({}, {"New": {"allocatedBytes": 10, "meanNanoseconds": 1.0}})

        self.assertEqual(exit_code, 1)
        self.assertTrue(any("New" in message and "not in the baseline" in message for message in messages))

    def test_benchmark_that_produced_no_measurement_turns_red_with_a_clear_message(self):
        # 2026-10-11: when BenchmarkDotNet found a second .csproj with the same name
        # (a copy of the repository inside the tree, such as a git worktree) it could not produce
        # the boilerplate; the report carried `BytesAllocatedPerOperation: null` and the gate
        # crashed with a TypeError instead of a meaningful message.
        report = {"Benchmarks": [{"FullName": "A", "Statistics": None,
                                  "Memory": {"BytesAllocatedPerOperation": None}}]}
        current = gate.parse_benchmark_report(report)

        exit_code, messages = gate.compare_allocations({"A": {"allocatedBytes": 24, "meanNanoseconds": 1.0}}, current)

        self.assertEqual(exit_code, 1)
        self.assertTrue(any("A" in message and "produced no measurement" in message for message in messages))

    def test_benchmark_not_produced_in_this_run_turns_red(self):
        exit_code, messages = gate.compare_allocations({"Old": {"allocatedBytes": 10, "meanNanoseconds": 1.0}}, {})

        self.assertEqual(exit_code, 1)
        self.assertTrue(any("Old" in message and "not produced" in message for message in messages))

    def test_missing_baseline_file_gives_a_clear_error(self):
        with tempfile.TemporaryDirectory() as directory:
            missing = pathlib.Path(directory) / "does-not-exist.json"

            with self.assertRaises(gate.BaselineError):
                gate.load_baseline(missing)

    def test_malformed_baseline_file_gives_a_clear_error(self):
        with tempfile.TemporaryDirectory() as directory:
            path = pathlib.Path(directory) / "baseline.json"
            path.write_text("{ this is not valid json", encoding="utf-8")

            with self.assertRaises(gate.BaselineError):
                gate.load_baseline(path)

    def test_baseline_without_the_benchmarks_key_gives_a_clear_error(self):
        with tempfile.TemporaryDirectory() as directory:
            path = pathlib.Path(directory) / "baseline.json"
            path.write_text('{"somethingElse": true}', encoding="utf-8")

            with self.assertRaises(gate.BaselineError):
                gate.load_baseline(path)

    def test_allocation_and_duration_are_extracted_from_the_benchmarkdotnet_json_report(self):
        report = {
            "Benchmarks": [
                {
                    "FullName": "Tracon.Benchmarks.RunEventWriterBenchmarks.AppendEvent",
                    "Memory": {"BytesAllocatedPerOperation": 176},
                    "Statistics": {"Mean": 123.4},
                },
            ],
        }

        parsed = gate.parse_benchmark_report(report)

        self.assertEqual(
            parsed["Tracon.Benchmarks.RunEventWriterBenchmarks.AppendEvent"],
            {"allocatedBytes": 176, "meanNanoseconds": 123.4})

    def test_reports_of_several_benchmark_classes_are_merged(self):
        """BenchmarkDotNet writes a separate *-report-full.json for EVERY benchmark CLASS,
        not a single file for the whole run - both must be read."""
        with tempfile.TemporaryDirectory() as directory:
            report_dir = pathlib.Path(directory) / "results"
            report_dir.mkdir()
            (report_dir / "A-report-full.json").write_text(json.dumps({
                "Benchmarks": [{"FullName": "A.M", "Memory": {"BytesAllocatedPerOperation": 1}, "Statistics": {"Mean": 1.0}}],
            }), encoding="utf-8")
            (report_dir / "B-report-full.json").write_text(json.dumps({
                "Benchmarks": [{"FullName": "B.M", "Memory": {"BytesAllocatedPerOperation": 2}, "Statistics": {"Mean": 2.0}}],
            }), encoding="utf-8")

            found = gate._benchmark_report_files(report_dir)

        self.assertEqual([path.name for path in found], ["A-report-full.json", "B-report-full.json"])

    def test_baseline_write_and_read_round_trip(self):
        with tempfile.TemporaryDirectory() as directory:
            path = pathlib.Path(directory) / "baseline.json"
            benchmarks = {"A": {"allocatedBytes": 42, "meanNanoseconds": 3.5}}

            gate.write_baseline(benchmarks, path)
            loaded = gate.load_baseline(path)

        self.assertEqual(loaded["benchmarks"], benchmarks)

    def _write_report(self, report_dir: pathlib.Path, file_name: str, full_name: str, allocated_bytes: int) -> None:
        report_dir.mkdir(parents=True, exist_ok=True)
        (report_dir / file_name).write_text(json.dumps({
            "Benchmarks": [{
                "FullName": full_name,
                "Memory": {"BytesAllocatedPerOperation": allocated_bytes},
                "Statistics": {"Mean": 1.0},
            }],
        }), encoding="utf-8")

    def test_performance_gate_returns_the_exit_code_of_a_failing_dotnet_run(self):
        """The orchestration function itself was never tested, only the pure
        comparison logic. `runner` can already be injected - the same pattern as in
        the `run_commands` tests."""
        with tempfile.TemporaryDirectory() as directory:
            baseline_path = pathlib.Path(directory) / "baseline.json"
            gate.write_baseline({"A": {"allocatedBytes": 1, "meanNanoseconds": 1.0}}, baseline_path)
            runner = mock.Mock(return_value=mock.Mock(returncode=1))

            exit_code = gate.performance_gate(
                runner=runner,
                baseline_path=baseline_path,
                report_dir=pathlib.Path(directory) / "results")

        self.assertEqual(exit_code, 1)
        runner.assert_called_once()

    def test_performance_gate_gives_a_clear_error_when_no_report_is_produced(self):
        with tempfile.TemporaryDirectory() as directory:
            baseline_path = pathlib.Path(directory) / "baseline.json"
            gate.write_baseline({"A": {"allocatedBytes": 1, "meanNanoseconds": 1.0}}, baseline_path)
            runner = mock.Mock(return_value=mock.Mock(returncode=0))

            exit_code = gate.performance_gate(
                runner=runner,
                baseline_path=baseline_path,
                report_dir=pathlib.Path(directory) / "results")

        self.assertEqual(exit_code, 1)

    def test_performance_gate_compares_end_to_end_without_running_a_real_dotnet(self):
        with tempfile.TemporaryDirectory() as directory:
            baseline_path = pathlib.Path(directory) / "baseline.json"
            report_dir = pathlib.Path(directory) / "results"
            gate.write_baseline({"A.M": {"allocatedBytes": 100, "meanNanoseconds": 1.0}}, baseline_path)

            def fake_runner(*args, **kwargs):
                self._write_report(report_dir, "A-report-full.json", "A.M", 132)
                return mock.Mock(returncode=0)

            exit_code = gate.performance_gate(
                runner=fake_runner, baseline_path=baseline_path, report_dir=report_dir)

        self.assertEqual(exit_code, 1)

    def test_performance_gate_update_writes_the_baseline(self):
        with tempfile.TemporaryDirectory() as directory:
            baseline_path = pathlib.Path(directory) / "baseline.json"
            report_dir = pathlib.Path(directory) / "results"

            def fake_runner(*args, **kwargs):
                self._write_report(report_dir, "A-report-full.json", "A.M", 55)
                return mock.Mock(returncode=0)

            exit_code = gate.performance_gate(
                update=True, runner=fake_runner, baseline_path=baseline_path, report_dir=report_dir)
            written = gate.load_baseline(baseline_path)

        self.assertEqual(exit_code, 0)
        self.assertEqual(written["benchmarks"]["A.M"]["allocatedBytes"], 55)


class CapacityCommandTests(unittest.TestCase):
    """Capacity measurement is NOT a GATE."""

    def test_capacity_command_is_not_added_to_the_closing(self):
        # 🚨 If a heavy load run leaks into the standard closing, every change takes hours
        # and the gates stop being run.
        commands = [c.display for c in gate.closing_commands("abc123", site=True, performance=True)]

        self.assertFalse(any("capacity" in command for command in commands))

    def test_capacity_command_is_not_added_to_the_inner_loop_either(self):
        commands = [c.display for c in gate.inner_loop_commands(["src/Tracon.Core/Foo.cs"])]

        self.assertFalse(any("capacity" in command for command in commands))

    def test_capacity_requires_an_exact_version(self):
        with contextlib.redirect_stdout(io.StringIO()) as output:
            code = gate.capacity_measurement("smoke", "*-*", pathlib.Path("/tmp/capacity-test"))

        self.assertEqual(code, 1)
        self.assertIn("exact", output.getvalue())

    def test_capacity_rejects_an_unknown_profile(self):
        with contextlib.redirect_stdout(io.StringIO()) as output:
            code = gate.capacity_measurement("absent", "1.0.0", pathlib.Path("/tmp/capacity-test"))

        self.assertEqual(code, 1)
        self.assertIn("does not exist", output.getvalue())


if __name__ == "__main__":
    unittest.main()
