"""Tests of command execution: parallel groups, staged test runs and the gate lock."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class GroupRunnerTests(unittest.TestCase):
    """`Command.group` / `Command.lane`: independent steps run at the same time; output, measurement and verdict stay in list order."""

    @staticmethod
    def _execute(commands, behavior, *, measurement_patch=None):
        """`behavior(name)` -> (exit code, output). Returns: (result, screen, start order, measurement lines)."""
        started_names: list[str] = []
        lock = threading.Lock()

        def runner(args, **kwargs):
            with lock:
                started_names.append(args[0])
            code, output_dir = behavior(args[0])
            return mock.Mock(returncode=code, stdout=output_dir)

        with tempfile.TemporaryDirectory() as folder, contextlib.redirect_stdout(io.StringIO()) as screen:
            path = pathlib.Path(folder) / "m.jsonl"
            if measurement_patch is None:
                result = gate.run_commands("test", commands, runner=runner, measurement_path=path)
            else:
                with mock.patch.object(gate, "_record_measurement", side_effect=measurement_patch):
                    result = gate.run_commands("test", commands, runner=runner, measurement_path=path)
            lines = [json.loads(s) for s in path.read_text(encoding="utf-8").splitlines()] if path.exists() else []
        return result, screen.getvalue(), started_names, lines

    @staticmethod
    def _group(*names, group="g"):
        return [gate.Command((name,), group=group) for name in names]

    def test_output_is_printed_in_list_order_not_finish_order(self):
        finished = {name: threading.Event() for name in ("c1", "c2")}
        finish_order: list[str] = []

        def behavior(name):
            if name == "c0":
                for event in finished.values():
                    event.wait(5)
            else:
                finished[name].set()
            finish_order.append(name)
            return 0, f"OUTPUT-{name}\n"

        result, screen, _, _ = self._execute(self._group("c0", "c1", "c2"), behavior)

        self.assertEqual(result, 0)
        self.assertEqual(finish_order[-1], "c0", "c0 did not wait for the others: the commands do not run at the same time")
        self.assertLess(screen.index("OUTPUT-c0"), screen.index("OUTPUT-c1"))
        self.assertLess(screen.index("OUTPUT-c1"), screen.index("OUTPUT-c2"))

    def test_commands_in_a_group_really_run_on_separate_threads(self):
        threads: set[int] = set()

        def behavior(name):
            threads.add(threading.get_ident())
            return 0, ""

        self._execute(self._group("c0", "c1", "c2"), behavior)

        self.assertNotIn(threading.get_ident(), threads)

    def test_first_red_in_list_order_decides_not_the_first_to_finish(self):
        c1_finished = threading.Event()

        def behavior(name):
            if name == "c0":
                c1_finished.wait(5)
                return 3, ""
            if name == "c1":
                c1_finished.set()
                return 5, ""
            return 0, ""

        result, screen, _, lines = self._execute(self._group("c0", "c1", "c2"), behavior)

        self.assertEqual(result, 3)
        self.assertEqual([(s["command"], s["exit_code"]) for s in lines], [("c0", 3), ("c1", 5), ("c2", 0)])
        self.assertIn("Exit 5", screen)  # the sibling's red is visible too, but it does not change the verdict

    def test_red_step_does_not_orphan_its_siblings(self):
        released = threading.Event()
        completed: list[str] = []
        threading.Timer(0.3, released.set).start()

        def behavior(name):
            if name == "c0":
                return 1, ""
            released.wait(10)
            completed.append(name)
            return 0, ""

        result, _, started_names, lines = self._execute(self._group("c0", "c1", "c2"), behavior)

        self.assertEqual(result, 1)
        self.assertCountEqual(started_names, ["c0", "c1", "c2"])
        self.assertCountEqual(completed, ["c1", "c2"], "returned after the red step but the siblings had not finished")
        self.assertEqual(len(lines), 3)

    def test_measurement_lines_are_written_from_the_main_thread_in_list_order(self):
        writers: list[tuple[str, bool]] = []

        def record(stage, command, started, exit_code, path, *, finished=None):
            writers.append((command.args[0], threading.current_thread() is threading.main_thread()))

        def behavior(name):
            time.sleep({"c0": 0.2, "c1": 0.0, "c2": 0.1}[name])
            return 0, ""

        self._execute(self._group("c0", "c1", "c2"), behavior, measurement_patch=record)

        self.assertEqual(writers, [("c0", True), ("c1", True), ("c2", True)])

    def test_measurement_line_carries_the_commands_own_duration_not_its_wait_in_line(self):
        def behavior(name):
            time.sleep(0.4 if name == "c0" else 0.0)
            return 0, ""

        _, _, _, lines = self._execute(self._group("c0", "c1"), behavior)

        durations = {s["command"]: s["duration_seconds"] for s in lines}
        self.assertGreaterEqual(durations["c0"], 0.3)
        self.assertLess(durations["c1"], 0.2)  # c1 was printed after c0 but writes its own duration

    def test_commands_in_a_lane_run_in_order_while_lanes_run_at_the_same_time(self):
        lock = threading.Lock()
        log: list[str] = []
        b1_started = threading.Event()

        def behavior(name):
            with lock:
                log.append(f"start {name}")
            if name == "a1":
                b1_started.wait(5)  # a1 finishes only after b1 has started: the lanes run at the same time
            if name == "b1":
                b1_started.set()
            with lock:
                log.append(f"finish {name}")
            return 0, ""

        commands = [
            gate.Command(("a1",), group="g", lane="a"), gate.Command(("a2",), group="g", lane="a"),
            gate.Command(("b1",), group="g", lane="b"), gate.Command(("b2",), group="g", lane="b"),
        ]
        result, _, _, _ = self._execute(commands, behavior)

        self.assertEqual(result, 0)
        self.assertLess(log.index("start b1"), log.index("finish a1"))
        self.assertLess(log.index("finish a1"), log.index("start a2"))
        self.assertLess(log.index("finish b1"), log.index("start b2"))

    def test_red_lane_does_not_start_later_commands_but_every_lane_starts_its_first(self):
        a1_recorded = threading.Event()

        def record(stage, command, started, exit_code, path, *, finished=None):
            if command.args[0] == "a1":
                a1_recorded.set()

        def behavior(name):
            if name == "a1":
                return 4, ""
            if name == "b1":
                a1_recorded.wait(5)  # b1 finishes only after a1 has been counted red
            return 0, ""

        commands = [
            gate.Command(("a1",), group="g", lane="a"), gate.Command(("b1",), group="g", lane="b"),
            gate.Command(("b2",), group="g", lane="b"), gate.Command(("a2",), group="g", lane="a"),
        ]
        result, screen, started_names, lines = self._execute(commands, behavior, measurement_patch=record)

        self.assertEqual(result, 4)
        self.assertCountEqual(started_names, ["a1", "b1"])
        self.assertEqual(screen.count("skipped"), 2)
        self.assertEqual(lines, [])  # the patch writes no line; the measurement itself is tested separately

    def test_long_running_group_is_not_silent_and_names_the_commands_still_running(self):
        def behavior(name):
            time.sleep(0.4 if name == "slow" else 0.0)
            return 0, ""

        with mock.patch.object(gate, "GROUP_HEARTBEAT_SECONDS", 0.05):
            result, screen, _, _ = self._execute(self._group("slow", "fast"), behavior)

        self.assertEqual(result, 0)
        self.assertRegex(screen, r"… still running \(\d+ s\): slow")

    def test_missing_command_in_a_group_gives_127_and_nobody_is_left_waiting(self):
        def runner(args, **kwargs):
            if args[0] == "c1":
                raise FileNotFoundError(2, "No such file or directory", "c1")
            return mock.Mock(returncode=0, stdout="")

        with tempfile.TemporaryDirectory() as folder, contextlib.redirect_stdout(io.StringIO()):
            result = gate.run_commands(
                "test", self._group("c0", "c1"), runner=runner, measurement_path=pathlib.Path(folder) / "m.jsonl")

        self.assertEqual(result, 127)

    def test_group_does_not_hang_when_the_runner_crashes(self):
        def runner(args, **kwargs):
            if args[0] == "c1":
                raise ValueError("unexpected")
            return mock.Mock(returncode=0, stdout="")

        with tempfile.TemporaryDirectory() as folder, contextlib.redirect_stdout(io.StringIO()) as screen:
            result = gate.run_commands(
                "test", self._group("c0", "c1"), runner=runner, measurement_path=pathlib.Path(folder) / "m.jsonl")

        self.assertEqual(result, gate.INTERNAL_ERROR_EXIT_CODE)
        self.assertIn("unexpected", screen.getvalue())

    def test_group_does_not_change_the_commands_display(self):
        self.assertEqual(gate.Command(("x", "y"), group="g", lane="a").display, gate.Command(("x", "y")).display)

    def test_same_group_name_forms_one_block_only_when_adjacent(self):
        commands = [
            *self._group("g1", "g2"), gate.Command(("plain",)), *self._group("g3", "g4"),
            gate.Command(("single",), group="other"),
        ]

        self.assertEqual(
            [[command.args[0] for command in block] for block in gate._blocks(commands)],
            [["g1", "g2"], ["plain"], ["g3", "g4"], ["single"]])

    def test_ungrouped_commands_run_in_order_and_stop_at_the_first_red_as_before(self):
        result, _, started_names, _ = self._execute(
            [gate.Command((name,)) for name in ("s0", "s1", "s2")], lambda name: (7 if name == "s1" else 0, ""))

        self.assertEqual(result, 7)
        self.assertEqual(started_names, ["s0", "s1"])

    def test_dry_listing_marks_groups_and_lanes_as_comment_lines(self):
        commands = [
            gate.Command(("before",)),
            gate.Command(("a1",), group="g", lane="a"), gate.Command(("b1",), group="g", lane="b"),
            gate.Command(("a2",), group="g", lane="a"),
            gate.Command(("after",)),
        ]
        runner = mock.Mock()
        with contextlib.redirect_stdout(io.StringIO()) as screen:
            result = gate.run_commands("test", commands, runner=runner, dry_run=True)

        lines = screen.getvalue().splitlines()
        self.assertEqual(result, 0)
        runner.assert_not_called()
        self.assertEqual(
            [line[2:] for line in lines if line.startswith("$ ")],
            [command.display for command in commands])
        self.assertTrue(any(line.startswith("# parallel group") for line in lines))
        self.assertTrue(any(line.startswith("# group end") for line in lines))
        # A lane marker is written where the lane changes in the list (a1, b1, a2 -> a, b, a).
        self.assertEqual(
            [line for line in lines if line.startswith("# lane ")], ["# lane a", "# lane b", "# lane a"])


class StagedTestRunTests(unittest.TestCase):
    """The closing's test run: Core alone, the light filter, two heavy lanes; a single TRX check; stop at the first red."""

    def _execute(self, commands, exit_code_for=lambda args: 0, *, zero_tests=0, over_budget=()):
        calls: list[tuple[tuple[str, ...], float]] = []
        lock = threading.Lock()

        def runner(args, **kwargs):
            with lock:
                calls.append((tuple(args), time.time()))
            return mock.Mock(returncode=exit_code_for(tuple(args)), stdout="")

        with mock.patch.object(gate, "require_executed_tests", return_value=zero_tests) as required, \
                mock.patch.object(gate, "report_module_times", return_value=list(over_budget)) as limit, \
                mock.patch.object(gate, "record_test_durations") as duration, \
                mock.patch.object(gate, "isolate_failed_tests", return_value=[]) as isolate, \
                mock.patch.object(gate, "failed_tests_from_trx", return_value=[]) as failed, \
                tempfile.TemporaryDirectory() as folder, contextlib.redirect_stdout(io.StringIO()):
            path = pathlib.Path(folder) / "m.jsonl"
            result = gate.run_commands("test", commands, runner=runner, measurement_path=path)
            lines = [json.loads(s) for s in path.read_text(encoding="utf-8").splitlines()] if path.exists() else []
        return types.SimpleNamespace(
            result=result, calls=calls, lines=lines, required=required, limit=limit, duration=duration,
            isolate=isolate, failed=failed)

    @staticmethod
    def _name_containing(*pieces):
        return lambda args: 2 if any(piece in " ".join(args) for piece in pieces) else 0

    # --- order and structure -------------------------------------------------------

    def test_core_alone_is_the_first_command_then_light_then_heavy(self):
        commands = gate.staged_test_commands()

        self.assertEqual(
            commands[0].args[:4],
            ("dotnet", "test", "--project", "tests/Tracon.Core.UnitTests/Tracon.Core.UnitTests.csproj"))
        self.assertEqual(commands[1].args[:4], ("dotnet", "test", "--solution", "Tracon.fast.slnf"))
        self.assertIsNone(commands[0].group)
        self.assertIsNone(commands[1].group)
        self.assertTrue(all(command.group == gate.HEAVY_TEST_GROUP for command in commands[2:]))
        self.assertEqual(len(commands), 2 + sum(len(names) for names in gate.HEAVY_TEST_LANES.values()))

    def test_docker_modules_run_last_on_the_heavy_lanes(self):
        commands = gate.staged_test_commands()
        for module in ("TwoNode", "SqlServer", "PostgreSql"):
            with self.subTest(module=module):
                place = [i for i, command in enumerate(commands) if f"Tracon.{module}.IntegrationTests" in command.display]
                self.assertEqual(len(place), 1)
                self.assertGreaterEqual(place[0], 2)
        self.assertNotIn("Tracon.fast.slnf", " ".join(" ".join(k.args) for k in commands[2:]))

    def test_sql_server_and_two_node_share_a_lane_so_they_never_run_at_the_same_time(self):
        lane_of = {
            name: lane for lane, names in gate.HEAVY_TEST_LANES.items() for name in names}

        self.assertEqual(lane_of["Tracon.SqlServer.IntegrationTests"], lane_of["Tracon.TwoNode.IntegrationTests"])
        commands = {k.display: k for k in gate.staged_test_commands() if k.group}
        for command in commands.values():
            project = pathlib.PurePath(gate._test_target(command.args)).stem
            self.assertEqual(command.lane, lane_of[project], project)

    def test_lane_count_is_the_number_of_modules_running_at_the_same_time(self):
        self.assertEqual(len(gate.HEAVY_TEST_LANES), gate.TEST_MAX_CPU_COUNT)

    def test_every_stage_carries_the_trx_flags(self):
        for command in gate.staged_test_commands():
            with self.subTest(command=command.display):
                args = command.args
                self.assertTrue(gate.reports_trx(command))
                self.assertNotIn("--", args)
                self.assertEqual(args[args.index("-c") + 1], "Release")
                self.assertIn("--no-build", args)
                self.assertEqual(args[args.index("--results-directory") + 1], gate.TEST_RESULTS_DIRECTORY)
                self.assertEqual(args[args.index("--results-directory-layout") + 1], "per-module")

    def test_inner_loop_full_run_command_stays_a_single_solution_command(self):
        with contextlib.redirect_stdout(io.StringIO()):
            commands = gate.inner_loop_commands(["src/Unknown.Package/Thing.cs"])[1:]

        self.assertEqual([k.display for k in commands], [gate.full_solution_test_command().display])

    def test_closing_tests_are_contiguous_at_the_end_of_the_list_with_test_free_steps_before_them(self):
        commands = gate.closing_commands("abc123", site=True, performance=True)
        tests = gate.staged_test_commands()

        self.assertEqual(commands[-len(tests):], tests)
        self.assertFalse(any(k.display.startswith("dotnet test") for k in commands[:-len(tests)]))

    # --- section guard -------------------------------------------------------------

    def test_slnf_heavy_list_and_core_cover_every_test_module_exactly_once(self):
        light = _slnf_projects(ROOT / gate.FAST_TEST_SOLUTION_FILTER)

        self.assertTrue(all(path.startswith("tests/") for path in light), "the light filter holds only test projects")
        for path in light:
            self.assertTrue((ROOT / path).is_file(), path)
        self.assertEqual(
            json.loads((ROOT / gate.FAST_TEST_SOLUTION_FILTER).read_text(encoding="utf-8"))["solution"]["path"],
            "Tracon.slnx")
        self.assertEqual(
            _section_problems(
                _slnx_test_modules(), gate.CORE_TEST_PROJECT,
                [pathlib.PurePosixPath(path).stem for path in light], gate.HEAVY_TEST_LANES),
            [])

    def test_section_guard_turns_red_for_a_new_module_listed_nowhere(self):
        modules = ["Tracon.A.Tests", "Tracon.B.Tests", "Tracon.New.Tests"]

        problems = _section_problems(modules, "Tracon.A.Tests", ["Tracon.B.Tests"], {"a": ()})

        self.assertEqual(problems, ["Tracon.New.Tests: not in any stage"])

    def test_section_guard_catches_a_module_listed_twice_and_an_unknown_one(self):
        modules = ["Tracon.A.Tests", "Tracon.B.Tests"]

        problems = _section_problems(
            modules, "Tracon.A.Tests", ["Tracon.B.Tests", "Tracon.Typo.Tests"], {"a": ("Tracon.B.Tests",)})

        self.assertEqual(
            problems,
            ["Tracon.B.Tests: in more than one place (light filter, heavy lane a)",
             "Tracon.Typo.Tests: not a test module in Tracon.slnx"])

    def test_helper_project_is_not_a_test_module(self):
        modules = _slnx_test_modules()

        self.assertNotIn("Tracon.WorkerHarness", modules)
        self.assertIn(gate.CORE_TEST_PROJECT, modules)

    # --- run: a single TRX check, stop at the first red ------------------------------

    def test_green_run_calls_the_trx_hooks_once_with_a_time_from_before_the_first_command(self):
        result = self._execute(gate.staged_test_commands())

        self.assertEqual(result.result, 0)
        self.assertEqual(len(result.calls), len(gate.staged_test_commands()))
        for hook in (result.required, result.limit, result.duration):
            hook.assert_called_once()
        since = result.duration.call_args.args[0]
        self.assertEqual(result.required.call_args.args[0], since)
        self.assertEqual(result.limit.call_args.args[0], since)
        self.assertLessEqual(since, min(timestamp for _, timestamp in result.calls))
        result.isolate.assert_not_called()
        self.assertEqual([s["exit_code"] for s in result.lines], [0] * len(gate.staged_test_commands()))

    def test_red_core_still_runs_the_light_stage_and_starts_no_heavy_lane_and_the_diagnosis_hooks_run(self):
        """Core and the light modules are both cheap: a red Core that hid a red light module cost a whole run more."""
        result = self._execute(gate.staged_test_commands(), self._name_containing("Tracon.Core.UnitTests"))

        self.assertEqual(result.result, 2)
        self.assertEqual(len(result.calls), 2)
        self.assertIn("Tracon.Core.UnitTests", " ".join(result.calls[0][0]))
        self.assertIn("Tracon.fast.slnf", " ".join(result.calls[1][0]))
        result.required.assert_not_called()
        result.limit.assert_not_called()
        result.duration.assert_called_once()
        result.isolate.assert_called_once()
        # Measurement: the Core line with its own exit code and the light stage's line; no line for the heavy stage.
        self.assertEqual([line["exit_code"] for line in result.lines], [2, 0])
        self.assertIn("Tracon.Core.UnitTests", result.lines[0]["command"])

    def test_red_light_stage_does_not_start_the_heavy_lanes(self):
        result = self._execute(gate.staged_test_commands(), self._name_containing("Tracon.fast.slnf"))

        self.assertEqual(result.result, 2)
        self.assertEqual(len(result.calls), 2)
        result.duration.assert_called_once()
        result.isolate.assert_called_once()

    def test_red_heavy_module_stops_its_lane_and_keeps_the_exit_code_and_prints_no_time_report(self):
        result = self._execute(
            gate.staged_test_commands(), self._name_containing("Tracon.SqlServer.IntegrationTests"),
            over_budget=["Tracon.SqlServer.IntegrationTests/net10.0_x64 412 s > 400 s"])

        executed = [" ".join(args) for args, _ in result.calls]
        self.assertEqual(result.result, 2)
        self.assertFalse(any("Tracon.Ui.E2ETests" in line for line in executed), "the next command of the red lane started")
        result.limit.assert_not_called()
        result.duration.assert_called_once()
        result.isolate.assert_called_once()

    def test_a_module_over_its_budget_leaves_the_closing_green_and_writes_no_check_row(self):
        result = self._execute(
            gate.staged_test_commands(), over_budget=["Tracon.SqlServer.IntegrationTests/net10.0_x64 412 s > 400 s"])

        self.assertEqual(result.result, 0)
        result.limit.assert_called_once()
        result.duration.assert_called_once()
        self.assertEqual([s for s in result.lines if s["command"] == gate.TRX_CHECK.display], [])
        self.assertEqual([s["exit_code"] for s in result.lines], [0] * len(gate.staged_test_commands()))

    def test_a_test_that_fails_in_a_run_that_is_over_its_budget_gives_the_exit_code_of_the_test(self):
        result = self._execute(
            gate.staged_test_commands(), self._name_containing("Tracon.SqlServer.IntegrationTests"),
            over_budget=["Tracon.SqlServer.IntegrationTests/net10.0_x64 412 s > 400 s"])

        self.assertEqual(result.result, 2)
        result.limit.assert_not_called()

    def test_green_stages_that_ran_zero_tests_count_as_red(self):
        result = self._execute(gate.staged_test_commands(), zero_tests=gate.ZERO_TESTS_EXIT_CODE)

        self.assertEqual(result.result, gate.ZERO_TESTS_EXIT_CODE)
        result.required.assert_called_once()
        result.limit.assert_not_called()

    def test_a_step_without_tests_separates_two_test_runs_and_each_run_calls_its_own_hooks(self):
        trx = gate.full_solution_test_command()
        result = self._execute([trx, gate.Command(("dotnet", "build", "Tracon.slnx")), trx])

        self.assertEqual(result.result, 0)
        self.assertEqual(result.required.call_count, 2)
        self.assertEqual(result.duration.call_count, 2)

    def test_group_that_wants_no_trx_does_not_call_the_test_hooks(self):
        result = self._execute([gate.Command((name,), group="g") for name in ("c0", "c1")])

        self.assertEqual(result.result, 0)
        result.required.assert_not_called()
        result.duration.assert_not_called()


