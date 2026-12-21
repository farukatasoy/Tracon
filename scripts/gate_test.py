"""Tests of the gate stages: inner-loop, preflight, close, generation and the command surface."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class GateStageTests(GateTestHelpers, unittest.TestCase):
    """The command lists of the stages and the workflows that mirror them."""

    def test_frontend_change_opens_the_frontend_in_the_inner_loop(self):
        self.assertTrue(gate.frontend_changed(["src/Tracon.UI/frontend/src/app.tsx"]))
        self.assertFalse(gate.frontend_changed(["src/Tracon.Core/Thing.cs"]))

    def test_inner_loop_that_runs_e2e_builds_with_the_ui(self):
        # A path missing from the map widened the inner loop to a full
        # run, but the build stayed on `-p:TraconFrontendEnabled=false`;
        # without the embedded assets all of E2E failed and a real
        # regression was lost in that noise. Every path that selects E2E (a full
        # run or the E2E project itself) must build with the UI.
        for path in ("src/Unknown.Package/Thing.cs",
                     "tests/Shared/Infrastructure/ProcessRunner.cs",
                     "tests/Tracon.Ui.E2ETests/RunsPageTests.cs"):
            with contextlib.redirect_stdout(io.StringIO()):
                build = gate.inner_loop_commands([path])[0]

            self.assertEqual(build.args[:2], ("dotnet", "build"), path)
            self.assertNotIn("-p:TraconFrontendEnabled=false", build.args, path)

    def test_inner_loop_that_skips_e2e_builds_without_the_ui(self):
        build = gate.inner_loop_commands(["src/Tracon.Core/Thing.cs"])[0]

        self.assertIn("-p:TraconFrontendEnabled=false", build.args)

    def test_inner_loop_base_also_sees_committed_work(self):
        # Once the work was committed, `inner-loop` saw nothing against HEAD,
        # ran only the build and said "green" (two non-compiling
        # <example> blocks stayed invisible for one commit because of this). `--base` supplies the range.
        with mock.patch.object(gate, "changed_paths", return_value=["src/Tracon.Core/Thing.cs"]) as paths, \
                contextlib.redirect_stdout(io.StringIO()):
            code = gate.main(["--print-commands", "inner-loop", "--base", "abc123"])

        self.assertEqual(code, 0)
        paths.assert_called_once_with("abc123")

    def test_inner_loop_with_no_changes_reminds_about_the_base(self):
        with mock.patch.object(gate, "changed_paths", return_value=[]), \
                contextlib.redirect_stdout(io.StringIO()) as output:
            gate.main(["--print-commands", "inner-loop"])

        self.assertIn("--base", output.getvalue())

    def test_closing_commands_carry_the_four_net_gates(self):
        commands = gate.closing_commands("abc123", site=False)
        rendered = [command.display for command in commands]

        self.assertIn("dotnet build Tracon.slnx -c Release", rendered)
        # The full test run is not a single `--solution Tracon.slnx` command; it is staged (StagedTestRunTests).
        for stage in gate.staged_test_commands():
            self.assertIn(stage.display, rendered)
        self.assertNotIn(gate.full_solution_test_command().display, rendered)
        # TraconSkipCleanWorkingTreeCheck: this pack validates the
        # packaging CONTRACT during iteration, not a release candidate - it must
        # not be blocked by the new dirty-tree gate the way `gate.py release` is.
        self.assertIn(
            "dotnet pack Tracon.slnx -c Release --no-build -p:TraconSkipCleanWorkingTreeCheck=true",
            rendered)
        self.assertIn("dotnet format Tracon.slnx --verify-no-changes", rendered)

    def test_closing_starts_with_generation_and_ends_with_the_full_tests(self):
        # October 2026: of 42 red closings, 11 failed on a stale agent map and 11 on a step
        # that ran AFTER the tests. Generation goes first, the most expensive step last.
        rendered = [c.display for c in gate.closing_commands("abc123", site=True, performance=True)]
        generation = [c.display for c in gate.generation_commands()]

        self.assertEqual(rendered[:len(generation)], generation)
        # The tests come last and contiguous: every command of the staged run is `dotnet test`, no other step.
        tests = [c.display for c in gate.staged_test_commands()]
        self.assertEqual(rendered[-len(tests):], tests)
        self.assertEqual(sum(1 for c in rendered if c.startswith("dotnet test")), len(tests))
        tests_start = len(rendered) - len(tests)
        for cheap in (
            "dotnet format Tracon.slnx --verify-no-changes",
            "dotnet pack Tracon.slnx -c Release --no-build -p:TraconSkipCleanWorkingTreeCheck=true",
            "(cd docs-site && npm run check)",
            "python3 scripts/gate.py perf",
        ):
            self.assertLess(rendered.index(cheap), tests_start, cheap)
        # DocFX reads the XML documentation the build writes: the site gate comes after the build.
        self.assertLess(rendered.index("dotnet build Tracon.slnx -c Release"),
                        rendered.index("(cd docs-site && npm run check)"))
        # The site (~35 s, 6 of 11 late reds) comes before format (~2 min).
        self.assertLess(rendered.index("(cd docs-site && npm run check)"),
                        rendered.index("dotnet format Tracon.slnx --verify-no-changes"))

    def test_closing_forces_restore_and_runs_it_before_the_build(self):
        # A cached restore does not see a newly published security advisory
        # (`NU1902`/`NU1903` appear only on a cold or forced restore). The closing
        # proves zero warnings only if it really runs the audit.
        rendered = [c.display for c in gate.closing_commands("abc123", site=False)]

        self.assertIn("dotnet restore Tracon.slnx --force", rendered)
        self.assertLess(rendered.index("dotnet restore Tracon.slnx --force"),
                        rendered.index("dotnet build Tracon.slnx -c Release"))

    def test_closing_generates_the_agent_map_without_checking_it(self):
        # Generating locally makes the check redundant; `--check` stays in CI (ci.yml).
        rendered = [c.display for c in gate.closing_commands("abc123", site=False)]

        self.assertIn("node docs-site/scripts/build-agent-map.mjs", rendered)
        self.assertNotIn("node docs-site/scripts/build-agent-map.mjs --check", rendered)

    def test_generation_builds_the_changelog_pages_before_the_agent_map_reads_them(self):
        # The agent map reads `reference/changelog.md` and `reference/releases/`, which are generated
        # from CHANGELOG.md and ignored by git. On a fresh worktree they are missing, so the map was
        # written without them and differed from the committed one. CI runs the changelog build first.
        rendered = [c.display for c in gate.generation_commands()]

        self.assertIn("node docs-site/scripts/build-changelog.mjs", rendered)
        self.assertLess(rendered.index("node docs-site/scripts/build-changelog.mjs"),
                        rendered.index("node docs-site/scripts/build-agent-map.mjs"))

    def test_public_command_lists_call_no_script_outside_the_public_tree(self):
        # The public tree runs with its own files only: a shipped gate that called a
        # script outside it would fail at its first step.
        commands = [*gate.closing_commands("abc123", site=True, performance=True), *gate.generation_commands()]
        public_script_roots = ("scripts/", "docs-site/scripts/")

        for command in commands:
            # The check names what the public tree has, not what a private tree has: a script a public list runs is
            # under one of its script directories.
            if command.args[0] in ("python3", "node") and command.args[1].endswith((".py", ".mjs")):
                self.assertTrue(command.args[1].startswith(public_script_roots), command.args[1])
                self.assertTrue((ROOT / command.args[1]).is_file(), command.args[1])

    def test_extension_steps_are_added_to_the_public_list(self):
        extension = gate.Extension(
            program="custom/entry.py",
            generation=(gate.Command(("echo", "generate")),),
            after_scan=lambda base: (gate.Command(("echo", base)),),
        )

        rendered = [c.display for c in gate.closing_commands("abc123", site=False, extension=extension)]

        self.assertEqual(rendered[0], "echo generate")
        self.assertEqual(rendered[rendered.index("python3 custom/entry.py scan") + 1], "echo abc123")
        self.assertNotIn("python3 scripts/gate.py scan", rendered)

    def test_scan_roots_work_without_the_optional_directories(self):
        # In the public tree `docs/` carries only two contract directories and there is no other root.
        with tempfile.TemporaryDirectory() as temp_dir:
            root = pathlib.Path(temp_dir)
            (root / "src").mkdir()
            (root / "docs" / "contracts").mkdir(parents=True)
            (root / "docs" / "contracts" / "error-codes.txt").write_text("x", encoding="utf-8")

            self.assertEqual(gate.find_sync_copies(root), [])
            self.assertEqual(gate.find_stale_doc_references(root), [])
            self.assertEqual(gate.find_secrets(root), ([], 0))

    def test_every_ci_job_is_tied_to_the_canonical_repo_guard(self):
        # No job may spend minutes on forks or other copies of the repository.
        jobs = _ci_jobs((ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8"))

        # A tag run does not build; the condition that skips `build` there is the only addition to the guard.
        self.assertEqual(jobs["build"]["if"], f"{CANONICAL_REPO_CONDITION} && !startsWith(github.ref, 'refs/tags/')")
        self.assertEqual(_unguarded_jobs(jobs), [])

    def test_ci_guard_catches_a_job_that_breaks_the_chain(self):
        text = (
            "jobs:\n"
            "  build:\n"
            "    if: github.repository == 'farukatasoy/Tracon'\n"
            "  report:\n"
            "    needs: build\n"
            "    if: always()\n"
            "  summary:\n"
            "    needs: [build]\n"
            "    if: >-\n"
            "      github.ref == 'refs/heads/main' &&\n"
            "      !cancelled()\n"
            "    runs-on: ubuntu-latest\n"
            "  safe:\n"
            "    needs: build\n"
            "    if: always() && github.repository == 'farukatasoy/Tracon'\n"
            "  failed:\n"
            "    needs: build\n"
            "    if: failure()\n"
            "  leaky:\n"
            "    needs: build\n"
            "    if: always() || github.repository == 'farukatasoy/Tracon'\n"
            "  detached:\n"
            "    runs-on: ubuntu-latest\n"
            "  standalone:\n"
            "    if: github.repository == 'farukatasoy/Tracon' && startsWith(github.ref, 'refs/tags/v')\n"
            "  standalone-leaky:\n"
            "    if: startsWith(github.ref, 'refs/tags/v') || github.repository == 'farukatasoy/Tracon'\n"
        )

        jobs = _ci_jobs(text)
        flagged = sorted({problem.split("`")[1] for problem in _unguarded_jobs(jobs)})

        self.assertEqual(jobs["summary"]["if"], "github.ref == 'refs/heads/main' && !cancelled()")
        self.assertEqual(flagged, ["detached", "failed", "leaky", "report", "standalone-leaky", "summary"])

    def test_every_job_of_the_unchained_workflows_carries_the_canonical_repo_guard_itself(self):
        # Weekly jobs must not spend minutes on forks or other copies either. `ci.yml` inherits the guard
        # through `build`, and a workflow pinned to another repository does not run here at all; every remaining
        # workflow file must carry the guard itself.
        files = _unchained_workflow_files(ROOT / ".github" / "workflows")

        self.assertIn("sdk-conformance.yml", [p.name for p in files])
        self.assertIn("openapi-fuzz.yml", [p.name for p in files])
        for file in files:
            jobs = _ci_jobs(file.read_text(encoding="utf-8"))
            with self.subTest(file=file.name):
                self.assertTrue(jobs, "no job found: the parser could not read the file")
                self.assertEqual(_unchained_unguarded_jobs(jobs), [])

    def test_a_workflow_pinned_to_another_repository_is_not_a_workflow_of_this_tree(self):
        elsewhere = "jobs:\n  one:\n    if: github.repository == 'someone/Other'\n"
        here = f"jobs:\n  one:\n    if: {CANONICAL_REPO_CONDITION}\n"
        mixed = elsewhere + "  two:\n    if: " + CANONICAL_REPO_CONDITION + "\n"
        unpinned = "jobs:\n  one:\n    runs-on: ubuntu-latest\n"
        half = elsewhere + "  two:\n    runs-on: ubuntu-latest\n"

        self.assertTrue(_pinned_to_another_repository(_ci_jobs(elsewhere)))
        # Anything that does not clearly belong to another repository stays under the check.
        for text in (here, mixed, unpinned, half, ""):
            with self.subTest(text=text):
                self.assertFalse(_pinned_to_another_repository(_ci_jobs(text)))

    def test_unchained_guard_check_catches_a_missing_and_a_leaky_guard(self):
        genuine = (ROOT / ".github" / "workflows" / "sdk-conformance.yml").read_text(encoding="utf-8")
        guarded = f"    if: {CANONICAL_REPO_CONDITION}\n"
        self.assertIn(guarded, genuine)

        unguarded = _ci_jobs(genuine.replace(guarded, ""))
        leaky = _ci_jobs(genuine.replace(guarded, f"    if: always() || {CANONICAL_REPO_CONDITION}\n"))

        self.assertEqual(_unchained_unguarded_jobs(_ci_jobs(genuine)), [])
        self.assertEqual(len(_unchained_unguarded_jobs(unguarded)), 1)
        self.assertEqual(len(_unchained_unguarded_jobs(leaky)), 1)

    def test_platform_legs_tie_name_environment_variable_and_image_together(self):
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        images = _default_images()

        self.assertTrue(all(images.values()), images)
        self.assertEqual(_matrix_link_problems(text, images), [])
        # The parser really reads: seven PostgreSQL cells, three SQL Server cells.
        self.assertEqual(
            [g["name"] for g in _matrix_entries(_job_block(text, "postgres-matrix"))],
            ["12", "13", "14", "15", "16", "17", "19", "18, ICU tr-TR"])
        self.assertEqual(
            [g["name"] for g in _matrix_entries(_job_block(text, "sqlserver-matrix"))],
            ["2019", "2022, Turkish_CI_AS", "2025"])
        self.assertEqual([g["sqlite"] for g in _matrix_entries(_job_block(text, "sqlite-floor"))], ["3.44.0"])

    def test_platform_leg_turns_red_when_the_tie_breaks(self):
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        images = _default_images()

        typo = text.replace("TRACON_TEST_POSTGRES_IMAGE: ${{ matrix.image }}", "TRACON_TEST_POSTGRES_IMAGE: ${{ matrix.imge }}")
        wrong_image = text.replace("image: pgvector/pgvector:pg13", "image: pgvector/pgvector:pg14")
        no_image = text.replace("          - name: '13'\n            image: pgvector/pgvector:pg13\n", "          - name: '13'\n            image: ''\n")
        sql_year = text.replace("image: mcr.microsoft.com/mssql/server:2019-latest", "image: mcr.microsoft.com/mssql/server:2022-latest")
        empty_version = text.replace("sqlite: '3.44.0'", "sqlite: ''")
        for changed in (typo, wrong_image, no_image, sql_year, empty_version):
            self.assertNotEqual(changed, text)

        self.assertTrue(any("matrix.imge" in s for s in _matrix_link_problems(typo, images)))
        self.assertEqual(len(_matrix_link_problems(wrong_image, images)), 1)
        self.assertIn("13", _matrix_link_problems(wrong_image, images)[0])
        self.assertEqual(len(_matrix_link_problems(no_image, images)), 1)  # empty image = pg18, cell 13
        self.assertEqual(len(_matrix_link_problems(sql_year, images)), 1)
        self.assertEqual(len(_matrix_link_problems(empty_version, images)), 1)

    def test_default_image_legs_run_on_pull_requests_and_pass_no_image_variable(self):
        # PostgreSQL and SQL Server are outside the all-projects leg; the matrices carry only non-default versions
        # and locales and do not run on PRs. The default image is the only place where these two modules run on PRs as well.
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        jobs = _ci_jobs(text)

        for job_name, variable in (
            ("test-postgres", "TRACON_TEST_POSTGRES_IMAGE"),
            ("test-sqlserver", "TRACON_TEST_SQLSERVER_IMAGE"),
        ):
            self.assertIsNone(jobs[job_name]["if"], f"`{job_name}` must run on every event, pull requests included")
            self.assertNotIn(variable, _job_block(text, job_name), f"`{job_name}` uses the fixture's default image")
            self.assertNotIn("matrix.", _job_block(text, job_name))
        for job_name in ("postgres-matrix", "sqlserver-matrix", "sqlite-floor", "culture-matrix"):
            self.assertEqual(jobs[job_name]["if"], "github.event_name != 'pull_request'", job_name)

    def test_ci_runs_every_test_project_exactly_once_on_its_own_operating_system(self):
        # The solution command ran every project on its own; per-module steps silently leave a new test project
        # out. The `test-*` jobs are the all-projects legs: those on ubuntu run the test projects of Tracon.slnx,
        # those on windows run the ones of Tracon.no-docker.slnf EXACTLY ONCE. The matrices (database
        # versions, culture) are separate legs and are not counted here.
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        jobs = _ci_jobs(text)
        # WorkerHarness is not a test; it belongs to the second process.
        slnx = (ROOT / "Tracon.slnx").read_text(encoding="utf-8")
        ubuntu_expected = set(re.findall(r'Path="tests/([\w.]+)/[\w.]+\.csproj"', slnx)) - {"Tracon.WorkerHarness"}
        solution_filter = json.loads((ROOT / "Tracon.no-docker.slnf").read_text(encoding="utf-8"))
        windows_expected = {
            hit.group(1) for path in solution_filter["solution"]["projects"]
            if (hit := re.match(r"tests/([\w.]+)/", path))} - {"Tracon.WorkerHarness"}

        running: dict[str, dict[str, int]] = {"ubuntu-latest": {}, "windows-latest": {}}
        for name in jobs:
            if not name.startswith("test-"):
                continue
            block = _job_block(text, name)
            os_name = re.search(r"(?m)^    runs-on:\s*(\S+)", block).group(1)
            for module in re.findall(r"(?m)^\s+run: dotnet test --project tests/([\w.]+)/", block):
                running[os_name][module] = running[os_name].get(module, 0) + 1

        self.assertGreaterEqual(len(ubuntu_expected), 25)
        self.assertEqual(sorted(running["ubuntu-latest"].items()), [(m, 1) for m in sorted(ubuntu_expected)])
        self.assertEqual(sorted(running["windows-latest"].items()), [(m, 1) for m in sorted(windows_expected)])

    def test_ci_job_graph_is_consistent_and_cancel_rules_are_in_place(self):
        text = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        jobs = _ci_jobs(text)

        for name, job in jobs.items():
            for dependency in job["needs"]:
                self.assertIn(dependency, jobs, f"`{name}` waits for the non-existent job `{dependency}`")
        # No cycle: starting from a job without dependencies, every job can be ordered.
        ordered: set[str] = set()
        while len(ordered) < len(jobs):
            ready = [name for name, job in jobs.items() if name not in ordered and set(job["needs"]) <= ordered]
            self.assertTrue(ready, f"dependency cycle: {sorted(set(jobs) - ordered)}")
            ordered.update(ready)

        # Cancellation: on PRs and main the older run is cancelled; a tag run NEVER; the group of a manual trigger
        # contains `run_id` (so runs triggered one after another for measurement do not cancel each other).
        block = re.search(r"(?m)^concurrency:\n((?:  .*\n)+)", text)
        self.assertIsNotNone(block, "ci.yml has no workflow-level `concurrency:`")
        group = re.search(r"(?m)^  group: (.*)$", block.group(1)).group(1)
        cancel = re.search(r"(?m)^  cancel-in-progress: (.*)$", block.group(1)).group(1)
        self.assertIn("github.event_name == 'workflow_dispatch'", group)
        self.assertIn("github.run_id", group)
        self.assertIn("github.ref", group)
        self.assertIn("!startsWith(github.ref, 'refs/tags/')", cancel)
        self.assertIn("github.event_name != 'workflow_dispatch'", cancel)
        # The gates are not skipped because a change is documentation-only.
        self.assertNotIn("paths-ignore", text)
        self.assertIn("PYTHONUTF8: 1", text)

    def test_generate_command_runs_only_the_generators(self):
        with contextlib.redirect_stdout(io.StringIO()) as output:
            result = gate.main(["--print-commands", "generate"])

        self.assertEqual(result, 0)
        self.assertEqual(
            [line[2:] for line in output.getvalue().splitlines() if line.startswith("$ ")],
            [c.display for c in gate.generation_commands()])

    def test_closing_adds_the_performance_step_conditionally(self):
        with_it = [c.display for c in gate.closing_commands("abc123", site=False, performance=True)]
        without_it = [c.display for c in gate.closing_commands("abc123", site=False, performance=False)]

        self.assertIn("python3 scripts/gate.py perf", with_it)
        self.assertNotIn("python3 scripts/gate.py perf", without_it)

    def test_hot_path_change_triggers_the_performance_gate(self):
        self.assertTrue(gate.performance_gate_triggered(["src/Tracon.Core/Recording/RunEventWriter.cs"]))
        self.assertTrue(gate.performance_gate_triggered(["src/Tracon.Core/Compilation/CompiledAgentCache.cs"]))
        self.assertTrue(gate.performance_gate_triggered(["src/Tracon.Core/Diagnostics/ChatTelemetryLanes.cs"]))
        self.assertTrue(gate.performance_gate_triggered(["src/Tracon.Sql.Shared/Stores/SqlRunStore.cs"]))
        self.assertTrue(gate.performance_gate_triggered(["src/Tracon.Sqlite/Internal/SqliteDataSource.cs"]))
        self.assertTrue(gate.performance_gate_triggered(["src/Tracon.Sqlite/Internal/SqliteDecimalFunctions.cs"]))
        self.assertTrue(gate.performance_gate_triggered(["bench/Tracon.Benchmarks/Program.cs"]))
        self.assertFalse(gate.performance_gate_triggered(["src/Tracon.Core/TraconOptions.cs"]))
        self.assertFalse(gate.performance_gate_triggered([]))

    def test_a_partial_file_of_a_hot_class_triggers_the_performance_gate(self):
        # A hot class split into partial files: every part is on the hot path, not only the main file.
        self.assertTrue(gate.performance_gate_triggered(["src/Tracon.Core/Recording/RunEventWriter.Append.cs"]))
        self.assertTrue(gate.performance_gate_triggered(["src/Tracon.Sql.Shared/Stores/SqlRunStore.Queries.cs"]))
        self.assertFalse(gate.performance_gate_triggered(["src/Tracon.Core/Recording/RunEventWriterOptions.cs"]))
        self.assertFalse(gate.performance_gate_triggered(["src/Tracon.Core/Recording/RunEventWriter.md"]))

    def test_full_test_run_limits_resource_contention(self):
        # At most TEST_MAX_CPU_COUNT test modules at the same time: light stages run that many modules in one command,
        # heavy modules run on that many lanes with a single module per lane.
        stages = gate.staged_test_commands()
        light = [command for command in stages if command.group is None]
        heavy = [command for command in stages if command.group is not None]

        for command in light:
            self.assertEqual(
                command.args[command.args.index("--max-parallel-test-modules") + 1], str(gate.TEST_MAX_CPU_COUNT))
        for command in heavy:
            self.assertEqual(command.args[command.args.index("--max-parallel-test-modules") + 1], "1")
        self.assertEqual(len({command.lane for command in heavy}), gate.TEST_MAX_CPU_COUNT)

    def test_dry_run_runs_no_command(self):
        runner = mock.Mock()
        result = gate.run_commands(
            "test", [gate.Command(("would-not-run",))], runner=runner, dry_run=True)

        self.assertEqual(result, 0)
        runner.assert_not_called()

    def test_missing_command_stops_with_127(self):
        commands = [gate.Command(("dotnet",)), gate.Command(("second",))]
        runner = mock.Mock(side_effect=FileNotFoundError(2, "No such file or directory", "dotnet"))
        with tempfile.TemporaryDirectory() as directory:
            result = gate.run_commands(
                "test", commands, runner=runner, measurement_path=pathlib.Path(directory) / "m.jsonl")

        self.assertEqual(result, 127)
        self.assertEqual(runner.call_count, 1)

    def test_subsystem_error_stops_with_126(self):
        commands = [gate.Command(("dotnet",))]
        runner = mock.Mock(side_effect=OSError("broken pipe"))
        with tempfile.TemporaryDirectory() as directory:
            result = gate.run_commands(
                "test", commands, runner=runner, measurement_path=pathlib.Path(directory) / "m.jsonl")

        self.assertEqual(result, 126)

    def test_missing_git_returns_none_instead_of_a_traceback(self):
        """`_git()` did not catch the FileNotFoundError of `subprocess.run`;
        without git on PATH, `changed_paths()` crashed with a traceback."""
        with mock.patch("subprocess.run", side_effect=FileNotFoundError("git")):
            self.assertIsNone(gate.changed_paths())


class PreflightTests(unittest.TestCase):
    """`preflight` is the cheap part of `close`: no heavy lane, every red in one run, and never two gates at once.

    Measured (November 2026): one closing round ran the closing gate six times. Five of the six reds were in a step
    this command runs in a few minutes; the closing gate stopped at each of them and paid for its heavy lanes again.
    """

    def test_it_runs_generation_the_read_only_group_the_build_core_and_the_light_modules(self):
        commands = gate.preflight_commands("abc")
        text = [command.display for command in commands]

        self.assertEqual(text[: len(gate.generation_commands())], [c.display for c in gate.generation_commands()])
        self.assertIn("dotnet build Tracon.slnx -c Release", text)
        self.assertTrue(any("Tracon.Core.UnitTests.csproj" in line for line in text))
        self.assertTrue(any(gate.FAST_TEST_SOLUTION_FILTER in line for line in text))
        self.assertTrue(any(command.group == gate.READ_ONLY_GROUP for command in commands))

    def test_it_holds_no_heavy_lane_no_pack_no_format_no_remote_state_and_no_performance_gate(self):
        commands = gate.preflight_commands("abc", site=True)
        text = " ; ".join(command.display for command in commands)

        self.assertFalse(any(command.group == gate.HEAVY_TEST_GROUP for command in commands))
        for absent in ("dotnet pack", "dotnet format", "gate.py perf", "remote-state", "IntegrationTests", "Ui.E2ETests"):
            self.assertNotIn(absent, text)

    def test_the_site_gate_is_on_request(self):
        without = [command.display for command in gate.preflight_commands("abc")]
        with_site = [command.display for command in gate.preflight_commands("abc", site=True)]

        self.assertFalse(any("npm run check" in line for line in without))
        self.assertTrue(any("npm run check" in line for line in with_site))

    def test_every_preflight_command_is_a_command_of_the_closing_gate(self):
        closing = {command.display for command in gate.closing_commands("abc")}

        for command in gate.preflight_commands("abc", site=True):
            self.assertIn(command.display, closing)

    def test_preflight_and_close_run_tracon_client_tests_when_openapi_or_client_changes(self):
        for changed in (["docs/openapi/tracon.json"], ["packages/tracon-client/src/client.ts"], None):
            preflight = [command.display for command in gate.preflight_commands("abc", paths=changed)]
            closing = [command.display for command in gate.closing_commands("abc", paths=changed)]
            self.assertIn("(cd packages/tracon-client && npm test)", preflight, changed)
            self.assertIn("(cd packages/tracon-client && npm test)", closing, changed)

        unrelated = [command.display for command in gate.preflight_commands("abc", paths=["src/Tracon.Core/Thing.cs"])]
        self.assertNotIn("(cd packages/tracon-client && npm test)", unrelated)

    def test_a_red_step_does_not_stop_the_run_and_every_red_is_listed(self):
        commands = [gate.Command(("first",)), gate.Command(("second",)), gate.Command(("third",))]
        runner = mock.Mock(side_effect=[mock.Mock(returncode=3), mock.Mock(returncode=0), mock.Mock(returncode=5)])
        out = io.StringIO()
        with tempfile.TemporaryDirectory() as directory, contextlib.redirect_stdout(out):
            result = gate.run_commands(
                "preflight", commands, runner=runner, measurement_path=pathlib.Path(directory) / "m.jsonl",
                keep_going=True)

        self.assertEqual(runner.call_count, 3)
        self.assertEqual(result, 3, "the exit code is the first red one")
        self.assertIn("2 red step(s) in this run", out.getvalue())
        self.assertIn("exit 3: first", out.getvalue())
        self.assertIn("exit 5: third", out.getvalue())

    def test_a_red_build_ends_the_run_and_says_what_was_not_run(self):
        commands = [
            gate.Command(("first",)), gate.Command(("dotnet", "build", "Tracon.slnx")), gate.Command(("later",))]
        runner = mock.Mock(side_effect=[mock.Mock(returncode=0), mock.Mock(returncode=1)])
        out = io.StringIO()
        with tempfile.TemporaryDirectory() as directory, contextlib.redirect_stdout(out):
            result = gate.run_commands(
                "preflight", commands, runner=runner, measurement_path=pathlib.Path(directory) / "m.jsonl",
                keep_going=True)

        self.assertEqual(result, 1)
        self.assertEqual(runner.call_count, 2)
        self.assertIn("1 later command(s) need its output and were not run", out.getvalue())

    def test_a_page_of_the_site_selects_the_project_that_compiles_its_examples(self):
        projects, needs_full = gate.affected_test_projects(["docs-site/src/content/docs/guides/testing.md"])

        self.assertEqual(projects, [gate.EXAMPLE_COMPILING_TEST_PROJECT])
        self.assertFalse(needs_full)


class CommandSurfaceTests(unittest.TestCase):
    """The command line of `gate.py` is English: command names, flag names, and every line the commands print."""

    COMMANDS = (
        "scan", "generate", "remote-state", "inner-loop", "preflight", "close", "perf",
        "test", "stability", "release", "pack", "verify-packages", "capacity",
        "release-version", "publish-guard", "verify-published")
    RENAMED = {
        "tarama": "scan", "uret": "generate", "uzak-durum": "remote-state", "ic-dongu": "inner-loop",
        "kapanis": "close", "performans": "perf", "kararlilik": "stability", "yayin": "release",
        "paketle": "pack", "paket-dogrula": "verify-packages", "kapasite": "capacity"}
    TURKISH_LETTERS = r"[\u00e7\u011f\u0131\u00f6\u015f\u00fc\u00c7\u011e\u0130\u00d6\u015e\u00dc]"
    WORKFLOWS = ROOT / ".github" / "workflows"

    @staticmethod
    def _run(argv: list[str]) -> tuple[int | str | None, str, str]:
        """(exit code, stdout, stderr) of `gate.main(argv)`; a run that returns instead of exiting reports its return value."""
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            try:
                code = gate.main(argv)
            except SystemExit as stop:
                code = stop.code
        return code, out.getvalue(), err.getvalue()

    def test_the_command_set_is_exactly_the_listed_names(self):
        _, subparsers = gate.build_parser()

        self.assertEqual(sorted(subparsers.choices), sorted(self.COMMANDS))
        self.assertEqual(len(subparsers.choices), 16)

    def test_every_old_command_name_exits_2_and_says_the_new_name(self):
        self.assertEqual(gate.RENAMED_COMMANDS, self.RENAMED)
        for old, new in self.RENAMED.items():
            for argv in ([old], ["--print-commands", old], [old, "--" "taban", "HEAD"]):
                with self.subTest(argv=argv):
                    code, out, err = self._run(argv)

                    self.assertEqual(code, 2)
                    self.assertEqual(out, "")
                    self.assertIn(f"'{old}' was renamed to '{new}'", err)

    def test_an_old_command_name_is_not_an_alias(self):
        _, subparsers = gate.build_parser()

        self.assertEqual(set(self.RENAMED) & set(subparsers.choices), set())

    def test_old_flag_names_are_rejected_including_their_abbreviation_forms(self):
        required = {
            "close": ["--base", "HEAD"], "test": ["--class", "A"], "release": ["--dry-run"],
            "pack": ["--output", "x"], "capacity": ["--profile", "smoke", "--package-version", "1.0.0"],
            "verify-packages": ["x"]}
        old_flags = {
            "close": ["--" "taban", "--site-atla"], "inner-loop": ["--" "taban"], "perf": ["--guncelle"],
            "test": ["--" "sinif", "--" "proje"],
            "stability": ["--tekrar", "--haric", "--sira-karistir", "--baski", "--baski-kosumlari", "--tohum", "--cikti"],
            "release": ["--kuru", "--surum", "--paket-dizini"], "pack": ["--cikti"], "capacity": ["--profil", "--surum", "--cikti"]}  # legacy-name
        for command, flags in old_flags.items():
            for flag in flags:
                with self.subTest(command=command, flag=flag):
                    code, _, err = self._run([command, *required.get(command, []), flag, "1"])

                    self.assertEqual(code, 2)
                    self.assertIn("unrecognized arguments", err)
        code, _, err = self._run(["--komutlari-bas", "close", "--base", "HEAD"])
        self.assertEqual(code, 2)
        self.assertIn("unrecognized arguments", err)

    def test_a_call_without_a_command_lists_the_new_names(self):
        code, _, err = self._run([])

        self.assertEqual(code, 2)
        for name in self.COMMANDS:
            self.assertIn(name, err)
        self.assertNotRegex(err, self.TURKISH_LETTERS)

    def test_the_help_of_every_command_has_no_turkish_letter(self):
        for argv in ([], *([name] for name in self.COMMANDS)):
            with self.subTest(command=argv):
                code, out, _ = self._run([*argv, "--help"])

                self.assertEqual(code, 0)
                self.assertTrue(out.strip())
                self.assertNotRegex(out, self.TURKISH_LETTERS)

    def test_the_dry_run_listings_have_no_turkish_letter(self):
        with mock.patch.object(gate, "changed_paths", return_value=["src/Tracon.Core/Thing.cs"]):
            for argv in (
                ["generate"], ["remote-state"], ["perf"], ["verify-packages", "x"], ["pack", "--output", "x"],
                ["release", "--dry-run"], ["release", "--dry-run", "--package-directory", "x"], ["stability"],
                ["close", "--base", "HEAD"], ["inner-loop"], ["release-version", "1.0.0-preview.1"],
                ["publish-guard", "--package-directory", "x"], ["verify-published", "--version", "1", "--commit", "c"],
            ):
                with self.subTest(command=argv):
                    code, out, _ = self._run(["--print-commands", *argv])

                    self.assertEqual(code, 0)
                    self.assertTrue(out.strip())
                    self.assertNotRegex(out, self.TURKISH_LETTERS)

    def test_workflow_script_calls_point_at_existing_files_and_existing_commands(self):
        _, subparsers = gate.build_parser()
        files_seen = commands_seen = 0
        for workflow in sorted(self.WORKFLOWS.glob("*.yml")):
            for number, line in enumerate(workflow.read_text(encoding="utf-8").splitlines(), 1):
                is_comment = line.lstrip().startswith("#")
                for match in re.finditer(r"scripts/([\w.-]+\.py)\b", line):
                    files_seen += 1
                    where = f"{workflow.name}:{number}: {match.group(0)}"
                    self.assertTrue((ROOT / "scripts" / match.group(1)).is_file(), where)
                    if match.group(1) != "gate.py" or is_comment:
                        continue
                    following = re.sub(r"\s#.*$", "", line[match.end():]).split()
                    candidate = next((word for word in following if not word.startswith("-")), None)
                    if candidate is not None and re.fullmatch(r"[a-z][a-z-]*", candidate):
                        commands_seen += 1
                        self.assertIn(candidate, subparsers.choices, where)
        self.assertGreater(files_seen, 0)
        self.assertGreater(commands_seen, 0)

    def test_remote_state_says_so_when_no_stability_run_exists_and_the_exit_code_does_not_change(self):
        sys.path.insert(0, str(ROOT / "scripts"))
        breaking_changes = importlib.import_module("breaking_changes")
        remote_state = importlib.import_module("remote_state")
        green = remote_state.CiState("completed", "success", "https://example.test/run", "abcdef01")

        def check(release: object, stability: object) -> tuple[int, str]:
            def ci_state(root, remote="origin", branch="main", *, workflow="ci.yml", **kwargs):  # noqa: ANN001, ANN202
                return stability if workflow == gate.STABILITY_WORKFLOW else green

            output = io.StringIO()
            with mock.patch.object(breaking_changes, "resolve_baseline", return_value="1.0.0"), \
                    mock.patch.object(remote_state, "packable_ids_at", return_value=["A", "B"]), \
                    mock.patch.object(remote_state, "release_state", return_value=release), \
                    mock.patch.object(remote_state, "ci_state", side_effect=ci_state), \
                    mock.patch.object(remote_state, "promotion_state", return_value=None), \
                    contextlib.redirect_stdout(output):
                code = gate.remote_state_check(ROOT)
            return code, output.getvalue()

        published = remote_state.ReleaseState("1.0.0", (), (), 2)
        incomplete = remote_state.ReleaseState("1.0.0", ("B",), (), 1)

        for release, expected_code in ((published, 0), (incomplete, 1)):
            with self.subTest(exit_code=expected_code):
                code_without_run, text = check(release, None)
                code_with_run, _ = check(release, green)

                self.assertEqual(code_without_run, expected_code)
                self.assertEqual(code_with_run, expected_code)
                self.assertIn("ℹ️ No decided stability run could be read for 'origin'", text)
                self.assertNotIn("is red", text)


if __name__ == "__main__":
    unittest.main()
