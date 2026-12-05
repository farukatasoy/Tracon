"""Tests of TRX reading, duration records, module time budgets and isolated reruns."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class GateTrxTests(GateTestHelpers, unittest.TestCase):
    """TRX paths, results and duration records."""

    def test_ci_and_gate_use_the_same_trx_path_and_flags(self):
        # The gate (gate.py) and CI (ci.yml) are two SEPARATELY written commands, and changing the
        # TRX path on one side silently empties the other: the CI upload finds no artifact
        # (`if-no-files-found: ignore`) and nobody notices.
        ci = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        test_lines = [
            line.strip() for line in ci.splitlines()
            if line.strip().startswith("run: dotnet test ") and "Tracon" in line
        ]

        # Test jobs are one step per module (`--project`); the solution command remains only in the culture job
        # (a solution filter without Docker). All of them carry the same TRX flags and do not build (`--no-build`).
        self.assertGreaterEqual(len([line for line in test_lines if "--solution" in line]), 1, test_lines)
        projects = {re.search(r"--project tests/([\w.]+)/", line).group(1) for line in test_lines if "--project" in line}
        self.assertGreaterEqual(len(projects), 25, projects)  # so the parser cannot silently fall to zero if it goes stale
        for line in test_lines:
            self.assertNotIn("-maxcpucount", line)
            self.assertIn(" --no-build", line)
            if "--solution" in line:
                # The solution command runs the modules one by one; a single-project command has no parallel modules.
                self.assertIn("--max-parallel-test-modules 1", line)
            self.assertIn("--report-trx", line)
            self.assertIn(f"--results-directory {gate.TEST_RESULTS_DIRECTORY}", line)
            self.assertIn("--results-directory-layout per-module", line)
        self.assertIn(f"path: {gate.TEST_RESULTS_DIRECTORY}/**/*.trx", ci)
        self.assertNotIn("TestResults/*.trx", ci)

    def test_ci_test_jobs_do_not_show_a_red_or_empty_run_as_green(self):
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")

        self.assertEqual(_ci_silent_green_problems(text), [])
        # The parser really reads (it must not silently see zero jobs): thirteen jobs use restore, fourteen jobs
        # define restore, fourteen TRX uploads.
        users = [name for name in _ci_jobs(text) if "steps.restore" in _job_block(text, name)]
        self.assertGreaterEqual(len(users), 13, users)
        self.assertGreaterEqual(text.count("        id: restore\n"), 14)
        self.assertGreaterEqual(text.count("path: artifacts/test-results/**/*.trx\n"), 14)

        def mutated(old: str, replacement: str) -> list[str]:
            self.assertIn(old, text)
            return _ci_silent_green_problems(text.replace(old, replacement, 1))

        restore = "      - name: Restore the dependencies\n        id: restore\n"
        self.assertEqual(len(mutated(restore, "      - name: Restore the dependencies\n")), 1)
        self.assertEqual(len(mutated(restore, "      - name: Restore the dependencies\n        id: restor\n")), 1)
        trx_tail = "          if-no-files-found: error\n          overwrite: true\n"
        self.assertEqual(len(mutated(trx_tail, "          if-no-files-found: ignore\n          overwrite: true\n")), 1)
        self.assertEqual(len(mutated(trx_tail, "          if-no-files-found: error\n")), 1)
        self.assertEqual(
            len(mutated("          name: nuget-packages\n", "          name: nuget-packages\n          overwrite: true\n")), 1)
        self.assertEqual(
            len(mutated("          name: bin-${{ matrix.os }}\n", "          name: bin-${{ matrix.os }}\n          overwrite: true\n")), 1)

    def test_every_ci_test_job_describes_the_runner_and_uploads_the_failure_evidence(self):
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        test_jobs = [name for name in _ci_jobs(text) if "path: artifacts/test-results/**/*.trx" in _job_block(text, name)]
        self.assertGreaterEqual(len(test_jobs), 14, test_jobs)
        for name in test_jobs:
            block = _job_block(text, name)
            self.assertIn("uses: ./.github/actions/runner-card", block, name)
            self.assertIn("path: artifacts/test-results/**/evidence*/**", block, name)

    def test_windows_test_jobs_use_the_runners_own_temporary_directory_before_the_first_test(self):
        # Measured on nine Windows jobs: a SQLite commit loop in the system temporary directory was 9 to 30 times slower
        # than in the runner's own (the card prints both). Test databases live in the temporary directory.
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        windows = [name for name in _ci_jobs(text)
                   if "runs-on: windows-latest" in _job_block(text, name)
                   and "path: artifacts/test-results/**/*.trx" in _job_block(text, name)]
        self.assertEqual(len(windows), 3, windows)
        for name in windows:
            block = _job_block(text, name)
            move = block.find('echo "TEMP=$RUNNER_TEMP" >> "$GITHUB_ENV"')
            self.assertGreater(move, -1, name)
            self.assertIn('echo "TMP=$RUNNER_TEMP" >> "$GITHUB_ENV"', block, name)
            self.assertLess(move, block.find("dotnet test"), name)
            # The card is taken before the move, so it keeps describing the machine as it is.
            self.assertLess(block.find("uses: ./.github/actions/runner-card"), move, name)

    def test_the_failure_evidence_is_proved_by_a_failing_test_on_ubuntu_and_on_windows(self):
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        for kind in ("pulse", "host", "page"):
            systems = {
                "windows" if "runs-on: windows-latest" in _job_block(text, name) else "ubuntu"
                for name in _ci_jobs(text)
                if f"uses: ./.github/actions/evidence-selftest\n        with:\n          kind: {kind}\n" in _job_block(text, name)
            }
            self.assertEqual(systems, {"ubuntu", "windows"}, kind)

    def test_the_failure_evidence_proof_runs_after_a_red_test_step(self):
        # A step without `if:` (or with `success()`) is skipped when the test step before it fails, and a
        # real red would then also skip the proof that the evidence exists: the one case it is there for.
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        steps = text.count("uses: ./.github/actions/evidence-selftest\n")
        condition = "        if: ${{ !cancelled() && steps.restore.outcome == 'success' }}\n        uses: ./.github/actions/evidence-selftest\n"

        self.assertGreaterEqual(steps, 6)
        self.assertEqual(self._selftest_condition_problems(text), [])
        for broken in (
            "        if: ${{ success() }}\n        uses: ./.github/actions/evidence-selftest\n",
            "        uses: ./.github/actions/evidence-selftest\n",
            "        if: ${{ !cancelled() }}\n        uses: ./.github/actions/evidence-selftest\n",
        ):
            self.assertEqual(len(self._selftest_condition_problems(text.replace(condition, broken, 1))), 1, broken)

    def test_old_trx_location_is_no_longer_scanned(self):
        # The TRX is written to `--results-directory`, not to the TestResults/ next to the binary.
        # A file at the old path does NOT COUNT AS A FAILED TEST - otherwise the scanned place and
        # the written place diverge and the diagnosis silently stays empty.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            old = root / "artifacts" / "bin" / "P" / "release" / "TestResults"
            old.mkdir(parents=True)
            (old / "r.trx").write_text(
                '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>'
                '<UnitTestResult testName="N.S.Failing" outcome="Failed" /></Results></TestRun>',
                encoding="utf-8")

            self.assertEqual(gate.failed_tests_from_trx(0, root), [])

    def test_trx_output_folder_is_read_from_codebase_else_single_target_release_is_assumed(self):
        # The branch without `codeBase` was untested. For a multi-target leg the TRX names the folder;
        # without `codeBase` the `release` folder of a single-target project is assumed.
        def tree(method: str):
            return ElementTree.ElementTree(ElementTree.fromstring(
                '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
                f"<TestDefinitions><UnitTest>{method}</UnitTest></TestDefinitions></TestRun>"))

        self.assertEqual(
            gate._trx_output_directory(tree('<TestMethod codeBase="C:\\r\\bin\\P\\release_net10.0\\P.dll" name="M" />')),
            "release_net10.0")
        self.assertEqual(
            gate._trx_output_directory(tree('<TestMethod codeBase="/r/bin/P/release/P.dll" name="M" />')),
            "release")
        self.assertEqual(gate._trx_output_directory(tree('<TestMethod name="M" />')), "release")
        self.assertEqual(gate._trx_output_directory(tree('<TestMethod codeBase="P.dll" name="M" />')), "release")

    def test_green_run_with_zero_tests_counts_as_red(self):
        # NEGATIVE CHECK: exit code 0 does not mean "tests ran". If there is no TRX
        # or it is empty, the gate does not return GREEN.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            with contextlib.redirect_stdout(io.StringIO()) as output:
                self.assertEqual(gate.require_executed_tests(0, root), gate.ZERO_TESTS_EXIT_CODE)
            self.assertIn("no executed test exists", output.getvalue())

            self._trx(root, "P", [("N.S.Passing", "Passed"), ("N.S.Failing", "Failed")])
            self._trx(root, "Q", [("N.S.Passing", "Passed")], output_dir="release_net10.0")
            with contextlib.redirect_stdout(io.StringIO()) as output:
                self.assertEqual(gate.require_executed_tests(0, root), 0)
            self.assertIn("3 tests, 2 modules", output.getvalue())

    def test_run_commands_stops_when_exit_code_is_zero_but_no_tests_ran(self):
        runner = mock.Mock(return_value=mock.Mock(returncode=0))
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(gate, "executed_tests_from_trx", return_value=(0, 0)), \
                contextlib.redirect_stdout(io.StringIO()):
            result = gate.run_commands(
                "test", [gate.full_solution_test_command()], runner=runner,
                measurement_path=pathlib.Path(directory) / "m.jsonl")

        self.assertEqual(result, gate.ZERO_TESTS_EXIT_CODE)

    def test_run_commands_does_not_fail_a_command_that_wants_no_trx_for_zero_tests(self):
        # `dotnet build` or a single-project command produces no TRX; the gate does not ask them for a count.
        runner = mock.Mock(return_value=mock.Mock(returncode=0))
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(gate, "executed_tests_from_trx", return_value=(0, 0)), \
                contextlib.redirect_stdout(io.StringIO()):
            result = gate.run_commands(
                "test", [gate.Command(("dotnet", "build", "Tracon.slnx")), gate._dotnet_test_project("P")],
                runner=runner, measurement_path=pathlib.Path(directory) / "m.jsonl")

        self.assertEqual(result, 0)

    def test_contract_package_keeps_the_xunit_lower_bound(self):
        # If the `PackageVersion` of the two sub-packages rises to 4.x, the package
        # silently forces an xunit.v3 3.x consumer. The gate looks at the nuspec.
        project = "Tracon.Testing.Contracts.Xunit"
        good = ('<dependency id="xunit.v3.extensibility.core" version="3.2.2" exclude="Build,Analyzers" />'
               '<dependency id="xunit.v3.assert" version="3.2.2" />')
        self.assertEqual(gate.dependency_floor_errors(project, good + good), [])
        self.assertEqual(gate.dependency_floor_errors("Tracon.Core", ""), [])

        raised = good.replace('"xunit.v3.assert" version="3.2.2"', '"xunit.v3.assert" version="4.0.2"')
        errors = gate.dependency_floor_errors(project, raised)
        self.assertEqual(len(errors), 1)
        self.assertIn("the xunit.v3.assert lower bound is 4.0.2", errors[0])

        missing = gate.dependency_floor_errors(project, '<dependency id="xunit.v3.assert" version="3.2.2" />')
        self.assertEqual(len(missing), 1)
        self.assertIn("the xunit.v3.extensibility.core dependency is missing from the nuspec", missing[0])

    def test_repo_xunit_lower_bound_matches_the_props_file(self):
        props = (ROOT / "Directory.Packages.props").read_text(encoding="utf-8")
        for package, lower_bound in gate.SHIPPED_DEPENDENCY_FLOORS["Tracon.Testing.Contracts.Xunit"].items():
            self.assertIn(f'<PackageVersion Include="{package}" Version="{lower_bound}" />', props)

    def test_single_project_command_uses_the_project_flag(self):
        self.assertEqual(
            gate._dotnet_test_project("P").args,
            ("dotnet", "test", "--project", "tests/P/P.csproj", "-c", "Release", "--no-build"))

    def test_trx_yields_only_the_failed_test(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx(root, "Tracon.Ui.E2ETests", [
                ("Tracon.Ui.E2ETests.UiTests.Passing", "Passed"),
                ("Tracon.Ui.E2ETests.UiTests.Failing", "Failed"),
                ("Tracon.Ui.E2ETests.UiTests.Skipped", "NotExecuted"),
            ])

            failed = gate.failed_tests_from_trx(0, root)

        self.assertEqual(
            failed, [gate.FailedTest("Tracon.Ui.E2ETests", "release", "Tracon.Ui.E2ETests.UiTests.Failing")])

    def test_multi_tfm_trx_is_found_with_its_leg(self):
        # Had only release/ been scanned, a test failing on the net11.0 leg
        # would never be reported and the isolated run would not trigger either.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx(root, "Tracon.Core.UnitTests", [("N.S.Failing", "Failed")], output_dir="release_net11.0")
            self._trx(root, "Tracon.Core.UnitTests", [("N.S.Failing", "Passed")], output_dir="release_net10.0")

            failed = gate.failed_tests_from_trx(0, root)

        self.assertEqual(failed, [gate.FailedTest("Tracon.Core.UnitTests", "release_net11.0", "N.S.Failing")])
        self.assertEqual(failed[0].label, "Tracon.Core.UnitTests (net11.0)")

    def test_stale_trx_is_not_counted(self):
        # The TRX of the previous run is not a failed test of this run.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx(root, "Tracon.Core.UnitTests", [("X.Y.Old", "Failed")])

            self.assertEqual(gate.failed_tests_from_trx(time.time() + 60, root), [])

    def test_isolated_run_keeps_the_exit_code_but_gives_a_verdict(self):
        # CLASS: "fails in the full run, passes in isolation" was recorded SEVEN times and each
        # time the distinction was made by hand (usually by running the FULL suite a second time,
        # ~9 min). The gate does NOT loosen: this only names the next step.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            binary = root / "artifacts" / "bin" / "P" / "release"
            binary.mkdir(parents=True)
            (binary / "P").write_text("", encoding="utf-8")
            runner = mock.Mock(return_value=mock.Mock(returncode=0))

            with contextlib.redirect_stdout(io.StringIO()) as output:
                verdicts = gate.isolate_failed_tests(
                    [gate.FailedTest("P", "release", "N.S.Failing")], runner=runner, root=root)

        self.assertEqual(verdicts, [("P", "N.S.Failing", True)])
        self.assertIn("--filter-method", runner.call_args.args[0])
        self.assertIn("*Failing*", runner.call_args.args[0])
        self.assertIn("PASSED in isolation", output.getvalue())
        self.assertIn("do not rerun the suite", output.getvalue())
        self.assertIn("root cause", output.getvalue())
        self.assertIn("product race", output.getvalue())
        self.assertNotIn("RERUN", output.getvalue())

    def test_duration_record_writes_milliseconds_per_test(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_durations(root, "P", [("N.S.A", "00:00:01.5000000"), ("N.S.B", "00:01:00.0100000")])

            with contextlib.redirect_stdout(io.StringIO()):
                path = gate.record_test_durations(0.0, root=root)

            with gzip.open(path, "rt", encoding="utf-8") as file:
                record = json.load(file)

        self.assertEqual(record["modules"], {"P/net10.0_arm64": {"N.S.A": 1500, "N.S.B": 60010}})

    def test_duration_record_keeps_the_longest_of_same_named_tests(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_durations(root, "P", [("N.S.A", "00:00:00.1000000"), ("N.S.A", "00:00:00.3000000")])

            with contextlib.redirect_stdout(io.StringIO()):
                path = gate.record_test_durations(0.0, root=root)

            with gzip.open(path, "rt", encoding="utf-8") as file:
                record = json.load(file)

        self.assertEqual(record["modules"]["P/net10.0_arm64"], {"N.S.A": 300})

    def test_duration_record_without_trx_writes_no_file(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)

            self.assertIsNone(gate.record_test_durations(0.0, root=root))
            self.assertFalse((root / gate.TEST_DURATIONS_DIRECTORY).exists())

    def test_duration_record_skips_an_unparseable_duration(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_durations(root, "P", [("N.S.A", "garbled"), ("N.S.B", "00:00:00.0020000")])

            with contextlib.redirect_stdout(io.StringIO()):
                path = gate.record_test_durations(0.0, root=root)

            with gzip.open(path, "rt", encoding="utf-8") as file:
                record = json.load(file)

        self.assertEqual(record["modules"]["P/net10.0_arm64"], {"N.S.B": 2})

    def test_duration_record_does_not_break_the_gate_on_a_malformed_trx(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            folder = root / gate.TEST_RESULTS_DIRECTORY / "P" / "net10.0_arm64"
            folder.mkdir(parents=True)
            (folder / "result.trx").write_text("<TestRun", encoding="utf-8")

            self.assertIsNone(gate.record_test_durations(0.0, root=root))

    def test_duration_record_does_not_break_the_gate_on_an_empty_trx(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_durations(root, "P", [])

            with contextlib.redirect_stdout(io.StringIO()):
                path = gate.record_test_durations(0.0, root=root)

            with gzip.open(path, "rt", encoding="utf-8") as file:
                record = json.load(file)

        self.assertEqual(record["modules"], {"P/net10.0_arm64": {}})

    def test_duration_record_warns_when_unwritable_and_does_not_break_the_gate(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_durations(root, "P", [("N.S.A", "00:00:00.0010000")])

            with mock.patch.object(gate.gzip, "open", side_effect=OSError("disk full")), \
                    contextlib.redirect_stdout(io.StringIO()) as output:
                self.assertIsNone(gate.record_test_durations(0.0, root=root))

        self.assertIn("could not be written", output.getvalue())

    def test_duration_record_deletes_old_files(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_durations(root, "P", [("N.S.A", "00:00:00.0010000")])
            records = root / gate.TEST_DURATIONS_DIRECTORY
            records.mkdir(parents=True)
            for order in range(gate.TEST_DURATIONS_KEEP + 3):
                (records / f"20000101T0000{order:02d}Z.json.gz").write_bytes(b"")

            with contextlib.redirect_stdout(io.StringIO()):
                gate.record_test_durations(0.0, root=root)

            remaining = sorted(path.name for path in records.glob("*.json.gz"))

        self.assertEqual(len(remaining), gate.TEST_DURATIONS_KEEP)
        self.assertNotIn("20000101T000000Z.json.gz", remaining)

    def test_a_module_over_its_time_budget_is_printed_and_recorded_and_the_report_has_no_exit_code(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            measurements = root / "measurements.jsonl"
            self._trx_with_times(root, "P", "2026-11-09T11:03:40.3574990Z", "2026-11-09T11:12:25.866393Z")

            with contextlib.redirect_stdout(io.StringIO()) as output:
                exceeded = gate.report_module_times(0.0, root=root, limits={"P": 1}, measurement_path=measurements)
            rows = [json.loads(line) for line in measurements.read_text(encoding="utf-8").splitlines()]

        self.assertEqual(exceeded, ["P/net10.0_arm64 526 s > 1 s"])
        self.assertIn("P/net10.0_arm64 526 s > 1 s", output.getvalue())
        self.assertIn("the exit code stays with the tests", output.getvalue())
        self.assertIn("measure", output.getvalue())
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]["command"], "gate.py module-time P/net10.0_arm64")
        self.assertEqual(rows[0]["duration_seconds"], 525.509)
        self.assertEqual(rows[0]["limit_seconds"], 1)
        self.assertEqual(rows[0]["exit_code"], 0)

    def test_a_measurement_file_that_cannot_be_written_warns_and_the_report_still_returns(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_times(root, "P", "2026-11-09T11:00:00Z", "2026-11-09T11:10:00Z")

            with contextlib.redirect_stdout(io.StringIO()) as output:
                # A directory cannot be opened for appending.
                exceeded = gate.report_module_times(0.0, root=root, limits={"P": 1}, measurement_path=root)

        self.assertEqual(exceeded, ["P/net10.0_arm64 600 s > 1 s"])
        self.assertIn("could not be written", output.getvalue())

    def test_a_command_row_that_cannot_be_written_warns_and_the_exit_code_is_untouched(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            outcome = gate._Outcome(gate.Command(("first",)), 3, 0.0, 1.0)

            with contextlib.redirect_stdout(io.StringIO()) as output:
                # A directory cannot be opened for appending; every command row goes through the same writer.
                exit_code = gate._report("test", outcome, root)
                gate._record_measurement("test", outcome.command, 0.0, 0, root)

        self.assertEqual(exit_code, 3)
        self.assertEqual(output.getvalue().count("could not be written"), 2)

    def test_module_under_its_time_limit_is_printed_and_leaves_no_row(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_times(root, "P", "2026-11-09T11:00:00Z", "2026-11-09T11:03:59.9Z")

            measurements = root / "measurements.jsonl"
            with contextlib.redirect_stdout(io.StringIO()) as output:
                exceeded = gate.report_module_times(0.0, root=root, limits={"P": 240}, measurement_path=measurements)

            self.assertFalse(measurements.exists(), "a module inside its budget leaves no row")
        self.assertEqual(exceeded, [])
        self.assertIn("P/net10.0_arm64: 240 s · limit 240 s · left 0 s (0%)", output.getvalue())

    def test_module_without_a_limit_does_not_break_the_gate_but_its_time_is_reported(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_times(root, "Q", "2026-11-09T11:00:00Z", "2026-11-09T13:00:00Z")

            with contextlib.redirect_stdout(io.StringIO()) as output:
                exceeded = gate.report_module_times(
                    0.0, root=root, limits={"P": 1}, measurement_path=root / "measurements.jsonl")

        self.assertEqual(exceeded, [])
        self.assertIn("Q/net10.0_arm64: 7200 s · no limit", output.getvalue())

    def test_trx_with_an_unreadable_duration_warns_and_does_not_break_the_gate(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_durations(root, "P", [("N.S.A", "00:00:01")])

            with contextlib.redirect_stdout(io.StringIO()) as output:
                exceeded = gate.report_module_times(
                    0.0, root=root, limits={"P": 1}, measurement_path=root / "measurements.jsonl")

        self.assertEqual(exceeded, [])
        self.assertIn("could not be read", output.getvalue())

    def test_trx_timestamp_reads_a_seven_digit_fraction_and_the_time_zone(self):
        self.assertAlmostEqual(
            gate._trx_instant("2026-11-09T11:00:01.1234567+01:00") - gate._trx_instant("2026-11-09T10:00:00Z"),
            1.123456, places=5)
        self.assertIsNone(gate._trx_instant("yesterday"))
        self.assertIsNone(gate._trx_instant(None))

    def test_module_time_budgets_only_fall_and_belong_to_real_modules(self):
        # Budgets only fall; this test pins today's values so that a raise
        # or a deletion of a budget cannot go unnoticed (the rule stated in the gate.py comment).
        # Adding a new entry means adding a row to this table too; an existing row can only be lowered.
        pinned = {
            "Tracon.SqlServer.IntegrationTests": 400,
            "Tracon.TwoNode.IntegrationTests": 540,
            "Tracon.Ui.E2ETests": 40,
            "Tracon.AspNetCore.FunctionalTests": 400,
            "Tracon.PostgreSql.IntegrationTests": 170,
            "Tracon.Package.Tests": 310,
            "Tracon.Core.UnitTests": 50,
            "Tracon.Workflows.UnitTests": 40,
            "Tracon.Generators.UnitTests": 30,
            "Tracon.Sqlite.IntegrationTests": 90,
        }
        budgets = gate.TEST_MODULE_TIME_LIMITS_SECONDS

        for module, limit in pinned.items():
            with self.subTest(module=module):
                self.assertIn(module, budgets, "a budget cannot be deleted")
                self.assertLessEqual(budgets[module], limit, "a budget cannot be raised")
        modules = set(_slnx_test_modules())
        self.assertEqual(sorted(set(budgets) - modules), [], "a budget must belong to a test module")
        self.assertTrue(all(isinstance(limit, int) and limit > 0 for limit in budgets.values()))

    def test_green_full_run_reports_the_module_times_and_a_module_over_its_budget_keeps_exit_zero(self):
        command = gate.full_solution_test_command()
        with mock.patch.object(gate, "require_executed_tests", return_value=0), \
                mock.patch.object(gate, "report_module_times", return_value=["P/net10.0_arm64 526 s > 500 s"]) as limit, \
                mock.patch.object(gate, "record_test_durations"), \
                mock.patch.object(gate, "isolate_failed_tests", return_value=[]), \
                mock.patch.object(gate, "failed_tests_from_trx", return_value=[]), \
                mock.patch.object(gate, "_record_measurement"), \
                contextlib.redirect_stdout(io.StringIO()):
            code = gate.run_commands("test", [command], runner=mock.Mock(return_value=mock.Mock(returncode=0)))

        self.assertEqual(code, 0)
        limit.assert_called_once()

    def test_red_full_run_keeps_its_exit_code_and_prints_no_time_report(self):
        # The reason for the red is the failing test; the time of a run that did not finish says nothing about a budget.
        code, limit = self._time_limited_run(gate.full_solution_test_command(), exit_code=2)

        self.assertEqual(code, 2)
        limit.assert_not_called()

    def test_dotnet_test_that_wants_no_trx_prints_no_time_report(self):
        command = gate.Command(("dotnet", "test", "--project", "P.csproj"))
        self.assertFalse(gate.reports_trx(command))

        code, limit = self._time_limited_run(command, exit_code=0)

        self.assertEqual(code, 0)
        limit.assert_not_called()

    def test_isolated_run_executes_the_binary_of_the_failing_leg(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            for output_dir in ("release_net10.0", "release_net11.0"):
                binary = root / "artifacts" / "bin" / "P" / output_dir
                binary.mkdir(parents=True)
                (binary / "P").write_text("", encoding="utf-8")
            runner = mock.Mock(return_value=mock.Mock(returncode=1))

            with contextlib.redirect_stdout(io.StringIO()) as output:
                verdicts = gate.isolate_failed_tests(
                    [gate.FailedTest("P", "release_net11.0", "N.S.Failing")], runner=runner, root=root)

        self.assertEqual(pathlib.PurePath(runner.call_args.args[0][0]).parts[-2], "release_net11.0")
        self.assertEqual(verdicts, [("P (net11.0)", "N.S.Failing", False)])
        self.assertIn("P (net11.0) · N.S.Failing", output.getvalue())

    def test_test_failing_in_isolation_too_is_a_real_regression(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            binary = root / "artifacts" / "bin" / "P" / "release"
            binary.mkdir(parents=True)
            (binary / "P").write_text("", encoding="utf-8")
            runner = mock.Mock(return_value=mock.Mock(returncode=1))

            with contextlib.redirect_stdout(io.StringIO()) as output:
                verdicts = gate.isolate_failed_tests(
                    [gate.FailedTest("P", "release", "N.S.Failing")], runner=runner, root=root)

        self.assertEqual(verdicts, [("P", "N.S.Failing", False)])
        self.assertIn("REAL regression", output.getvalue())

    def test_isolated_rerun_stops_at_its_limit_when_a_whole_project_is_red(self):
        # A fixture that cannot start fails every test of its project at once. Rerunning each one alone
        # started a container per test: 1875 failures kept one gate busy for hours. The diagnosis only
        # needs a sample; the rest is named and left alone.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            binary = root / "artifacts" / "bin" / "P" / "release"
            binary.mkdir(parents=True)
            (binary / "P").write_text("", encoding="utf-8")
            runner = mock.Mock(return_value=mock.Mock(returncode=1))
            failures = [gate.FailedTest("P", "release", f"N.S.Failing{index}") for index in range(gate.ISOLATED_RERUN_LIMIT + 30)]

            with contextlib.redirect_stdout(io.StringIO()) as output:
                verdicts = gate.isolate_failed_tests(failures, runner=runner, root=root)

        self.assertEqual(runner.call_count, gate.ISOLATED_RERUN_LIMIT)
        self.assertEqual(len(verdicts), gate.ISOLATED_RERUN_LIMIT)
        self.assertIn("30 more failed tests were not rerun", output.getvalue())
        self.assertIn("first failure", output.getvalue())

    # --- failure evidence: message, stack trace, ring record ---------------------------

    @staticmethod
    def _trx_with_error(root: pathlib.Path, project: str, name: str, error_info: str) -> None:
        folder = root / gate.TEST_RESULTS_DIRECTORY / project / "net10.0_arm64"
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "r.trx").write_text(
            '<?xml version="1.0"?><TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>'
            f'<UnitTestResult testName="{name}" outcome="Failed"><Output>{error_info}</Output></UnitTestResult>'
            '</Results></TestRun>',
            encoding="utf-8")

    def test_the_message_and_stack_trace_of_a_failed_test_are_read_from_the_trx(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_error(
                root, "P", "N.S.Failing",
                "<ErrorInfo><Message>Shouldly.ShouldAssertException : 1\n    should be\n2</Message>"
                "<StackTrace>   at N.S.Failing() in /x/S.cs:line 9</StackTrace></ErrorInfo>")

            failed = gate.failed_tests_from_trx(0, root)

        self.assertEqual(len(failed), 1)
        self.assertEqual(failed[0].name, "N.S.Failing")
        self.assertEqual(failed[0].message, "Shouldly.ShouldAssertException : 1\n    should be\n2")
        self.assertEqual(failed[0].stack_trace, "   at N.S.Failing() in /x/S.cs:line 9")

    def test_a_failed_test_without_error_info_keeps_its_name_and_an_empty_message(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_error(root, "P", "N.S.Failing", "")

            failed = gate.failed_tests_from_trx(0, root)

        self.assertEqual(failed, [gate.FailedTest("P", "release", "N.S.Failing", "", "")])

    def test_a_long_message_is_cut_and_says_how_much_was_cut(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            long_text = "x" * (gate.FAILURE_TEXT_LIMIT + 50)
            self._trx_with_error(
                root, "P", "N.S.Failing", f"<ErrorInfo><Message>m</Message><StackTrace>{long_text}</StackTrace></ErrorInfo>")

            failed = gate.failed_tests_from_trx(0, root)

        self.assertEqual(failed[0].message, "m")
        self.assertTrue(failed[0].stack_trace.startswith("x" * gate.FAILURE_TEXT_LIMIT + "\n"))
        self.assertIn("50 more characters", failed[0].stack_trace)

    def test_the_failure_record_carries_module_test_message_stack_trace_load_and_parallelism(self):
        failures = [
            gate.FailedTest("Tracon.Core.UnitTests", "release_net10.0", "N.S.A", "boom", "   at N.S.A()"),
            gate.FailedTest("Tracon.Other", "release", "N.S.B"),
        ]
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            with mock.patch.object(gate.os, "getloadavg", create=True, return_value=(3.456, 2.0, 1.0)), \
                    contextlib.redirect_stdout(io.StringIO()) as output:
                path = gate.record_test_failures(failures, {"Tracon.Core.UnitTests": 2, "*": 1}, root=root)

            record = json.loads(path.read_text(encoding="utf-8"))
            relative = path.relative_to(root).as_posix()

        self.assertTrue(relative.startswith(gate.TEST_FAILURES_DIRECTORY + "/"), relative)
        self.assertTrue(relative.endswith(".json"), relative)
        self.assertEqual(record["load_average"], [3.46, 2.0, 1.0])
        self.assertEqual(record["failures"], [
            {"module": "Tracon.Core.UnitTests (net10.0)", "test": "N.S.A", "message": "boom",
             "stack_trace": "   at N.S.A()", "max_parallel_test_modules": 2},
            {"module": "Tracon.Other", "test": "N.S.B", "message": "", "stack_trace": "",
             "max_parallel_test_modules": 1},
        ])
        self.assertIn(relative, output.getvalue())

    def test_the_failure_record_has_no_load_average_where_the_system_has_none(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            with mock.patch.object(gate.os, "getloadavg", create=True, side_effect=OSError("no load average")), \
                    contextlib.redirect_stdout(io.StringIO()):
                path = gate.record_test_failures([gate.FailedTest("P", "release", "N.S.A")], root=root)

            record = json.loads(path.read_text(encoding="utf-8"))

        self.assertIsNone(record["load_average"])
        self.assertIsNone(record["failures"][0]["max_parallel_test_modules"])

    def test_a_run_without_failures_writes_no_failure_record(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)

            self.assertIsNone(gate.record_test_failures([], {"*": 2}, root=root))
            self.assertFalse((root / gate.TEST_FAILURES_DIRECTORY).exists())

    def test_the_failure_record_keeps_only_the_last_runs(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            records = root / gate.TEST_FAILURES_DIRECTORY
            records.mkdir(parents=True)
            for order in range(gate.TEST_FAILURES_KEEP + 3):
                (records / f"20000101T0000{order:02d}Z.json").write_text("{}", encoding="utf-8")

            with contextlib.redirect_stdout(io.StringIO()):
                path = gate.record_test_failures([gate.FailedTest("P", "release", "N.S.A")], root=root)

            remaining = sorted(item.name for item in records.glob("*.json"))

        self.assertEqual(len(remaining), gate.TEST_FAILURES_KEEP)
        self.assertNotIn("20000101T000000Z.json", remaining)
        self.assertIn(path.name, remaining)

    def test_an_unwritable_failure_record_warns_and_does_not_break_the_gate(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            with mock.patch.object(pathlib.Path, "write_text", side_effect=OSError("disk full")), \
                    contextlib.redirect_stdout(io.StringIO()) as output:
                path = gate.record_test_failures([gate.FailedTest("P", "release", "N.S.A")], root=root)

        self.assertIsNone(path)
        self.assertIn("could not be written", output.getvalue())

    def test_a_red_run_records_its_failures_with_the_parallelism_of_each_project_and_keeps_its_exit_code(self):
        failures = [gate.FailedTest("Tracon.Core.UnitTests", "release_net10.0", "N.S.A", "boom")]
        commands = gate.staged_test_commands()
        with mock.patch.object(gate, "require_executed_tests", return_value=0), \
                mock.patch.object(gate, "report_module_times", return_value=[]), \
                mock.patch.object(gate, "record_test_durations"), \
                mock.patch.object(gate, "failed_tests_from_trx", return_value=failures), \
                mock.patch.object(gate, "record_test_failures") as record, \
                mock.patch.object(gate, "isolate_failed_tests", return_value=[]) as isolate, \
                mock.patch.object(gate, "_record_measurement"), \
                contextlib.redirect_stdout(io.StringIO()):
            code = gate.run_commands(
                "test", commands[:1], runner=mock.Mock(return_value=mock.Mock(returncode=2, stdout="")))

        self.assertEqual(code, 2)
        record.assert_called_once()
        self.assertEqual(record.call_args.args[0], failures)
        self.assertEqual(record.call_args.args[1], {"Tracon.Core.UnitTests": gate.TEST_MAX_CPU_COUNT})
        isolate.assert_called_once()
        self.assertEqual(isolate.call_args.args[0], failures)

    def test_a_failed_test_read_from_a_trx_reaches_the_record_with_its_message_and_its_projects_parallelism(self):
        # The reader and the record are joined by the project name: the TRX folder on one side, the `--project` stem of
        # the gate's own commands on the other. Each half alone stays green if the two names drift apart.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx_with_error(
                root, "Tracon.Core.UnitTests", "N.S.Failing",
                "<ErrorInfo><Message>boom</Message><StackTrace>   at N.S.Failing()</StackTrace></ErrorInfo>")

            with contextlib.redirect_stdout(io.StringIO()):
                path = gate.record_test_failures(
                    gate.failed_tests_from_trx(0, root),
                    gate.max_parallel_test_modules(gate.staged_test_commands()),
                    root=root)

            record = json.loads(path.read_text(encoding="utf-8"))

        self.assertEqual(record["failures"], [
            {"module": "Tracon.Core.UnitTests", "test": "N.S.Failing", "message": "boom",
             "stack_trace": "   at N.S.Failing()", "max_parallel_test_modules": gate.TEST_MAX_CPU_COUNT},
        ])

    def test_parallelism_is_read_per_project_and_a_solution_run_stands_for_the_rest(self):
        parallel = gate.max_parallel_test_modules(gate.staged_test_commands())

        self.assertEqual(parallel["Tracon.Core.UnitTests"], gate.TEST_MAX_CPU_COUNT)
        self.assertEqual(parallel["*"], gate.TEST_MAX_CPU_COUNT)
        for projects in gate.HEAVY_TEST_LANES.values():
            for project in projects:
                self.assertEqual(parallel[project], 1, project)
        self.assertEqual(
            gate.max_parallel_test_modules([
                gate.Command(("dotnet", "test", "--solution", "a.slnf", "--max-parallel-test-modules", "1")),
                gate.Command(("dotnet", "test", "--solution", "b.slnf", "--max-parallel-test-modules", "2")),
            ]),
            {})

    def test_the_isolated_rerun_prints_the_first_error_line_of_both_runs_and_keeps_its_verdicts(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            binary = root / "artifacts" / "bin" / "P" / "release"
            binary.mkdir(parents=True)
            (binary / "P").write_text("", encoding="utf-8")
            isolated_output = (
                "failed N.S.Failing (33ms)\n"
                "  from /x/P.dll (net10.0|arm64)\n"
                "\n"
                "  Shouldly.ShouldAssertException : isolated reason\n"
                "    at N.S.Failing()\n")
            runner = mock.Mock(return_value=mock.Mock(returncode=2, stdout=isolated_output))
            failure = gate.FailedTest("P", "release", "N.S.Failing", "\nTimeoutException : full run reason\nmore", "")

            with contextlib.redirect_stdout(io.StringIO()) as output:
                verdicts = gate.isolate_failed_tests([failure], runner=runner, root=root)

        self.assertEqual(verdicts, [("P", "N.S.Failing", False)])
        self.assertEqual(runner.call_args.kwargs["stdout"], subprocess.PIPE)
        self.assertIn("full run: TimeoutException : full run reason", output.getvalue())
        self.assertIn("isolated: Shouldly.ShouldAssertException : isolated reason", output.getvalue())
        self.assertNotIn("more", output.getvalue().split("full run:")[1].splitlines()[0])

    def test_a_test_that_passes_in_isolation_prints_no_isolated_error_line(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            binary = root / "artifacts" / "bin" / "P" / "release"
            binary.mkdir(parents=True)
            (binary / "P").write_text("", encoding="utf-8")
            runner = mock.Mock(return_value=mock.Mock(returncode=0, stdout="passed N.S.Failing (1ms)\n"))

            with contextlib.redirect_stdout(io.StringIO()) as output:
                verdicts = gate.isolate_failed_tests(
                    [gate.FailedTest("P", "release", "N.S.Failing", "full run reason")], runner=runner, root=root)

        self.assertEqual(verdicts, [("P", "N.S.Failing", True)])
        self.assertIn("full run: full run reason", output.getvalue())
        self.assertNotIn("isolated:", output.getvalue())


class ModuleTimeBudgetTests(unittest.TestCase):
    """Every test module may carry an absolute wall-time budget; in the closing, a module that has a budget is checked."""

    @staticmethod
    def _trx(root: pathlib.Path, project: str, seconds: float, tfm: str = "net10.0_arm64") -> None:
        folder = root / gate.TEST_RESULTS_DIRECTORY / project / tfm
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "result.trx").write_text(
            '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f'<Times start="2026-11-09T11:00:00Z" finish="{_clock_stamp(seconds)}" />'
            '<Results><UnitTestResult testName="N.S.A" duration="00:00:01" outcome="Passed" /></Results></TestRun>',
            encoding="utf-8")

    def _execute(self, durations: dict[str, float], limits: dict[str, int]) -> tuple[list[str], str]:
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            for project, seconds in durations.items():
                self._trx(root, project, seconds)
            with contextlib.redirect_stdout(io.StringIO()) as output:
                exceeded = gate.report_module_times(
                    0.0, root=root, limits=limits, measurement_path=root / "measurements.jsonl")
        return exceeded, output.getvalue()

    def test_report_lists_every_module_with_its_time_and_budget_share_slowest_first(self):
        exceeded, text = self._execute({"A": 100, "B": 300, "C": 50}, {"A": 200, "B": 400})

        self.assertEqual(exceeded, [])
        lines = [line.strip() for line in text.splitlines() if "net10.0_arm64" in line]
        self.assertEqual(lines, [
            "B/net10.0_arm64: 300 s · limit 400 s · left 100 s (25%)",
            "A/net10.0_arm64: 100 s · limit 200 s · left 100 s (50%)",
            "C/net10.0_arm64: 50 s · no limit",
        ])

    def test_a_slow_module_without_a_budget_is_only_reported_and_one_over_its_budget_is_named(self):
        exceeded, text = self._execute({"Slow": 5000, "Limited": 61}, {"Limited": 60})

        self.assertEqual(exceeded, ["Limited/net10.0_arm64 61 s > 60 s"])
        self.assertIn("Limited/net10.0_arm64: 61 s · limit 60 s · EXCEEDED by 1 s", text)
        self.assertIn("Limited/net10.0_arm64 61 s > 60 s", text)
        self.assertNotIn("Slow/net10.0_arm64 5000 s >", text)

    def test_a_module_is_inside_its_budget_exactly_at_the_limit_and_named_one_second_over(self):
        self.assertEqual(self._execute({"A": 60}, {"A": 60})[0], [])
        self.assertEqual(self._execute({"A": 61}, {"A": 60})[0], ["A/net10.0_arm64 61 s > 60 s"])

    def test_budget_is_per_module_and_each_tfm_leg_is_checked_separately(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx(root, "A", 30, "net10.0_arm64")
            self._trx(root, "A", 90, "net9.0_arm64")
            with contextlib.redirect_stdout(io.StringIO()) as output:
                exceeded = gate.report_module_times(
                    0.0, root=root, limits={"A": 60}, measurement_path=root / "measurements.jsonl")

        self.assertEqual(exceeded, ["A/net9.0_arm64 90 s > 60 s"])
        self.assertIn("A/net9.0_arm64 90 s > 60 s", output.getvalue())
        self.assertNotIn("A/net10.0_arm64 30 s >", output.getvalue())

    def test_module_without_a_budget_and_an_unreadable_duration_warns(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            folder = root / gate.TEST_RESULTS_DIRECTORY / "Q" / "net10.0_arm64"
            folder.mkdir(parents=True)
            (folder / "result.trx").write_text(
                '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results/></TestRun>',
                encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()) as output:
                exceeded = gate.report_module_times(
                    0.0, root=root, limits={}, measurement_path=root / "measurements.jsonl")

        self.assertEqual(exceeded, [])
        self.assertIn("Q/net10.0_arm64: the TRX duration could not be read", output.getvalue())

    def test_real_budget_table_uses_real_module_names_and_runs_in_the_closing(self):
        # The table lives in one place; the closing test step reads it by default.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._trx(root, "Tracon.TwoNode.IntegrationTests", gate.TEST_MODULE_TIME_LIMITS_SECONDS[
                "Tracon.TwoNode.IntegrationTests"] + 1)
            with contextlib.redirect_stdout(io.StringIO()):
                exceeded = gate.report_module_times(0.0, root=root, measurement_path=root / "measurements.jsonl")

        self.assertEqual(len(exceeded), 1)

    def test_duration_variability_is_not_checked_in_the_closing(self):
        # Variance checking belongs to the detector (`stability`); the closing knows only the absolute budget.
        commands = [command.display for command in gate.closing_commands("abc123", site=True, performance=True)]

        self.assertFalse(any("stability" in command for command in commands))
        self.assertFalse(any("stability" in command.display for command in gate.staged_test_commands()))
        self.assertFalse(any("stability" in command.display for command in gate.inner_loop_commands(["src/Tracon.Core/A.cs"])))


if __name__ == "__main__":
    unittest.main()