class GateLockTests(unittest.TestCase):
    """Two gates at once share `artifacts/`: one deleted the other's contract sample feed and the run was lost."""

    def test_a_second_gate_is_told_who_holds_the_lock(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = pathlib.Path(directory) / "gate.lock"

            self.assertIsNone(gate.acquire_gate_lock("close", lock, pid=os.getpid()))
            with mock.patch.object(gate, "_process_is_alive", return_value=True):
                holder = gate.acquire_gate_lock("preflight", lock, pid=os.getpid() + 1)

            self.assertIsNotNone(holder)
            self.assertIn("`close`", holder)
            self.assertIn(str(os.getpid()), holder)

    def test_the_lock_of_a_gate_that_is_gone_is_taken_over(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = pathlib.Path(directory) / "gate.lock"
            lock.write_text(json.dumps({"pid": 999_999_999, "stage": "close", "since": "then"}), encoding="utf-8")

            with mock.patch.object(gate, "_process_is_alive", return_value=False):
                self.assertIsNone(gate.acquire_gate_lock("close", lock, pid=4242))

            self.assertEqual(json.loads(lock.read_text(encoding="utf-8"))["pid"], 4242)

    def test_a_lock_that_cannot_be_read_is_taken_over(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = pathlib.Path(directory) / "gate.lock"
            lock.write_text("not json", encoding="utf-8")

            self.assertIsNone(gate.acquire_gate_lock("close", lock, pid=4242))

    def test_only_the_holder_releases_the_lock(self):
        with tempfile.TemporaryDirectory() as directory:
            lock = pathlib.Path(directory) / "gate.lock"
            gate.acquire_gate_lock("close", lock, pid=4242)

            gate.release_gate_lock(lock, pid=1)
            self.assertTrue(lock.exists())

            gate.release_gate_lock(lock, pid=4242)
            self.assertFalse(lock.exists())

    def test_a_locked_stage_that_finds_a_gate_running_exits_2_and_runs_nothing(self):
        out = io.StringIO()
        with mock.patch.object(gate, "acquire_gate_lock", return_value="`close` (pid 7, since then)"), \
                mock.patch.object(gate, "run_commands") as run, contextlib.redirect_stdout(out):
            code = gate.main(["preflight", "--base", "HEAD"])

        self.assertEqual(code, gate.GATE_ALREADY_RUNNING)
        run.assert_not_called()
        self.assertIn("Another gate is running", out.getvalue())

    def test_printing_the_commands_takes_no_lock(self):
        with mock.patch.object(gate, "acquire_gate_lock") as acquire, contextlib.redirect_stdout(io.StringIO()):
            gate.main(["--print-commands", "preflight", "--base", "HEAD"])

        acquire.assert_not_called()

    def test_the_stages_that_share_the_artifacts_tree_are_the_locked_ones(self):
        self.assertEqual(gate.LOCKED_STAGES, {"inner-loop", "preflight", "close", "stability"})


if __name__ == "__main__":
    unittest.main()
