"""Tests of the stability command line, its CPU load jobs and its workflow."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class CpuLoadJobTests(unittest.TestCase):
    """`CpuBurner`: load processes are never left behind, whatever happens."""

    @staticmethod
    def _fake_popen(spawned: list[mock.Mock], *, fail_second: bool = False):
        def popen(args, **kwargs):
            if fail_second and len(spawned) == 1:
                raise OSError("fork failed")
            process = mock.Mock()
            process.poll.return_value = None
            spawned.append(process)
            return process
        return popen

    def test_load_process_count_is_half_the_cpu_count_and_at_least_one(self):
        self.assertEqual(
            [gate.stability_burner_count(n) for n in (1, 2, 3, 8, 10)], [1, 1, 1, 4, 5])

    def test_start_opens_that_many_processes_stop_ends_them_all_and_a_second_stop_is_harmless(self):
        spawned: list[mock.Mock] = []
        pressure = gate.CpuBurner(3, popen=self._fake_popen(spawned))

        pressure.start()
        pressure.start()
        self.assertEqual(len(spawned), 3)
        self.assertEqual(pressure.alive(), 3)
        pressure.stop()
        pressure.stop()

        self.assertFalse(pressure.running)
        for process in spawned:
            process.terminate.assert_called_once()
            process.wait.assert_called_once()

    def test_processes_stop_even_when_the_with_block_raises(self):
        spawned: list[mock.Mock] = []

        with self.assertRaises(RuntimeError):
            with gate.CpuBurner(2, popen=self._fake_popen(spawned)):
                raise RuntimeError("test exploded")

        for process in spawned:
            process.terminate.assert_called_once()

    def test_processes_already_opened_are_stopped_when_start_fails_midway(self):
        spawned: list[mock.Mock] = []
        pressure = gate.CpuBurner(3, popen=self._fake_popen(spawned, fail_second=True))

        with self.assertRaises(OSError):
            pressure.start()

        self.assertEqual(len(spawned), 1)
        spawned[0].terminate.assert_called_once()
        self.assertFalse(pressure.running)

    def test_a_process_that_does_not_exit_is_killed(self):
        spawned: list[mock.Mock] = []
        pressure = gate.CpuBurner(1, popen=self._fake_popen(spawned))
        pressure.start()
        spawned[0].wait.side_effect = [subprocess.TimeoutExpired("x", 5), None]

        pressure.stop()

        spawned[0].kill.assert_called_once()

    def test_a_real_load_process_starts_runs_and_ends_when_stopped(self):
        with gate.CpuBurner(1, lifetime_seconds=60) as pressure:
            process = pressure._processes[0]
            time.sleep(0.2)
            self.assertEqual(pressure.alive(), 1)
            self.assertIsNone(process.poll())

        self.assertIsNotNone(process.poll())

    def test_a_load_process_ends_by_itself_when_its_lifetime_runs_out(self):
        pressure = gate.CpuBurner(1, lifetime_seconds=0.3)
        pressure.start()
        process = pressure._processes[0]
        try:
            process.wait(timeout=20)
        finally:
            pressure.stop()

        self.assertEqual(process.returncode, 0)


class StabilityCommandTests(unittest.TestCase):
    """Module selection, the command line and the run preconditions."""

    def test_plan_covers_every_test_module_exactly_once(self):
        plan = gate.stability_plan()
        light = [project for project, stage, _ in plan if stage == "light"]
        heavy = {}
        for project, stage, lane in plan:
            if stage == "heavy":
                heavy.setdefault(lane, []).append(project)

        self.assertEqual(
            _section_problems(_slnx_test_modules(), gate.CORE_TEST_PROJECT, light, {k: tuple(v) for k, v in heavy.items()}), [])
        self.assertEqual(plan[0], (gate.CORE_TEST_PROJECT, "core", None))

    def test_units_resolve_the_binary_path_from_the_built_output_directory(self):
        units = gate.stability_units(["Tracon.Voice.UnitTests", "Tracon.Core.UnitTests"])

        self.assertEqual([unit.project for unit in units], ["Tracon.Core.UnitTests", "Tracon.Voice.UnitTests"])
        voice = units[1]
        self.assertEqual(voice.executable, ROOT / "artifacts" / "bin" / "Tracon.Voice.UnitTests" / "release" / "Tracon.Voice.UnitTests")
        self.assertEqual((voice.label, voice.stage, voice.lane), ("Tracon.Voice.UnitTests", "light", None))
        core = units[0]
        self.assertTrue(core.output.startswith("release_"), "Core is multi-target: the output directory carries the TFM")
        self.assertIn("(", core.label)

    def test_exclude_list_removes_a_module_project_list_narrows_and_an_unknown_name_is_an_error(self):
        all_units = gate.stability_units()
        excluded = gate.stability_units(exclude=["Tracon.Package.Tests", "Tracon.Ui.E2ETests"])
        only_one = gate.stability_units(["Tracon.Sqlite.IntegrationTests"])

        self.assertEqual(len(all_units) - len(excluded), 2)
        self.assertNotIn("Tracon.Package.Tests", [unit.project for unit in excluded])
        self.assertEqual([unit.project for unit in only_one], ["Tracon.Sqlite.IntegrationTests"])
        self.assertEqual(only_one[0].lane, "b")
        with self.assertRaises(ValueError) as error:
            gate.stability_units(["Tracon.Missing"])
        self.assertIn("Tracon.Missing", str(error.exception))
        with self.assertRaises(ValueError):
            gate.stability_units(exclude=["Tracon.Typo"])

    def _args(self, **changed):
        default = dict(
            repeat=5, project=None, exclude=None, shuffle=False, pressure=False, pressure_runs=None, seed=None,
            output=None, print_commands=False)
        default.update(changed)
        return types.SimpleNamespace(**default)

    def test_missing_built_binary_gives_exit_2_runs_nothing_and_suggests_a_build(self):
        with mock.patch.object(gate, "stability_check") as checks, \
                mock.patch.object(gate, "stability_units", return_value=[
                    gate.StabilityUnit("P", "release", "light", None, pathlib.Path("/absent/P"))]), \
                contextlib.redirect_stdout(io.StringIO()) as screen:
            code = gate.stability_from_arguments(self._args())

        self.assertEqual(code, gate.STABILITY_USAGE_EXIT_CODE)
        checks.assert_not_called()
        self.assertIn("does not build", screen.getvalue())
        self.assertIn("dotnet build", screen.getvalue())

    def test_repeat_must_be_at_least_two_and_an_unknown_module_is_rejected(self):
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(gate.stability_from_arguments(self._args(repeat=1)), gate.STABILITY_USAGE_EXIT_CODE)
            self.assertEqual(gate.stability_from_arguments(self._args(project=["Tracon.Missing"])), gate.STABILITY_USAGE_EXIT_CODE)

    def test_ready_binaries_pass_the_options_to_stability_check(self):
        with tempfile.TemporaryDirectory() as folder:
            binary = pathlib.Path(folder) / "P"
            binary.write_text("", encoding="utf-8")
            unit = gate.StabilityUnit("P", "release", "light", None, binary)
            with mock.patch.object(gate, "stability_check", return_value=0) as checks, \
                    mock.patch.object(gate, "stability_units", return_value=[unit]), \
                    mock.patch.dict(os.environ, clear=False):
                os.environ.pop("GITHUB_STEP_SUMMARY", None)
                code = gate.stability_from_arguments(self._args(
                    repeat=7, shuffle=True, pressure_runs=[2, 3], seed=42, output=folder))

        self.assertEqual(code, 0)
        checks.assert_called_once_with(
            [unit], 7, shuffle=True, pressure=True, pressure_runs=[2, 3], base_seed=42,
            report_directory=pathlib.Path(folder), summary_path=None)

    def test_the_job_summary_of_the_ci_run_is_handed_to_stability_check(self):
        with tempfile.TemporaryDirectory() as folder:
            binary = pathlib.Path(folder) / "P"
            binary.write_text("", encoding="utf-8")
            unit = gate.StabilityUnit("P", "release", "light", None, binary)
            with mock.patch.object(gate, "stability_check", return_value=0) as checks, \
                    mock.patch.object(gate, "stability_units", return_value=[unit]), \
                    mock.patch.dict(os.environ, {"GITHUB_STEP_SUMMARY": str(pathlib.Path(folder) / "summary.md")}):
                gate.stability_from_arguments(self._args())

        self.assertEqual(checks.call_args.kwargs["summary_path"], pathlib.Path(folder) / "summary.md")

    def test_print_commands_lists_the_commands_without_running_anything(self):
        with mock.patch.object(gate, "stability_check") as checks, contextlib.redirect_stdout(io.StringIO()) as screen:
            code = gate.stability_from_arguments(self._args(
                project=["Tracon.Voice.UnitTests"], print_commands=True, shuffle=True, pressure=True))

        self.assertEqual(code, 0)
        checks.assert_not_called()
        lines = screen.getvalue().splitlines()
        self.assertTrue(any(line.startswith("# CPU pressure") for line in lines))
        command = next(line for line in lines if line.startswith("$ "))
        self.assertIn("Tracon.Voice.UnitTests", command)
        self.assertIn("--seed 1", command)

    def test_command_line_options_are_parsed(self):
        with mock.patch.object(gate, "stability_from_arguments", return_value=0) as command:
            code = gate.main([
                "stability", "--repeat", "4", "--project", "A", "B", "--project", "C", "--exclude", "D",
                "--shuffle", "--pressure", "--pressure-runs", "2", "3", "--seed", "9", "--output", "x"])

        self.assertEqual(code, 0)
        args = command.call_args.args[0]
        self.assertEqual(
            (args.repeat, args.project, args.exclude, args.shuffle, args.pressure, args.pressure_runs, args.seed, args.output),
            (4, ["A", "B", "C"], ["D"], True, True, [2, 3], 9, "x"))

    def test_default_repeat_is_five_and_the_command_accepts_the_top_level_print_commands_flag(self):
        with mock.patch.object(gate, "stability_from_arguments", return_value=0) as command:
            gate.main(["--print-commands", "stability"])

        args = command.call_args.args[0]
        self.assertEqual((args.repeat, args.print_commands), (5, True))


class StabilityWorkflowTests(unittest.TestCase):
    """`stability.yml`: the weekly stability run; it carries the contracts of ci.yml."""

    WORKFLOWS = ROOT / ".github" / "workflows"

    def setUp(self):
        self.text = (self.WORKFLOWS / "stability.yml").read_text(encoding="utf-8")
        self.uncommented = "\n".join(line for line in self.text.splitlines() if not line.lstrip().startswith("#"))

    def test_it_runs_weekly_and_by_hand_with_no_pull_request_and_no_push(self):
        self.assertRegex(self.uncommented, r"(?m)^on:\n  schedule:\n    - cron: '\d+ \d+ \* \* \d'\n  workflow_dispatch:")
        self.assertNotIn("pull_request", self.uncommented)
        self.assertNotRegex(self.uncommented, r"(?m)^  push:")

    def test_job_carries_the_canonical_repo_guard_a_time_limit_and_only_ubuntu(self):
        jobs = _ci_jobs(self.text)

        self.assertEqual(list(jobs), ["stability"])
        self.assertEqual(_unchained_unguarded_jobs(jobs), [])
        self.assertRegex(self.uncommented, r"(?m)^    timeout-minutes: \d+$")
        self.assertIn("runs-on: ubuntu-latest", self.uncommented)
        self.assertNotIn("windows", self.uncommented.lower())
        self.assertNotIn("macos", self.uncommented.lower())

    def test_utf8_mode_and_permissions_match_ci_yml(self):
        self.assertRegex(self.uncommented, r"(?m)^  PYTHONUTF8: 1$")
        self.assertRegex(self.uncommented, r"(?m)^permissions:\n  contents: read$")
        self.assertRegex(self.uncommented, r"(?m)^concurrency:\n  group: stability\n  cancel-in-progress: false$")

    def test_every_action_is_pinned_to_the_same_sha_as_in_ci_yml(self):
        ci = (self.WORKFLOWS / "ci.yml").read_text(encoding="utf-8")
        ci_pins = set(re.findall(r"uses:\s*(actions/[\w-]+@[0-9a-f]{40})", ci))
        local_actions = re.findall(r"uses:\s*(\S+)", self.uncommented)

        self.assertTrue(local_actions)
        for action in local_actions:
            with self.subTest(action=action):
                self.assertRegex(action, r"^actions/[\w-]+@[0-9a-f]{40}$")
                self.assertIn(action, ci_pins)

    def test_it_builds_once_then_runs_stability_and_always_uploads_the_report(self):
        steps = [line.strip() for line in self.uncommented.splitlines() if line.strip().startswith("- name:")]
        build_at = self.uncommented.index("dotnet build Tracon.slnx -c Release --no-restore")
        stability_at = self.uncommented.index("scripts/gate.py stability")

        self.assertEqual(self.uncommented.count("dotnet build"), 1)
        self.assertLess(build_at, stability_at)
        self.assertIn("--repeat 5 --shuffle --pressure", self.uncommented)
        self.assertEqual(steps[-1], "- name: Upload the report")
        self.assertRegex(self.uncommented, r"- name: Upload the report\n        if: always\(\)")
        self.assertIn("path: artifacts/stability/**", self.uncommented)

    def test_exclude_list_holds_real_modules_and_covers_the_container_package_and_browser_modules(self):
        single_line = re.sub(r"\s+", " ", self.uncommented)
        command = re.search(r"stability --repeat 5 .*?--exclude ((?:Tracon\.[\w.]+ ?)+)", single_line)
        excluded = command.group(1).split()
        modules = _slnx_test_modules()

        self.assertEqual([name for name in excluded if name not in modules], [])
        self.assertEqual(len(set(excluded)), len(excluded))
        self.assertEqual(
            sorted(excluded),
            sorted(["Tracon.SqlServer.IntegrationTests", "Tracon.PostgreSql.IntegrationTests",
                    "Tracon.TwoNode.IntegrationTests", "Tracon.Package.Tests", "Tracon.Ui.E2ETests"]))
        # The command really resolves: there is no unknown name.
        self.assertTrue(gate.stability_units(exclude=excluded))

    def test_file_name_is_the_workflow_name_that_the_remote_state_reader_looks_for(self):
        self.assertEqual(gate.STABILITY_WORKFLOW, "stability.yml")
        self.assertTrue((self.WORKFLOWS / gate.STABILITY_WORKFLOW).is_file())

    def test_the_unchained_workflows_test_also_covers_this_file(self):
        files = [p.name for p in _unchained_workflow_files(self.WORKFLOWS)]

        self.assertIn("stability.yml", files)

    def test_the_stability_step_does_not_swallow_the_exit_code_of_the_command(self):
        step = re.search(r"- name: Run the stability check\n(.*?)(?=\n      - name:|\Z)", self.uncommented, re.DOTALL)

        self.assertIsNotNone(step)
        self.assertIn("scripts/gate.py stability", step.group(1))
        self.assertNotIn("continue-on-error", self.uncommented)
        self.assertNotIn("||", step.group(1))
        self.assertNotRegex(step.group(1), r"set \+e|\bexit 0\b")
        self.assertEqual(self._pipe_without_pipefail(step.group(1)), [])

    @staticmethod
    def _pipe_without_pipefail(step_text: str) -> list[str]:
        """Command lines that pipe the stability command into another one without `set -o pipefail`.

        The default shell of a step is `bash -e` without pipefail: `cmd | tee file` returns the exit code of `tee`,
        so a red stability run would end the step green. The `run: |` block marker is not a pipe."""
        body = re.sub(r"(?m)^\s*run:\s*[|>][+-]?\s*$", "", step_text)
        if "pipefail" in body:
            return []
        return [line.strip() for line in body.splitlines() if re.search(r"(?<![|])[|](?![|])", line)]

    def test_a_pipe_into_another_command_is_caught_unless_the_step_sets_pipefail(self):
        piped = "        run: |\n          python3 scripts/gate.py stability --repeat 5 | tee out.txt\n"

        self.assertEqual(
            self._pipe_without_pipefail(piped), ["python3 scripts/gate.py stability --repeat 5 | tee out.txt"])
        self.assertEqual(self._pipe_without_pipefail("        run: |\n          set -o pipefail\n          a | tee b\n"), [])
        self.assertEqual(self._pipe_without_pipefail("        run: >-\n          python3 scripts/gate.py stability\n"), [])

    def test_stability_command_does_not_change_the_ci_tests_or_the_closing(self):
        ci = (self.WORKFLOWS / "ci.yml").read_text(encoding="utf-8")

        self.assertNotRegex(ci, r"gate\.py\s+stability")


if __name__ == "__main__":
    unittest.main()
