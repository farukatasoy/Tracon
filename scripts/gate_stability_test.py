"""Tests of the stability comparison and the stability run."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class StabilityComparisonTests(unittest.TestCase):
    """Numbers at the threshold: green just inside, red just outside. Result identity and exit-code precedence."""

    # --- thresholds ------------------------------------------------------------------

    def test_thresholds_only_tighten(self):
        # Pins today's values so that a loosening cannot go unnoticed (the rule stated in the gate.py comment).
        self.assertLessEqual(gate.STABILITY_TEST_FLOOR_MS, 200)
        self.assertLessEqual(gate.STABILITY_TEST_MEDIAN_FACTOR, 1)
        self.assertLessEqual(gate.STABILITY_MODULE_WALL_PERCENT, 15)
        self.assertLessEqual(gate.STABILITY_MODULE_WALL_FLOOR_MS, 200)
        self.assertGreaterEqual(gate.STABILITY_DEFAULT_REPEAT, 5)

    def test_exit_codes_are_distinct_and_the_time_has_none(self):
        codes = {
            gate.STABILITY_RESULT_EXIT_CODE, gate.STABILITY_USAGE_EXIT_CODE,
            gate.STABILITY_RUN_TIMEOUT_EXIT_CODE, gate.STABILITY_LAUNCH_EXIT_CODE}

        self.assertEqual(len(codes), 4)
        self.assertEqual(gate.STABILITY_RESULT_EXIT_CODE, 92)

    def test_module_wall_spread_passes_at_exactly_15_percent_and_is_red_just_above(self):
        inside, percent = gate.wall_spread_exceeded([100.0, 115.0, 108.0])
        outside, _ = gate.wall_spread_exceeded([100.0, 115.001])

        self.assertFalse(inside)
        self.assertEqual(percent, 15.0)
        self.assertTrue(outside)

    def test_module_wall_spread_relies_on_the_200_ms_floor_for_a_short_module(self):
        # In a 0.5 s module 15% = 75 ms: timer noise. The floor is 200 ms.
        self.assertFalse(gate.wall_spread_exceeded([0.5, 0.7])[0])
        self.assertTrue(gate.wall_spread_exceeded([0.5, 0.701])[0])
        self.assertFalse(gate.wall_spread_exceeded([0.5, 0.58])[0], "16% but 80 ms: below the floor")

    def test_module_wall_spread_is_decided_by_the_percentage_for_a_long_module_not_the_floor(self):
        self.assertFalse(gate.wall_spread_exceeded([400.0, 460.0])[0])
        self.assertTrue(gate.wall_spread_exceeded([400.0, 460.1])[0])

    def test_test_duration_spread_passes_at_the_200_ms_floor_and_is_red_just_above(self):
        inside = gate.duration_spreads([_module_run(tests={"N.T": (10, "Passed")}), _module_run(order=2, tests={"N.T": (210, "Passed")})])
        outside = gate.duration_spreads([_module_run(tests={"N.T": (10, "Passed")}), _module_run(order=2, tests={"N.T": (211, "Passed")})])

        self.assertEqual((inside[0].span_ms, inside[0].allowed_ms, inside[0].exceeded), (200, 200, False))
        self.assertTrue(outside[0].exceeded)

    def test_test_duration_spread_passes_at_one_times_the_median_and_is_red_just_above(self):
        def spreads(*durations):
            return gate.duration_spreads(
                [_module_run(order=i + 1, tests={"N.T": (duration, "Passed")}) for i, duration in enumerate(durations)])

        self.assertFalse(spreads(500, 1000, 1500)[0].exceeded, "spread 1000 = median 1000")
        self.assertTrue(spreads(500, 1000, 1501)[0].exceeded)

    def test_test_duration_is_compared_only_for_tests_measured_in_every_run(self):
        runs = [
            _module_run(tests={"N.A": (10, "Passed"), "N.Only1": (9999, "Passed")}),
            _module_run(order=2, tests={"N.A": (20, "Passed")}),
        ]

        self.assertEqual([spread.name for spread in gate.duration_spreads(runs)], ["N.A"])

    # --- duration verdict -------------------------------------------------------------

    def test_a_drifting_single_test_duration_gives_the_module_the_time_verdict_and_names_the_test(self):
        runs = [
            _module_run(order=1, tests={"N.A": (100, "Passed"), "N.Slow": (100, "Passed")}),
            _module_run(order=2, tests={"N.A": (100, "Passed"), "N.Slow": (900, "Passed")}),
            _module_run(order=3, tests={"N.A": (100, "Passed"), "N.Slow": (100, "Passed")}),
        ]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "time")
        self.assertEqual(comparison.result_problems, [])
        self.assertEqual(len(comparison.time_problems), 1)
        self.assertIn("N.Slow", comparison.time_problems[0])
        self.assertIn("800 ms > 200 ms", comparison.time_problems[0])
        self.assertEqual(comparison.worst_test.name, "N.Slow")
        self.assertEqual(gate.stability_exit_code([comparison]), 0)

    def test_a_drifting_module_wall_time_gives_the_time_verdict(self):
        runs = [_module_run(order=1, wall=100.0), _module_run(order=2, wall=116.0), _module_run(order=3, wall=101.0)]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "time")
        self.assertIn("module wall time", comparison.time_problems[0])
        self.assertEqual(comparison.wall_spread_percent, 16.0)

    def test_durations_within_the_limit_are_green(self):
        runs = [_module_run(order=1, wall=100.0), _module_run(order=2, wall=114.0), _module_run(order=3, wall=103.0)]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "green")
        self.assertEqual(gate.stability_exit_code([comparison]), 0)

    def test_duration_of_a_cpu_pressured_run_is_reported_but_not_counted_red(self):
        runs = [
            _module_run(order=1, wall=100.0), _module_run(order=2, wall=102.0), _module_run(order=3, wall=101.0),
            _module_run(order=4, pressure=True, wall=300.0, tests={"N.A": (5000, "Passed"), "N.B": (50, "Passed")}),
        ]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "green")
        self.assertEqual(comparison.judged_runs, 3)
        self.assertEqual(comparison.pressured_wall_seconds, (300.0,))
        self.assertEqual(comparison.pressured_runs, 1)

    def test_fewer_than_two_clean_runs_without_pressure_skips_the_time_comparison_and_adds_a_note(self):
        runs = [_module_run(order=1), _module_run(order=2, pressure=True, wall=500.0)]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "green")
        self.assertIn("time could not be compared", comparison.notes[0])

    # --- result identity ------------------------------------------------------------------

    def test_a_test_missing_in_one_run_is_a_result_red_and_names_the_test(self):
        runs = [
            _module_run(order=1), _module_run(order=2, tests={"N.A": (100, "Passed")}), _module_run(order=3),
        ]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "result")
        self.assertEqual(len(comparison.result_problems), 1)
        self.assertIn("N.B — result changed", comparison.result_problems[0])
        self.assertIn("run 2: missing", comparison.result_problems[0])

    def test_an_extra_test_in_one_run_is_a_result_red(self):
        runs = [
            _module_run(order=1), _module_run(order=2, tests={"N.A": (100, "Passed"), "N.B": (50, "Passed"), "N.New": (1, "Passed")}),
        ]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "result")
        self.assertIn("N.New", comparison.result_problems[0])

    def test_a_test_whose_result_changed_is_named_and_the_result_red_overrides_the_time_red(self):
        runs = [
            _module_run(order=1, tests={"N.A": (100, "Passed"), "N.B": (50, "Passed")}),
            _module_run(order=2, tests={"N.A": (100, "Passed"), "N.B": (900, "Failed")}),
        ]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "result")
        self.assertIn("N.B — result changed (run 1: Passed, run 2: Failed)", comparison.result_problems[0])
        self.assertEqual(gate.stability_exit_code([comparison]), gate.STABILITY_RESULT_EXIT_CODE)

    def test_a_test_failing_in_every_run_is_also_a_result_red(self):
        runs = [_module_run(order=i, tests={"N.A": (100, "Failed"), "N.B": (50, "Passed")}, exit_code=2) for i in (1, 2, 3)]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "result")
        self.assertEqual(comparison.result_problems, ["N.A — failed in every run (Failed)"])

    def test_a_skipped_test_that_is_skipped_in_every_run_has_the_same_result(self):
        runs = [_module_run(order=i, tests={"N.A": (0, "NotExecuted"), "N.B": (50, "Passed")}) for i in (1, 2)]

        self.assertEqual(gate.compare_module("M", runs).verdict, "green")

    def test_a_skipped_test_that_runs_in_one_run_has_a_changed_result(self):
        runs = [
            _module_run(order=1, tests={"N.A": (0, "NotExecuted")}),
            _module_run(order=2, tests={"N.A": (10, "Passed")}),
        ]

        self.assertEqual(gate.compare_module("M", runs).verdict, "result")

    def test_non_zero_exit_code_without_a_failure_in_the_report_is_a_result_red(self):
        runs = [_module_run(order=1), _module_run(order=2, exit_code=8)]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "result")
        self.assertIn("run 2: exit code 8", comparison.result_problems[0])

    def test_a_run_without_a_report_is_a_result_red(self):
        runs = [_module_run(order=1), _module_run(order=2, exit_code=1, wall=None, tests={}, problem="the TRX report is missing or unreadable (exit 1)")]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "result")
        self.assertIn("run 2: the TRX report is missing", comparison.result_problems[0])

    def test_a_result_change_in_a_cpu_pressured_run_is_red(self):
        runs = [
            _module_run(order=1), _module_run(order=2),
            _module_run(order=3, pressure=True, tests={"N.A": (100, "Passed"), "N.B": (50, "Failed")}, exit_code=2),
        ]

        comparison = gate.compare_module("M", runs)

        self.assertEqual(comparison.verdict, "result")
        self.assertIn("N.B", comparison.result_problems[0])

    def test_same_named_theory_rows_are_compared_as_a_multiset(self):
        same = _module_run(order=1)
        same_two_rows = dataclasses.replace(same, outcomes={"N.A": ("Passed", "Passed"), "N.B": ("Passed",)})
        missing_row = dataclasses.replace(same, index=2, outcomes={"N.A": ("Passed",), "N.B": ("Passed",)})

        self.assertEqual(gate.compare_module("M", [same_two_rows, missing_row]).verdict, "result")

    # --- exit-code precedence ----------------------------------------------------------------

    def test_a_result_problem_gives_92_and_a_time_problem_alone_gives_zero(self):
        green = gate.compare_module("Y", [_module_run("Y", 1), _module_run("Y", 2)])
        duration = gate.compare_module("S", [_module_run("S", 1, wall=100.0), _module_run("S", 2, wall=200.0)])
        result = gate.compare_module("R", [_module_run("R", 1), _module_run("R", 2, tests={"N.A": (1, "Failed")}, exit_code=2)])

        self.assertEqual(gate.stability_exit_code([green]), 0)
        self.assertEqual(gate.stability_exit_code([green, duration]), 0)
        self.assertEqual(gate.stability_exit_code([green, result]), gate.STABILITY_RESULT_EXIT_CODE)
        self.assertEqual(gate.stability_exit_code([duration, result]), gate.STABILITY_RESULT_EXIT_CODE)
        self.assertEqual(gate.stability_exit_code([result, duration]), gate.STABILITY_RESULT_EXIT_CODE)

    # --- order evidence -----------------------------------------------------------------------

    def test_order_similarity_is_one_for_the_same_order_and_zero_for_the_reverse(self):
        self.assertEqual(gate.order_similarity(["a", "b", "c", "d"], ["a", "b", "c", "d"]), 1.0)
        self.assertEqual(gate.order_similarity(["a", "b", "c", "d"], ["d", "c", "b", "a"]), 0.0)
        self.assertEqual(gate.order_similarity(["a", "b", "c"], ["a", "c", "b"]), 0.5)
        self.assertIsNone(gate.order_similarity(["a"], ["a"]))
        self.assertIsNone(gate.order_similarity(["a", "b"], ["x", "y"]))

    def test_a_shuffled_module_with_the_same_start_order_gets_a_no_effect_note(self):
        tests = {f"N.T{i:02d}": (10, "Passed") for i in range(30)}
        runs = [_module_run(order=1, tests=tests), _module_run(order=2, tests=tests)]

        with_shuffle = gate.compare_module("M", runs, shuffled=True)
        without_shuffle = gate.compare_module("M", runs, shuffled=False)

        self.assertTrue(any("no visible effect" in not_ for not_ in with_shuffle.notes))
        self.assertFalse(any("no visible effect" in not_ for not_ in without_shuffle.notes))

    def test_no_no_effect_note_when_the_start_order_really_changed(self):
        names = [f"N.T{i:02d}" for i in range(30)]
        tests = {name: (10, "Passed") for name in names}
        runs = [
            _module_run(order=1, tests=tests, start_order=names),
            _module_run(order=2, tests=tests, start_order=names[::-1]),
        ]

        comparison = gate.compare_module("M", runs, shuffled=True)

        self.assertEqual(comparison.order_similarity, [0.0])
        self.assertEqual(comparison.notes, [])

    def test_no_order_note_for_a_short_module(self):
        runs = [_module_run(order=1), _module_run(order=2)]

        self.assertEqual(gate.compare_module("M", runs, shuffled=True).notes, [])

    # --- TRX reading -----------------------------------------------------------------------------

    def test_trx_report_reads_duration_result_and_start_order(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = pathlib.Path(directory)
            _write_run_trx(folder, {"N.B": (1500, "Passed"), "N.A": (20, "Failed")}, wall_seconds=12.5)

            report = gate.read_module_report(folder)

        self.assertEqual(report.wall_seconds, 12.5)
        self.assertEqual(report.durations_ms, {"N.B": 1500, "N.A": 20})
        self.assertEqual(report.outcomes, {"N.B": ("Passed",), "N.A": ("Failed",)})
        self.assertEqual(report.order, ("N.B", "N.A"))

    def test_trx_report_keeps_the_longest_duration_and_all_results_of_same_named_rows(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = pathlib.Path(directory)
            (folder / "result.trx").write_text(
                '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>'
                '<UnitTestResult testName="N.T" duration="00:00:00.1000000" outcome="Passed" />'
                '<UnitTestResult testName="N.T" duration="00:00:00.3000000" outcome="Failed" />'
                "</Results></TestRun>", encoding="utf-8")

            report = gate.read_module_report(folder)

        self.assertEqual(report.durations_ms, {"N.T": 300})
        self.assertEqual(report.outcomes, {"N.T": ("Failed", "Passed")})
        self.assertIsNone(report.wall_seconds)
        self.assertEqual(report.order, ())

    def test_trx_report_missing_or_malformed_gives_none(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = pathlib.Path(directory)
            self.assertIsNone(gate.read_module_report(folder))
            self.assertIsNone(gate.read_module_report(folder / "absent"))
            (folder / "result.trx").write_text("<TestRun", encoding="utf-8")
            self.assertIsNone(gate.read_module_report(folder))


class StabilityRunTests(unittest.TestCase):
    """`stability_check`: end to end with a fake runner that writes synthetic TRX; no dotnet is called."""

    def setUp(self):
        self._temp_dir = tempfile.TemporaryDirectory()
        self.addCleanup(self._temp_dir.cleanup)
        self.root = pathlib.Path(self._temp_dir.name)
        self.events: list[str] = []
        self.calls: list[list[str]] = []
        self._lock = threading.Lock()

    CORE = gate.StabilityUnit(
        "Tracon.Core.UnitTests", "release_net10.0", "core", None, pathlib.Path("/b/Tracon.Core.UnitTests"))
    LIGHT = gate.StabilityUnit("Tracon.Voice.UnitTests", "release", "light", None, pathlib.Path("/b/Tracon.Voice.UnitTests"))
    HEAVY = gate.StabilityUnit(
        "Tracon.AspNetCore.FunctionalTests", "release", "heavy", "b", pathlib.Path("/b/Tracon.AspNetCore.FunctionalTests"))
    DEFAULT_TESTS = {"N.A": (100, "Passed"), "N.B": (50, "Passed")}

    def _runner(self, behavior=None):
        """`behavior(project, run_number)` -> None (default) | dict | (exit code, dict | None, wall_s)."""
        def fake_run(args, **kwargs):
            folder = pathlib.Path(args[args.index("--results-directory") + 1])
            project = pathlib.Path(args[0]).name
            run_number = int(folder.parent.name.removeprefix("run-"))
            with self._lock:
                self.calls.append(list(args))
                self.events.append(f"{project} run {run_number}")
            result = behavior(project, run_number) if behavior else None
            exit_code, tests, wall = 0, self.DEFAULT_TESTS, 10.0
            if isinstance(result, dict):
                tests = result
            elif result is not None:
                exit_code, tests, wall = result
            if tests is not None:
                _write_run_trx(folder, tests, wall)
            return mock.Mock(returncode=exit_code)
        return fake_run

    def _execute(self, units, repeat=5, behavior=None, **options):
        factory = options.pop("burner_factory", lambda count: _FakeBurner(count, self.events))
        report = self.root / "reports"
        with contextlib.redirect_stdout(io.StringIO()) as screen:
            code = gate.stability_check(
                units, repeat, root=self.root, runner=self._runner(behavior), burner_factory=factory,
                report_directory=report, measurement_path=self.root / "measurement.jsonl", stamp="20261109T000000Z",
                cpu_count=8, **options)
        return types.SimpleNamespace(code=code, screen=screen.getvalue(), report=report)

    def _report_json(self, result):
        return json.loads((result.report / "20261109T000000Z.json").read_text(encoding="utf-8"))

    # --- green path, command shape, order ---------------------------------------------------------

    def test_same_result_and_duration_is_green_exit_zero_and_writes_the_report_and_measurement_line(self):
        result = self._execute([self.CORE, self.LIGHT, self.HEAVY])

        self.assertEqual(result.code, 0)
        self.assertEqual(len(self.calls), 15)
        report = self._report_json(result)
        self.assertEqual(report["exit_code"], 0)
        self.assertEqual(report["repeat"], 5)
        self.assertEqual(
            sorted(report["modules"]),
            ["Tracon.AspNetCore.FunctionalTests", "Tracon.Core.UnitTests (net10.0)", "Tracon.Voice.UnitTests"])
        module = report["modules"]["Tracon.Voice.UnitTests"]
        self.assertEqual(module["verdict"], "green")
        self.assertEqual([run["index"] for run in module["runs"]], [1, 2, 3, 4, 5])
        self.assertEqual(module["runs"][0]["tests"], 2)
        self.assertEqual(
            report["thresholds"],
            {"test_floor_ms": 200, "test_median_factor": 1, "module_wall_percent": 15, "module_wall_floor_ms": 200})
        self.assertEqual(set(report), {"utc", "repeat", "shuffled", "base_seed", "pressure", "thresholds", "exit_code", "modules"})
        line = json.loads((self.root / "measurement.jsonl").read_text(encoding="utf-8").splitlines()[-1])
        self.assertEqual(
            (line["stage"], line["exit_code"], line["command"]), ("stability", 0, "gate.py stability --repeat 5"))
        self.assertIn("Stable", result.screen)

    def test_command_invokes_the_built_binary_with_the_trx_flags_and_builds_nothing(self):
        self._execute([self.LIGHT], repeat=2)

        for args in self.calls:
            self.assertEqual(args[0], str(self.LIGHT.executable))
            self.assertIn("--report-trx", args)
            self.assertEqual(args[args.index("--report-trx-filename") + 1], gate.STABILITY_TRX_NAME)
            self.assertEqual(args[args.index("--timeout") + 1], f"{gate.STABILITY_MODULE_TIMEOUT_MINUTES}m")
            self.assertNotIn("dotnet", args[0])
            self.assertNotIn("build", args)
            self.assertNotIn("--seed", args)
        directories = {args[args.index("--results-directory") + 1] for args in self.calls}
        self.assertEqual(len(directories), 2, "every run writes to its own directory")
        self.assertTrue(all("20261109T000000Z" in folder for folder in directories))

    def test_stages_go_core_then_light_then_heavy_and_no_run_starts_before_the_previous_one_finishes(self):
        self._execute([self.HEAVY, self.LIGHT, self.CORE], repeat=2)

        order = [event for event in self.events if "run" in event]
        self.assertEqual(order[:3], [
            "Tracon.Core.UnitTests run 1", "Tracon.Voice.UnitTests run 1", "Tracon.AspNetCore.FunctionalTests run 1"])
        self.assertEqual(order[3:], [
            "Tracon.Core.UnitTests run 2", "Tracon.Voice.UnitTests run 2", "Tracon.AspNetCore.FunctionalTests run 2"])

    def test_a_red_module_does_not_stop_the_run_because_stability_needs_every_run_to_finish(self):
        result = self._execute([self.CORE, self.LIGHT], behavior=lambda project, no: (2, {"N.A": (1, "Failed")}, 5.0)
                          if project == "Tracon.Core.UnitTests" else None)

        self.assertEqual(len(self.calls), 10)
        self.assertEqual(result.code, gate.STABILITY_RESULT_EXIT_CODE)

    # --- order shuffling ----------------------------------------------------------------------------

    def test_shuffle_gives_every_run_a_different_recorded_seed(self):
        result = self._execute([self.LIGHT], repeat=3, shuffle=True, base_seed=1000)

        seeds = sorted(int(args[args.index("--seed") + 1]) for args in self.calls)
        self.assertEqual(seeds, [1000, 1001, 1002])
        report = self._report_json(result)
        self.assertEqual(report["base_seed"], 1000)
        self.assertTrue(report["shuffled"])
        self.assertEqual([run["seed"] for run in report["modules"]["Tracon.Voice.UnitTests"]["runs"]], [1000, 1001, 1002])
        self.assertIn("seed 1000", result.screen)

    def test_no_seed_is_given_or_reported_while_shuffling_is_off(self):
        result = self._execute([self.LIGHT], repeat=2, base_seed=1000)

        self.assertFalse(any("--seed" in args for args in self.calls))
        self.assertIsNone(self._report_json(result)["base_seed"])

    def test_a_missing_seed_is_derived_from_the_clock_and_written_to_the_report(self):
        result = self._execute([self.LIGHT], repeat=2, shuffle=True)

        self.assertIsInstance(self._report_json(result)["base_seed"], int)

    # --- result and duration errors --------------------------------------------------------------------

    def test_a_result_change_in_one_run_gives_exit_92_and_the_test_name_on_screen(self):
        result = self._execute(
            [self.LIGHT], behavior=lambda project, no: {"N.A": (100, "Passed"), "N.B": (50, "Failed")} if no == 3 else None)

        self.assertEqual(result.code, gate.STABILITY_RESULT_EXIT_CODE)
        self.assertIn("N.B — result changed", result.screen)
        self.assertEqual(self._report_json(result)["exit_code"], 92)
        line = json.loads((self.root / "measurement.jsonl").read_text(encoding="utf-8").splitlines()[-1])
        self.assertEqual(line["exit_code"], 92)

    @staticmethod
    def _slow_second_run(project, no):
        return (0, StabilityRunTests.DEFAULT_TESTS, 30.0) if no == 2 else None

    def test_a_duration_change_alone_gives_exit_zero_and_the_report_names_the_module(self):
        result = self._execute([self.LIGHT], behavior=self._slow_second_run)

        self.assertEqual(result.code, 0)
        self.assertIn("module wall time", result.screen)
        self.assertIn("Time spread passed the limit in 1 module(s): Tracon.Voice.UnitTests", result.screen)
        self.assertNotIn("Result unstable", result.screen)
        self.assertNotIn("✅ Stable", result.screen)
        report = self._report_json(result)
        module = report["modules"]["Tracon.Voice.UnitTests"]
        self.assertEqual(report["exit_code"], 0)
        self.assertEqual(module["verdict"], "time")
        self.assertTrue(any("module wall time" in problem for problem in module["time_problems"]))
        line = json.loads((self.root / "measurement.jsonl").read_text(encoding="utf-8").splitlines()[-1])
        self.assertEqual(line["exit_code"], 0)

    def test_the_table_the_verdict_and_the_findings_go_to_the_job_summary_when_a_path_is_given(self):
        summary = self.root / "summary.md"
        summary.write_text("an earlier step\n", encoding="utf-8")

        result = self._execute([self.LIGHT], behavior=self._slow_second_run, summary_path=summary)

        text = summary.read_text(encoding="utf-8")
        self.assertEqual(result.code, 0)
        self.assertTrue(text.startswith("an earlier step\n"), "the summary is appended to, never replaced")
        self.assertIn("### Stability", text)
        self.assertIn("Time spread passed the limit in 1 module(s): Tracon.Voice.UnitTests", text)
        self.assertIn("| module | runs | wall s (min / median / max) |", text)
        self.assertRegex(text, r"(?m)^\| Tracon\.Voice\.UnitTests \| 5 \| .*\| ⏱️ time \|$")
        self.assertRegex(text, r"(?s)```text\n.*module wall time.*```")

    def test_a_green_run_writes_the_green_verdict_to_the_job_summary(self):
        summary = self.root / "summary.md"

        self._execute([self.LIGHT], summary_path=summary)

        self.assertIn("✅ Stable", summary.read_text(encoding="utf-8"))
        self.assertNotIn("```", summary.read_text(encoding="utf-8"), "a run with no finding has no findings block")

    def test_a_result_change_and_a_time_change_together_put_both_verdicts_in_the_summary(self):
        summary = self.root / "summary.md"

        def behavior(project, no):
            if project == "Tracon.Voice.UnitTests" and no == 2:
                return 0, self.DEFAULT_TESTS, 30.0
            if project == "Tracon.Core.UnitTests" and no == 3:
                return 2, {"N.A": (1, "Failed")}, 10.0
            return None

        result = self._execute([self.CORE, self.LIGHT], behavior=behavior, summary_path=summary)

        text = summary.read_text(encoding="utf-8")
        self.assertEqual(result.code, gate.STABILITY_RESULT_EXIT_CODE)
        self.assertIn("❌ Result unstable (exit 92)", text)
        self.assertIn("Time spread passed the limit in 1 module(s): Tracon.Voice.UnitTests", text)

    def test_a_job_summary_that_cannot_be_written_warns_and_the_exit_code_is_the_same(self):
        # A directory cannot be opened for appending.
        result = self._execute([self.LIGHT], behavior=self._slow_second_run, summary_path=self.root)

        self.assertEqual(result.code, 0)
        self.assertIn("The job summary could not be written", result.screen)

    def test_when_result_and_duration_change_together_the_result_code_wins(self):
        def behavior(project, no):
            if project == "Tracon.Voice.UnitTests" and no == 2:
                return 0, self.DEFAULT_TESTS, 30.0
            if project == "Tracon.Core.UnitTests" and no == 3:
                return 2, {"N.A": (1, "Failed")}, 10.0
            return None

        self.assertEqual(self._execute([self.CORE, self.LIGHT], behavior=behavior).code, gate.STABILITY_RESULT_EXIT_CODE)

    def test_a_run_without_a_report_is_red_and_a_run_crash_does_not_block_the_others(self):
        result = self._execute([self.CORE, self.LIGHT], behavior=lambda project, no: (1, None, 0) if (project, no) == ("Tracon.Voice.UnitTests", 2) else None)

        self.assertEqual(result.code, gate.STABILITY_RESULT_EXIT_CODE)
        self.assertIn("run 2: the TRX report is missing", result.screen)
        self.assertEqual(len(self.calls), 10)

    def test_a_report_without_tests_is_red(self):
        result = self._execute([self.LIGHT], repeat=2, behavior=lambda project, no: {})

        self.assertEqual(result.code, gate.STABILITY_RESULT_EXIT_CODE)
        self.assertIn("the report holds no test", result.screen)

    def test_timeout_and_start_failure_become_a_run_problem_not_a_crash(self):
        def fake_run(args, **kwargs):
            raise subprocess.TimeoutExpired(args, 1)
        report = self.root / "reports"
        with contextlib.redirect_stdout(io.StringIO()) as screen:
            code = gate.stability_check(
                [self.LIGHT], 2, root=self.root, runner=fake_run, report_directory=report,
                measurement_path=self.root / "measurement.jsonl", stamp="s",
                burner_factory=lambda count: _FakeBurner(count, self.events))

        self.assertEqual(code, gate.STABILITY_RESULT_EXIT_CODE)
        self.assertIn("min", screen.getvalue())
        self.assertIn("did not finish within", screen.getvalue())

    def test_an_unexpected_runner_error_is_a_result_red_and_the_run_does_not_hang(self):
        def fake_run(args, **kwargs):
            raise RuntimeError("exploded")
        with contextlib.redirect_stdout(io.StringIO()) as screen:
            code = gate.stability_check(
                [self.CORE, self.LIGHT], 2, root=self.root, runner=fake_run, report_directory=self.root / "r",
                measurement_path=self.root / "measurement.jsonl", stamp="s",
                burner_factory=lambda count: _FakeBurner(count, self.events))

        self.assertEqual(code, gate.STABILITY_RESULT_EXIT_CODE)
        self.assertIn("the runner crashed", screen.getvalue())

    # --- CPU pressure ---------------------------------------------------------------------------------

    def test_pressure_runs_by_default_in_the_last_two_runs_and_stops_when_they_end(self):
        result = self._execute([self.LIGHT], repeat=5, pressure=True)

        events = self.events
        self.assertEqual(events.count("pressure started"), 1)
        self.assertEqual(events.count("pressure stopped"), 1)
        start = events.index("pressure started")
        self.assertEqual(events[:start], [f"Tracon.Voice.UnitTests run {no}" for no in (1, 2, 3)])
        self.assertEqual(events[start + 1:start + 3], [f"Tracon.Voice.UnitTests run {no}" for no in (4, 5)])
        self.assertEqual(events[-1], "pressure stopped")
        report = self._report_json(result)
        self.assertEqual(report["pressure"], {"runs": [4, 5], "burners": 4})
        runs = report["modules"]["Tracon.Voice.UnitTests"]["runs"]
        self.assertEqual([run["pressured"] for run in runs], [False, False, False, True, True])
        self.assertIn("(4 load processes)", result.screen)

    def test_pressure_runs_are_chosen_by_hand_and_pressure_stops_between_them(self):
        self._execute([self.LIGHT], repeat=5, pressure=True, pressure_runs=[2, 4])

        self.assertEqual(self.events.count("pressure started"), 2)
        self.assertEqual(self.events.count("pressure stopped"), 2)
        self.assertEqual(
            [o for o in self.events if o in ("pressure started", "pressure stopped")],
            ["pressure started", "pressure stopped", "pressure started", "pressure stopped"])

    def test_no_load_process_starts_when_pressure_is_not_requested(self):
        self._execute([self.LIGHT], repeat=3)

        self.assertNotIn("pressure started", self.events)

    def test_an_invalid_pressure_run_and_a_short_repeat_are_rejected_before_anything_runs(self):
        self.assertEqual(self._execute([self.LIGHT], repeat=3, pressure=True, pressure_runs=[4]).code, gate.STABILITY_USAGE_EXIT_CODE)
        self.assertEqual(self._execute([self.LIGHT], repeat=1).code, gate.STABILITY_USAGE_EXIT_CODE)
        self.assertEqual(self._execute([], repeat=3).code, gate.STABILITY_USAGE_EXIT_CODE)
        self.assertEqual(self.calls, [])

    def test_load_processes_are_cleaned_up_on_the_error_path(self):
        # If an unexpected error rises in the middle of a run, the pressure is stopped by `finally`.
        with mock.patch.object(gate, "_execute_stability_run", side_effect=[[], RuntimeError("exploded")]):
            with self.assertRaises(RuntimeError), contextlib.redirect_stdout(io.StringIO()):
                gate.stability_check(
                    [self.LIGHT], 5, pressure=True, pressure_runs=[2, 3], root=self.root,
                    runner=self._runner(), burner_factory=lambda count: _FakeBurner(count, self.events),
                    report_directory=self.root / "r", measurement_path=self.root / "measurement.jsonl")

        self.assertEqual(self.events[-2:], ["pressure started", "pressure stopped"])

    def test_when_pressure_cannot_start_exit_2_before_the_run_and_the_load_is_cleaned_up(self):
        class Broken(_FakeBurner):
            def start(self):
                super().start()
                raise OSError("fork failed")

        result = self._execute(
            [self.LIGHT], repeat=3, pressure=True, burner_factory=lambda count: Broken(count, self.events))

        self.assertEqual(result.code, gate.STABILITY_USAGE_EXIT_CODE)
        self.assertEqual(self.events[-1], "pressure stopped")
        self.assertIn("CPU pressure could not be set up", result.screen)

    def test_the_run_does_not_start_if_the_pressure_processes_die_right_after_starting(self):
        class Dead(_FakeBurner):
            def alive(self):
                return 0

        result = self._execute([self.LIGHT], repeat=3, pressure=True, burner_factory=lambda count: Dead(count, self.events))

        self.assertEqual(result.code, gate.STABILITY_USAGE_EXIT_CODE)
        self.assertEqual(self.events[-1], "pressure stopped")

    def test_report_directory_prunes_old_reports_and_trx_directories(self):
        report = self.root / "reports"
        for i in range(gate.STABILITY_REPORTS_KEEP + 3):
            (report).mkdir(exist_ok=True)
            (report / f"2020{i:04d}T000000Z.json").write_text("{}", encoding="utf-8")
            (report / f"2020{i:04d}T000000Z").mkdir()

        self._execute([self.LIGHT], repeat=2)

        reports = sorted(report.glob("*.json"))
        directories = sorted(p for p in report.iterdir() if p.is_dir())
        self.assertEqual(len(reports), gate.STABILITY_REPORTS_KEEP)
        self.assertEqual(len(directories), gate.STABILITY_TRX_DIRECTORIES_KEEP)
        self.assertTrue((report / "20261109T000000Z.json").is_file())
        self.assertTrue((report / "20261109T000000Z").is_dir())


if __name__ == "__main__":
    unittest.main()
