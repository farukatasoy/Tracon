"""Tests of the test project catalogue: affected projects, runtimes, the contract sample, fast selection."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class GateProjectSelectionTests(GateTestHelpers, unittest.TestCase):
    """Affected test projects and installed runtimes."""

    def test_map_gap_falls_back_to_the_full_test_run(self):
        projects, full = gate.affected_test_projects(["src/Unknown.Package/Thing.cs"])

        self.assertEqual(projects, ["Tracon.Generators.UnitTests"])
        self.assertTrue(full)

    def test_every_src_change_selects_the_example_compiling_project(self):
        # ESCAPE: an XML <example> block added to src/Tracon.Core made
        # Tracon.Generators.UnitTests fail to BUILD; the inner loop selected
        # Core.UnitTests + AspNetCore.FunctionalTests and never ran the project
        # that was actually failing. ExampleExtractor reads all of
        # src/**/*.cs, not only the Generators.
        projects, full = gate.affected_test_projects(
            ["src/Tracon.Core/Builder/ITraconBuilder.cs"])

        self.assertIn("Tracon.Generators.UnitTests", projects)
        self.assertFalse(full)

    def test_a_change_to_the_tool_selects_every_project_that_runs_the_tool(self):
        # The tool is a process of its own to the two-node project, which references it without its assembly: nothing in
        # that project fails to build when the tool changes, so only this map can select it. Read from the project
        # files, so the next project that runs the tool cannot be left out of the map.
        reference = re.compile(r'<ProjectReference\s+Include="[^"]*/Tracon\.Cli\.csproj"')
        runners = sorted(
            project.stem for project in (ROOT / "tests").glob("*/*.csproj")
            if reference.search(project.read_text(encoding="utf-8")))

        projects, full = gate.affected_test_projects(["src/Tracon.Cli/Commands/MigrateCommand.cs"])

        self.assertIn("Tracon.TwoNode.IntegrationTests", runners)
        self.assertEqual([name for name in runners if name not in projects], [])
        self.assertFalse(full)

    def test_shared_provider_source_selects_the_four_provider_projects(self):
        # src/Tracon.Providers.Shared is not a package; without a map entry
        # every change would fall back to a full run. Its blast radius is four projects.
        for path in ("src/Tracon.Providers.Shared/ModelProviderCore.cs",
                     "tests/Shared/Providers/ModelProviderCoreTests.cs"):
            projects, full = gate.affected_test_projects([path])

            for project in gate.PROVIDER_TEST_PROJECTS:
                self.assertIn(project, projects, path)
            self.assertFalse(full, path)

    def test_shared_source_compiled_into_packages_also_selects_the_options_project(self):
        # Tracon.PackageOptions.UnitTests drives the settings section of every provider, Mcp, audio, workflow and SQL
        # package through the real container. Tracon.Providers.Shared and Tracon.Sql.Shared are shared source
        # compiled into those packages; with that project missing from the map, a registration or validation change
        # would run the options gate only in a full run.
        for path in ("src/Tracon.Providers.Shared/ModelProviderCore.cs",
                     "src/Tracon.Sql.Shared/Stores/SqlJobStore.cs"):
            projects, full = gate.affected_test_projects([path])

            self.assertIn("Tracon.PackageOptions.UnitTests", projects, path)
            self.assertFalse(full, path)

    def test_upgrade_gate_shared_source_selects_four_projects_without_a_full_run(self):
        for path in ("tests/Shared/Upgrade/UpgradeSeed.json", "tests/Shared/Upgrade/UpgradeProbes.cs"):
            projects, full = gate.affected_test_projects([path])

            for project in gate.UPGRADE_GATE_TEST_PROJECTS:
                self.assertIn(project, projects, path)
            self.assertFalse(full, path)

    def test_openai_shared_source_selects_the_two_provider_projects(self):
        # src/Tracon.OpenAI.Shared is not a package; it is compiled into the OpenAI and Azure
        # packages. Without a map entry every change would fall back to a full run.
        projects, full = gate.affected_test_projects(
            ["src/Tracon.OpenAI.Shared/OpenAIPipelineImageGenerator.cs"])

        self.assertIn("Tracon.OpenAI.UnitTests", projects)
        self.assertIn("Tracon.Azure.UnitTests", projects)
        self.assertFalse(full)

    def test_contracts_package_and_sql_shared_source_do_not_fall_back_to_a_full_run(self):
        # 2026-10-13: Tracon.Testing.Contracts.Xunit and
        # Tracon.Sql.Shared were missing from the map; the inner loop widened to a full run on
        # every change, and because that run was built without the UI, all of
        # E2E dropped out. The blast radius is the test projects that compile the package or
        # derive the contract.
        sql_tests = ("Tracon.PostgreSql.IntegrationTests",
                     "Tracon.SqlServer.IntegrationTests",
                     "Tracon.Sqlite.IntegrationTests")
        expectations = {
            "src/Tracon.Testing.Contracts.Xunit/Contracts/JobStoreContract.cs": (
                "Tracon.Testing.Contracts.Xunit.UnitTests", "Tracon.Core.UnitTests",
                *gate.PROVIDER_TEST_PROJECTS, *sql_tests),
            "src/Tracon.Sql.Shared/Stores/SqlJobStore.cs": (
                "Tracon.Sql.Shared.UnitTests", *sql_tests),
        }
        for path, expected in expectations.items():
            projects, full = gate.affected_test_projects([path])

            self.assertFalse(full, path)
            for project in expected:
                self.assertIn(project, projects, path)
                self.assertTrue((ROOT / "tests" / project / f"{project}.csproj").exists(), project)

    def test_sql_provider_selects_the_shared_parity_gates(self):
        # The registration parity (SqlProviderRegistrationParityTests), the migration
        # parity and the SQL text snapshot live in Tracon.Sql.Shared.UnitTests.
        # For a change touching a single Use* file the inner loop used to select only that
        # provider's IntegrationTests project; a forgotten registration line stays silent there.
        for package in ("Tracon.PostgreSql", "Tracon.SqlServer", "Tracon.Sqlite"):
            path = f"src/{package}/{package.replace('.', '')}BuilderExtensions.cs"
            projects, full = gate.affected_test_projects([path])

            self.assertIn("Tracon.Sql.Shared.UnitTests", projects, path)
            self.assertIn(f"{package}.IntegrationTests", projects, path)
            self.assertFalse(full, path)

    def test_core_change_also_selects_the_sql_registration_gate(self):
        # The two cases the registration gate catches arise only in Core/Abstractions:
        # a new store contract forgotten in all three providers at once, and an Auditing*
        # decorator added only to AddTracon. If the inner loop does not run the gate on such a
        # change, the finding shows up only in a full run.
        for path in ("src/Tracon.Core/TraconServiceCollectionExtensions.Registration.Storage.cs",
                     "src/Tracon.Abstractions/Runs/IRunStore.cs"):
            projects, full = gate.affected_test_projects([path])

            self.assertIn("Tracon.Sql.Shared.UnitTests", projects, path)
            self.assertFalse(full, path)

    def test_test_tree_root_file_requires_a_full_run(self):
        # tests/Directory.Build.props reaches EVERY test project. Before this change
        # this path selected NO project and the inner loop would silently stay empty.
        projects, full = gate.affected_test_projects(["tests/Directory.Build.props"])

        self.assertTrue(full)

    def test_tfm_sentinel_selects_only_the_representative_set(self):
        projects, full = gate.affected_test_projects(
            ["tests/Shared/TargetFramework/RuntimeMatchesTargetFrameworkTests.cs"])

        self.assertEqual(sorted(projects), sorted(gate.multi_target_test_projects()))
        self.assertFalse(full)

    def test_test_command_reaching_a_multi_target_project_is_recognised(self):
        self.assertTrue(gate.runs_multi_target_tests([gate.full_solution_test_command()]))
        self.assertTrue(gate.runs_multi_target_tests(
            [gate.Command(("dotnet", "test", "--project", "tests/Tracon.Core.UnitTests/Tracon.Core.UnitTests.csproj"))]))
        self.assertFalse(gate.runs_multi_target_tests(
            [gate.Command(("dotnet", "test", "--project", "tests/Tracon.Generators.UnitTests/Tracon.Generators.UnitTests.csproj"))]))
        self.assertTrue(gate.runs_multi_target_tests(
            [gate.Command(("dotnet", "test", "tests/Tracon.Core.UnitTests/Tracon.Core.UnitTests.csproj"))]))
        self.assertFalse(gate.runs_multi_target_tests(
            [gate.Command(("dotnet", "test", "tests/Tracon.Generators.UnitTests/Tracon.Generators.UnitTests.csproj"))]))
        self.assertFalse(gate.runs_multi_target_tests([gate.Command(("dotnet", "build", "Tracon.slnx"))]))

    def test_missing_runtime_is_found_under_dotnet_root(self):
        # Measured: the test apphost resolves the runtime from DOTNET_ROOT,
        # not from the muxer on PATH.
        with tempfile.TemporaryDirectory() as directory:
            shared = pathlib.Path(directory) / "shared" / "Microsoft.NETCore.App"
            for version in ("9.0.10", "10.0.0"):
                (shared / version).mkdir(parents=True)
            runner = mock.Mock()

            missing = gate.missing_test_runtimes(
                ("net10.0", "net11.0"), environ={"DOTNET_ROOT": directory}, runner=runner)

        self.assertEqual(missing, ["net11.0"])
        runner.assert_not_called()

    def test_architecture_specific_dotnet_root_comes_first(self):
        # The apphost reads DOTNET_ROOT_<ARCH> BEFORE DOTNET_ROOT.
        environ = {"DOTNET_ROOT": "/general", "DOTNET_ROOT_ARM64": "/arm64"}

        self.assertEqual(gate._apphost_dotnet_root(environ, "arm64"), "/arm64")
        self.assertEqual(gate._apphost_dotnet_root(environ, "x86_64"), "/general")
        self.assertEqual(gate._apphost_dotnet_root({}, "arm64"), "")

    def test_missing_runtime_is_found_from_the_global_install_location(self):
        # With no DOTNET_ROOT the apphost reads the global install, NOT the
        # muxer on PATH. Even if a custom SDK with net11 is put on PATH, the
        # pre-check must stop when the global root has no net11.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "etc").mkdir()
            (root / "etc" / "install_location").write_text(str(root / "x64") + "\n", encoding="utf-8")
            (root / "etc" / "install_location_arm64").write_text(str(root / "global") + "\n", encoding="utf-8")
            for version in ("9.0.10", "10.0.0"):
                (root / "global" / "shared" / "Microsoft.NETCore.App" / version).mkdir(parents=True)
            runner = mock.Mock()

            missing = gate.missing_test_runtimes(
                ("net10.0", "net11.0"), environ={}, runner=runner,
                system="Darwin", machine="arm64", install_location_dir=root / "etc")

        self.assertEqual(missing, ["net11.0"])
        runner.assert_not_called()

    def test_missing_global_install_file_falls_back_to_the_default_root(self):
        with tempfile.TemporaryDirectory() as directory:
            absent = pathlib.Path(directory) / "etc"

            self.assertEqual(gate._global_dotnet_root("Linux", "x86_64", absent), "/usr/share/dotnet")
            self.assertEqual(gate._global_dotnet_root("Darwin", "arm64", absent), "/usr/local/share/dotnet")
            self.assertIsNone(gate._global_dotnet_root("Windows", "amd64", absent))

    def test_windows_finds_runtimes_from_list_runtimes_output(self):
        stdout = (
            "Microsoft.AspNetCore.App 11.0.0 [/usr/share/dotnet/shared/Microsoft.AspNetCore.App]\n"
            "Microsoft.NETCore.App 9.0.20 [/usr/share/dotnet/shared/Microsoft.NETCore.App]\n"
            "Microsoft.NETCore.App 10.0.0 [/usr/share/dotnet/shared/Microsoft.NETCore.App]\n")
        runner = mock.Mock(return_value=mock.Mock(returncode=0, stdout=stdout))

        with contextlib.redirect_stdout(io.StringIO()) as output:
            ok = gate.require_test_runtimes(("net10.0", "net11.0"), environ={}, runner=runner, system="Windows")

        # The ASP.NET Core 11 runtime does NOT count in place of NETCore 11.
        self.assertFalse(ok)
        self.assertIn("net11.0", output.getvalue())
        # Compared in the platform's own path form, NOT by separator - on
        # windows-latest PurePath produces a backslash (the same class as
        # test_mtp_filter_emits_filter_class).
        self.assertIn(str(pathlib.PurePath("/usr/share/dotnet")), output.getvalue())

    def test_unreadable_runtime_list_does_not_block(self):
        # Without dotnet the real command already stops with 127; the pre-check
        # adds no second misleading error. The same rule applies when no global root is found.
        runner = mock.Mock(side_effect=FileNotFoundError("dotnet"))

        self.assertEqual(
            gate.missing_test_runtimes(("net11.0",), environ={}, runner=runner, system="Windows"), [])
        with tempfile.TemporaryDirectory() as directory:
            self.assertEqual(
                gate.missing_test_runtimes(
                    ("net11.0",), environ={"DOTNET_ROOT": str(pathlib.Path(directory) / "missing")}, runner=runner),
                [])

    def test_other_shared_test_source_still_requires_a_full_run(self):
        projects, full = gate.affected_test_projects(["tests/Shared/Infrastructure/ProcessRunner.cs"])

        self.assertTrue(full)

    def test_embedded_sample_selects_its_own_test_project(self):
        # ESCAPE: the sixth extension point was added while
        # samples/Tracon.Embedded was left behind. On that day a change under samples/
        # selected NO test project, although Embedded.Tests references exactly that
        # sample through a ProjectReference.
        projects, full = gate.affected_test_projects(
            ["samples/Tracon.Embedded/Program.cs"])

        self.assertEqual(projects, ["Tracon.Embedded.Tests"])
        self.assertFalse(full)

    def test_release_samples_are_not_skipped_silently(self):
        # samples/Tracon.Samples.* is NOT in the solution: no closing
        # run covers them, only `gate.py release`. The selection stays empty
        # but this is NO LONGER silent.
        with contextlib.redirect_stdout(io.StringIO()) as output:
            projects, full = gate.affected_test_projects(
                ["samples/Tracon.Samples.CustomJobHandler/Program.cs"])

        self.assertEqual(projects, [])
        self.assertFalse(full)
        self.assertIn("gate.py release", output.getvalue())

    def test_a_change_to_the_shipped_contract_suite_says_the_samples_are_not_covered(self):
        # The sample stores are not in the solution, and they run the shipped contract suite: a case added to
        # the suite broke one of them while the closing run was green (a release rehearsal was the only gate).
        warning = gate.contract_package_warning([
            "README.md", "src/Tracon.Testing.Contracts.Xunit/Contracts/RunStoreContract.cs"])

        self.assertIsNotNone(warning)
        self.assertIn("src/Tracon.Testing.Contracts.Xunit/Contracts/RunStoreContract.cs", warning)
        self.assertIn("samples/Tracon.Samples.", warning)
        self.assertIn("gate.py release --dry-run", warning)
        self.assertIsNone(gate.contract_package_warning(["src/Tracon.Core/Foo.cs", "tests/Shared/X.cs"]))

    def test_inner_loop_and_close_print_the_contract_suite_warning(self):
        touched = ["src/Tracon.Testing.Contracts.Xunit/Contracts/RunStoreContract.cs"]

        for stage in ("inner-loop", "close"):
            with self.subTest(stage), mock.patch.object(gate, "changed_paths", return_value=touched), \
                    contextlib.redirect_stdout(io.StringIO()) as output:
                gate.main(["--print-commands", stage, "--base", "HEAD"])

            self.assertIn("gate.py release --dry-run", output.getvalue(), stage)

        with mock.patch.object(gate, "changed_paths", return_value=["src/Tracon.Core/Foo.cs"]), \
                contextlib.redirect_stdout(io.StringIO()) as quiet:
            gate.main(["--print-commands", "inner-loop"])

        self.assertNotIn("samples/Tracon.Samples.", quiet.getvalue())

    def test_full_run_command_carries_the_mtp_flags(self):
        # `dotnet test` is in MTP mode. In this mode `-maxcpucount` exits with code 5 WITHOUT
        # RUNNING ANY TEST; the `--` separator no longer exists either.
        command = gate.full_solution_test_command()
        args = command.args

        self.assertEqual(args[:4], ("dotnet", "test", "--solution", "Tracon.slnx"))
        self.assertNotIn("--", args)
        self.assertFalse([arg for arg in args if arg.startswith("-maxcpucount")])
        self.assertEqual(args[args.index("--max-parallel-test-modules") + 1], str(gate.TEST_MAX_CPU_COUNT))
        self.assertIn("--report-trx", args)
        self.assertEqual(args[args.index("--results-directory") + 1], gate.TEST_RESULTS_DIRECTORY)
        self.assertEqual(args[args.index("--results-directory-layout") + 1], "per-module")


class ContractSampleTests(unittest.TestCase):
    """A change to the shipped contract package is run against the sample store, which sits in no solution.

    The sample's test project takes the contract package as a PACKAGE (a version override), so only a pack of the
    changed source shows whether a new contract case still fits a store written against the published surface."""

    CONTRACT_PATH = "src/Tracon.Testing.Contracts.Xunit/Contracts/RunStoreContract.cs"
    SAMPLE_PROJECT = "samples/Tracon.Samples.FileRunStore.Tests/Tracon.Samples.FileRunStore.Tests.csproj"
    VERSION = "0.0.0-contract-sample.1"

    @staticmethod
    def _inner_loop(paths: list[str]) -> list[str]:
        with contextlib.redirect_stdout(io.StringIO()):
            return [command.display for command in gate.inner_loop_commands(paths)]

    @staticmethod
    def _positions(rendered: list[str], *prefixes: str) -> list[int]:
        """The index of the first command that starts with each prefix; a missing one fails with its prefix."""
        found = []
        for prefix in prefixes:
            matches = [index for index, line in enumerate(rendered) if line.startswith(prefix)]
            if not matches:
                raise AssertionError(f"no command starts with {prefix!r}")
            found.append(matches[0])
        return found

    def test_a_path_under_the_contract_package_is_the_trigger_and_nothing_else_is(self):
        self.assertTrue(gate.contract_package_changed([self.CONTRACT_PATH]))
        self.assertTrue(gate.contract_package_changed(["README.md", "src/Tracon.Testing.Contracts.Xunit/README.md"]))
        # A sibling that only shares the name prefix is another directory.
        self.assertFalse(gate.contract_package_changed(["src/Tracon.Testing.Contracts.XunitExtra/A.cs"]))
        self.assertFalse(gate.contract_package_changed(["tests/Tracon.Testing.Contracts.Xunit.UnitTests/A.cs"]))
        self.assertFalse(gate.contract_package_changed(["src/Tracon.Core/Thing.cs"]))
        self.assertFalse(gate.contract_package_changed([]))

    def test_a_path_under_the_abstractions_package_is_a_trigger_too(self):
        # An `IRunStore` member changes the sample store's compile surface exactly as a contract case does.
        self.assertTrue(gate.contract_package_changed(["src/Tracon.Abstractions/Runs/IRunStore.cs"]))
        self.assertFalse(gate.contract_package_changed(["src/Tracon.AbstractionsExtra/A.cs"]))
        self.assertFalse(gate.contract_package_changed(["tests/Tracon.Abstractions.UnitTests/A.cs"]))

    def test_inner_loop_packs_then_restores_then_tests_the_sample_right_after_the_build(self):
        rendered = self._inner_loop([self.CONTRACT_PATH])

        build, abstractions, contract, restore, sample, first_unit_tests = self._positions(
            rendered,
            "dotnet build Tracon.slnx",
            "dotnet pack src/Tracon.Abstractions/Tracon.Abstractions.csproj",
            "dotnet pack src/Tracon.Testing.Contracts.Xunit/Tracon.Testing.Contracts.Xunit.csproj",
            f"dotnet restore {self.SAMPLE_PROJECT}",
            f"dotnet test --project {self.SAMPLE_PROJECT}",
            "dotnet test --project tests/")
        # What the contract package needs is packed first; the sample restores only after both are in the feed.
        self.assertEqual(build, 0)
        self.assertLess(build, abstractions)
        self.assertLess(abstractions, contract)
        self.assertLess(contract, restore)
        self.assertLess(restore, sample)
        # The sample is quicker than the container-backed projects it sits before.
        self.assertLess(sample, first_unit_tests)

    def test_inner_loop_without_a_contract_change_adds_no_sample_step(self):
        for paths in (["src/Tracon.Core/Thing.cs"], []):
            with self.subTest(paths=paths):
                rendered = self._inner_loop(paths)

                self.assertFalse(any("FileRunStore" in line or "contract-sample" in line for line in rendered), rendered)

    def test_inner_loop_adds_the_sample_steps_when_only_the_abstractions_package_changed(self):
        rendered = self._inner_loop(["src/Tracon.Abstractions/Runs/IRunStore.cs"])

        self._positions(rendered, f"dotnet restore {self.SAMPLE_PROJECT}", f"dotnet test --project {self.SAMPLE_PROJECT}")

    def test_inner_loop_full_run_still_carries_the_sample_steps_when_the_contract_package_changed(self):
        # An unknown package widens the test selection to a full run; the sample steps do not depend on that selection.
        rendered = self._inner_loop([self.CONTRACT_PATH, "src/Unknown.Package/Thing.cs"])

        self._positions(rendered, f"dotnet test --project {self.SAMPLE_PROJECT}")

    def test_closing_adds_the_sample_steps_after_the_pack_and_before_every_test_run(self):
        with_it = [c.display for c in gate.closing_commands("abc123", site=True, contract_sample=True)]
        without_it = [c.display for c in gate.closing_commands("abc123", site=True)]

        pack, abstractions, contract, restore, sample, first_test = self._positions(
            with_it,
            "dotnet pack Tracon.slnx",
            "dotnet pack src/Tracon.Abstractions/Tracon.Abstractions.csproj",
            "dotnet pack src/Tracon.Testing.Contracts.Xunit/Tracon.Testing.Contracts.Xunit.csproj",
            f"dotnet restore {self.SAMPLE_PROJECT}",
            f"dotnet test --project {self.SAMPLE_PROJECT}",
            "dotnet test --project tests/")
        self.assertLess(pack, abstractions)
        self.assertLess(abstractions, contract)
        self.assertLess(contract, restore)
        self.assertLess(restore, sample)
        self.assertLess(sample, first_test)
        self.assertFalse(any("FileRunStore" in line for line in without_it))
        # The staged test run is still the contiguous tail of the list.
        tests = [c.display for c in gate.staged_test_commands()]
        self.assertEqual(with_it[-len(tests):], tests)

    def test_the_packs_use_one_throwaway_version_without_the_dirty_tree_gate_and_without_a_second_build(self):
        commands = gate.contract_sample_commands(self.VERSION)

        packs = [c for c in commands if c.args[:2] == ("dotnet", "pack")]
        self.assertEqual(len(packs), 2)
        feeds = set()
        for command in packs:
            with self.subTest(command=command.display):
                # --no-build packs the tree the caller just built; the throwaway version names the nuspec only.
                self.assertIn("--no-build", command.args)
                self.assertIn(f"-p:MinVerVersionOverride={self.VERSION}", command.args)
                # A pack of an uncommitted tree: the packaging contract is not what this step checks.
                self.assertIn("-p:TraconSkipCleanWorkingTreeCheck=true", command.args)
                feeds.add(command.args[command.args.index("-o") + 1])
        self.assertEqual(len(feeds), 1)
        # Not the shared development feed: a version that already sits there must never be what the sample restores.
        feed = pathlib.PurePath(feeds.pop())
        self.assertNotEqual(feed, pathlib.PurePath("artifacts", "package", "release"))

    def test_the_sample_restores_from_the_temporary_feed_into_its_own_package_folder_and_tests_that_restore(self):
        commands = gate.contract_sample_commands(self.VERSION)
        restore = next(c for c in commands if c.args[:2] == ("dotnet", "restore"))
        test = next(c for c in commands if c.args[:2] == ("dotnet", "test"))

        self.assertIn(f"-p:TraconSamplePackageVersion={self.VERSION}", restore.args)
        self.assertIn(f"-p:TraconSamplePackageVersion={self.VERSION}", test.args)
        self.assertEqual(pathlib.PurePath(restore.args[restore.args.index("--configfile") + 1]).name, "NuGet.config")
        # The throwaway packages land in a folder of this run, never in the developer's global package cache.
        packages = pathlib.PurePath(restore.args[restore.args.index("--packages") + 1])
        self.assertEqual(packages.parts[:2], ("artifacts", "contract-sample"))
        # A test that restored again would read the sample's own NuGet.config and float to another version.
        self.assertIn("--no-restore", test.args)
        self.assertNotIn("--report-trx", test.args)
        self.assertFalse(gate.reports_trx(test))

    def test_the_global_package_cache_is_a_read_only_fallback_when_it_exists(self):
        with tempfile.TemporaryDirectory() as directory:
            cache = pathlib.Path(directory)
            with_cache = gate.contract_sample_commands(self.VERSION, global_packages=cache)
            without_cache = gate.contract_sample_commands(self.VERSION, global_packages=cache / "missing")

        restore = next(c for c in with_cache if c.args[:2] == ("dotnet", "restore"))
        self.assertIn(f"-p:RestoreAdditionalProjectFallbackFolders={cache}", restore.args)
        restore = next(c for c in without_cache if c.args[:2] == ("dotnet", "restore"))
        self.assertFalse(any("RestoreAdditionalProjectFallbackFolders" in arg for arg in restore.args))

    def test_the_cache_folder_follows_nuget_packages_before_the_default_location(self):
        default = pathlib.Path.home() / ".nuget" / "packages"

        self.assertEqual(gate.global_packages_folder({"NUGET_PACKAGES": "/somewhere/else"}), pathlib.Path("/somewhere/else"))
        self.assertEqual(gate.global_packages_folder({}), default)
        self.assertEqual(gate.global_packages_folder({"NUGET_PACKAGES": "  "}), default)

    def test_the_packed_set_is_the_project_reference_closure_of_the_contract_package_and_covers_the_sample(self):
        packages = gate.contract_sample_packages()

        self.assertEqual(packages[-1], "Tracon.Testing.Contracts.Xunit")
        self.assertIn("Tracon.Abstractions", packages)
        self.assertLess(packages.index("Tracon.Abstractions"), packages.index("Tracon.Testing.Contracts.Xunit"))
        # Every Tracon package the sample's two projects take by PackageReference is in the feed, or the restore fails.
        for project in ("Tracon.Samples.FileRunStore", "Tracon.Samples.FileRunStore.Tests"):
            text = (ROOT / "samples" / project / f"{project}.csproj").read_text(encoding="utf-8")
            for package in re.findall(r'<PackageReference\s+Include="(Tracon[\w.]*)"', text):
                self.assertIn(package, packages, f"{project} restores {package} from the temporary feed")
        for package in packages:
            self.assertTrue((ROOT / "src" / package / f"{package}.csproj").is_file(), package)

    def test_the_closure_follows_nested_project_references_dependencies_first(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            for name, references in (("Tracon.A", ["Tracon.B", "Tracon.C"]), ("Tracon.B", ["Tracon.C"]), ("Tracon.C", [])):
                project = root / "src" / name
                project.mkdir(parents=True)
                body = "".join(f'<ProjectReference Include="../{ref}/{ref}.csproj" />' for ref in references)
                (project / f"{name}.csproj").write_text(f"<Project><ItemGroup>{body}</ItemGroup></Project>", encoding="utf-8")

            self.assertEqual(
                gate.contract_sample_packages(root, contract_package="Tracon.A"), ("Tracon.C", "Tracon.B", "Tracon.A"))

    def test_the_work_directory_holds_a_nuget_config_that_maps_tracon_to_the_temporary_feed_only(self):
        with tempfile.TemporaryDirectory() as directory:
            work = pathlib.Path(directory) / "contract-sample"
            (work / "left-over").mkdir(parents=True)

            gate.prepare_contract_sample(work)

            # A run starts from nothing: what the last red run left behind is gone.
            self.assertFalse((work / "left-over").exists())
            self.assertTrue((work / "feed").is_dir())
            tree = ElementTree.parse(work / "NuGet.config")
            sources = {add.get("key"): add.get("value") for add in tree.getroot().iter("add")}
            self.assertEqual(sources["tracon-contract-sample"], str(work / "feed"))
            self.assertIn("nuget.org", sources)
            mapping = {
                source.get("key"): [package.get("pattern") for package in source]
                for source in tree.getroot().iter("packageSource")}
            self.assertEqual(mapping["tracon-contract-sample"], ["Tracon*"])
            self.assertEqual(mapping["nuget.org"], ["*"])

    def test_the_work_directory_is_removed_after_a_green_run_and_after_a_red_one(self):
        for exit_code in (0, 1):
            with self.subTest(exit_code=exit_code), tempfile.TemporaryDirectory() as directory:
                work = pathlib.Path(directory) / "contract-sample"
                seen: list[bool] = []

                def run(stage, commands, **options):  # noqa: ANN001, ANN202
                    seen.append((work / "NuGet.config").is_file())
                    return exit_code

                with mock.patch.object(gate, "run_commands", side_effect=run):
                    result = gate.run_with_contract_sample("inner-loop", [], work=work)

                self.assertEqual(result, exit_code)
                self.assertEqual(seen, [True], "the config exists while the commands run")
                self.assertFalse(work.exists())

    def test_the_work_directory_is_removed_when_the_run_raises(self):
        with tempfile.TemporaryDirectory() as directory:
            work = pathlib.Path(directory) / "contract-sample"

            with mock.patch.object(gate, "run_commands", side_effect=KeyboardInterrupt), \
                    self.assertRaises(KeyboardInterrupt):
                gate.run_with_contract_sample("close", [], work=work)

            self.assertFalse(work.exists())

    def test_a_listing_only_run_writes_nothing(self):
        with tempfile.TemporaryDirectory() as directory:
            work = pathlib.Path(directory) / "contract-sample"

            with contextlib.redirect_stdout(io.StringIO()):
                result = gate.run_with_contract_sample(
                    "inner-loop", [gate.Command(("echo", "x"))], dry_run=True, work=work)

            self.assertEqual(result, 0)
            self.assertFalse(work.exists())

    def test_the_inner_loop_command_lists_the_sample_steps_for_a_contract_change(self):
        with mock.patch.object(gate, "changed_paths", return_value=[self.CONTRACT_PATH]), \
                contextlib.redirect_stdout(io.StringIO()) as output:
            code = gate.main(["--print-commands", "inner-loop"])

        self.assertEqual(code, 0)
        listed = [line for line in output.getvalue().splitlines() if line.startswith("$ ")]
        self.assertTrue(any(f"dotnet test --project {self.SAMPLE_PROJECT}" in line for line in listed), listed)

    def test_the_closing_command_lists_the_sample_steps_for_a_contract_change_and_when_git_cannot_say(self):
        for paths, expected in (([self.CONTRACT_PATH], True), (["src/Tracon.Core/Thing.cs"], False), (None, True)):
            with self.subTest(paths=paths), mock.patch.object(gate, "changed_paths", return_value=paths), \
                    contextlib.redirect_stdout(io.StringIO()) as output:
                code = gate.main(["--print-commands", "close", "--base", "abc123"])

            self.assertEqual(code, 0)
            listed = [line for line in output.getvalue().splitlines() if line.startswith("$ ")]
            self.assertEqual(
                any(f"dotnet test --project {self.SAMPLE_PROJECT}" in line for line in listed), expected, paths)

    def test_the_sample_project_exists_and_the_release_rehearsal_runs_it_too(self):
        # The same project, two gates: a rename that reaches only one of them leaves the other one green and empty.
        self.assertTrue((ROOT / gate.CONTRACT_SAMPLE_PROJECT).is_file(), gate.CONTRACT_SAMPLE_PROJECT)
        sys.path.insert(0, str(ROOT / "scripts"))
        release_samples = importlib.import_module("release_extension_samples")

        self.assertIn(pathlib.PurePosixPath(gate.CONTRACT_SAMPLE_PROJECT).stem, release_samples.SAMPLE_TEST_PROJECTS)

    def test_no_listed_step_names_a_file_outside_the_public_tree(self):
        for command in gate.contract_sample_commands(self.VERSION):
            self.assertNotIn(".agents", command.display)
            self.assertNotIn("docs/", command.display)


class FastGateOptimizationTests(unittest.TestCase):
    """Tests for two-stage read-only groups, preflight receipts, diff-scoped format, and auto site triggers."""

    def test_format_command_skips_when_no_csharp_files_changed(self):
        self.assertIsNone(gate.format_command(["README.md", "scripts/gate.py"]))

    def test_format_command_runs_every_check_on_the_existing_changed_csharp_files(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            cs = root / "src" / "Sample.cs"
            cs.parent.mkdir(parents=True)
            cs.write_text("class Sample {}\n", encoding="utf-8")

            cmd = gate.format_command(["src/Sample.cs", "src/Deleted.cs", "README.md"], root=root)

        self.assertIsNotNone(cmd)
        assert cmd is not None
        self.assertEqual(
            cmd.args,
            # No `whitespace` subcommand: it sees neither the order of the usings nor a naming rule, and CI checks both.
            ("dotnet", "format", "Tracon.slnx", "--verify-no-changes", "--include", "src/Sample.cs"),
        )

    def test_format_command_falls_back_to_full_solution_on_config_change_or_explicit_flag(self):
        full = ("dotnet", "format", "Tracon.slnx", "--verify-no-changes")
        self.assertEqual(gate.format_command([".editorconfig"]).args, full)  # type: ignore[union-attr]
        self.assertEqual(gate.format_command(["Directory.Build.props"]).args, full)  # type: ignore[union-attr]
        self.assertEqual(gate.format_command(["scripts/gate.py"], full=True).args, full)  # type: ignore[union-attr]
        self.assertEqual(gate.format_command(None).args, full)  # type: ignore[union-attr]

    def test_site_check_triggered_detects_site_and_source_doc_surfaces(self):
        self.assertTrue(gate.site_check_triggered(["docs-site/src/content/docs/index.mdx"]))
        self.assertTrue(gate.site_check_triggered(["src/Tracon.Core/Runs/RunRecord.cs"]))
        self.assertTrue(gate.site_check_triggered(["src/Tracon.Core/README.md"]))
        self.assertTrue(gate.site_check_triggered(["src/Tracon.Core/PublicAPI.Unshipped.txt"]))
        self.assertTrue(gate.site_check_triggered(["CHANGELOG.md"]))
        self.assertFalse(gate.site_check_triggered(["tests/Tracon.Core.UnitTests/FooTests.cs"]))
        self.assertFalse(gate.site_check_triggered(["scripts/gate.py"]))

    def test_site_check_triggered_with_base_skips_internal_only_cs_diffs(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            subprocess.run(["git", "init", "-q", "-b", "main"], cwd=root, check=True)
            subprocess.run(["git", "config", "user.email", "dev@example.com"], cwd=root, check=True)
            subprocess.run(["git", "config", "user.name", "Dev"], cwd=root, check=True)
            cs = root / "src" / "Tracon.Core" / "InternalHelper.cs"
            cs.parent.mkdir(parents=True)
            cs.write_text("namespace Tracon;\ninternal sealed class InternalHelper { int X() => 1; }\n", encoding="utf-8")
            subprocess.run(["git", "add", "."], cwd=root, check=True)
            subprocess.run(["git", "commit", "-q", "-m", "init"], cwd=root, check=True)
            base_sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()

            cs.write_text("namespace Tracon;\ninternal sealed class InternalHelper { int X() => 2; }\n", encoding="utf-8")
            self.assertFalse(gate.site_check_triggered(["src/Tracon.Core/InternalHelper.cs"], base=base_sha, root=root))

            cs.write_text("namespace Tracon;\n/// <summary>Doc</summary>\ninternal sealed class InternalHelper { int X() => 2; }\n", encoding="utf-8")
            self.assertTrue(gate.site_check_triggered(["src/Tracon.Core/InternalHelper.cs"], base=base_sha, root=root))

            cs.write_text("namespace Tracon;\n[Experimental(\"TRC999\")]\ninternal sealed class InternalHelper { int X() => 2; }\n", encoding="utf-8")
            self.assertTrue(gate.site_check_triggered(["src/Tracon.Core/InternalHelper.cs"], base=base_sha, root=root))

    def test_public_script_tests_run_only_when_scripts_or_ci_change(self):
        cs_only = [c.display for c in gate.closing_commands("abc123", site=False, performance=False, paths=["src/Tracon.Core/Foo.cs"])]
        script_changed = [c.display for c in gate.closing_commands("abc123", site=False, performance=False, paths=["scripts/gate.py"])]
        forced = [c.display for c in gate.closing_commands("abc123", site=False, performance=False, paths=["src/Tracon.Core/Foo.cs"], all_scripts=True)]

        self.assertNotIn("python3 scripts/py_test_runner.py -s scripts", cs_only)
        self.assertIn("python3 scripts/py_test_runner.py -s scripts", script_changed)
        self.assertIn("python3 scripts/py_test_runner.py -s scripts", forced)

        for contract_path in (
            "CHANGELOG.md",
            "Directory.Packages.props",
            "tests/Directory.Build.props",
            ".gitattributes",
            "Tracon.fast.slnf",
            "docs/openapi/tracon.json",
            "src/Tracon.Core/Tracon.Core.csproj",
            "samples/Tracon.Samples.FileStore/Tracon.Samples.FileStore.csproj",
        ):
            with self.subTest(contract_path=contract_path):
                self.assertTrue(gate.public_script_tests_needed([contract_path]))

    def test_closing_commands_with_preflight_receipt_runs_only_delta_and_heavy_lanes(self):
        cmds = gate.closing_commands(
            "abc123", site=False, performance=False, paths=["scripts/gate.py"], reuse_preflight=True)
        displays = [c.display for c in cmds]

        self.assertEqual(displays[0], "dotnet restore Tracon.slnx --force")
        self.assertIn("python3 scripts/gate.py remote-state", displays)
        self.assertIn("dotnet pack Tracon.slnx -c Release --no-build -p:TraconSkipCleanWorkingTreeCheck=true", displays)
        self.assertFalse(any("dotnet build" in d for d in displays))
        self.assertFalse(any("gate.py scan" in d for d in displays))
        self.assertFalse(any("Tracon.Core.UnitTests" in d for d in displays))
        self.assertFalse(any(gate.FAST_TEST_SOLUTION_FILTER in d for d in displays))
        self.assertTrue(any(c.group == gate.HEAVY_TEST_GROUP for c in cmds))

    def test_preflight_receipt_matches_identical_tree_and_invalidates_on_any_change(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            receipt_path = root / "artifacts" / "preflight-receipt.json"
            subprocess.run(["git", "init", "-q", "-b", "main"], cwd=root, check=True)
            subprocess.run(["git", "config", "user.email", "dev@example.com"], cwd=root, check=True)
            subprocess.run(["git", "config", "user.name", "Dev"], cwd=root, check=True)
            (root / "tracked.txt").write_text("v1\n", encoding="utf-8")
            subprocess.run(["git", "add", "tracked.txt"], cwd=root, check=True)
            subprocess.run(["git", "commit", "-q", "-m", "init"], cwd=root, check=True)
            base_sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()

            # Create placeholder heavy binaries so heavy_test_binaries_present passes.
            for lane in gate.HEAVY_TEST_LANES:
                for project in lane:
                    bin_dir = root / "artifacts" / "bin" / project / "release"
                    bin_dir.mkdir(parents=True, exist_ok=True)
                    (bin_dir / f"{project}.dll").write_bytes(b"ok")

            written = gate.write_preflight_receipt(
                base_sha, site_verified=True, all_scripts=False, closing_phase=None,
                path=receipt_path, root=root)
            self.assertEqual(written, receipt_path)

            loaded = gate.load_matching_preflight_receipt(
                base_sha, all_scripts=False, closing_phase=None, path=receipt_path, root=root)
            self.assertIsNotNone(loaded)
            assert loaded is not None
            self.assertTrue(loaded["site_verified"])

            # Requesting --all-scripts when receipt did not run them invalidates reuse.
            self.assertIsNone(gate.load_matching_preflight_receipt(
                base_sha, all_scripts=True, closing_phase=None, path=receipt_path, root=root))

            # Modifying a tracked file invalidates the receipt.
            (root / "tracked.txt").write_text("v2\n", encoding="utf-8")
            self.assertIsNone(gate.load_matching_preflight_receipt(
                base_sha, all_scripts=False, closing_phase=None, path=receipt_path, root=root))

            # Reverting tracked file restores match, adding an untracked file invalidates it again.
            (root / "tracked.txt").write_text("v1\n", encoding="utf-8")
            self.assertIsNotNone(gate.load_matching_preflight_receipt(
                base_sha, all_scripts=False, closing_phase=None, path=receipt_path, root=root))
            (root / "extra.txt").write_text("new\n", encoding="utf-8")
            self.assertIsNone(gate.load_matching_preflight_receipt(
                base_sha, all_scripts=False, closing_phase=None, path=receipt_path, root=root))


class InnerLoopFastTests(unittest.TestCase):
    """`inner-loop --fast`: the test classes named after the changed files, and a safe fallback for the rest."""

    def _root(self, *files: str) -> pathlib.Path:
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = pathlib.Path(directory.name)
        props = root / "tests" / "Directory.Build.props"
        props.parent.mkdir(parents=True)
        props.write_text(
            "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            encoding="utf-8")
        for file in files:
            path = root / file
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("// test\n", encoding="utf-8")
        return root

    def _commands(self, paths: list[str], root: pathlib.Path) -> list[str]:
        with contextlib.redirect_stdout(io.StringIO()):
            return [command.display for command in gate.inner_loop_commands(paths, fast=True, root=root)]

    def test_a_source_change_runs_only_the_classes_named_after_the_file(self):
        root = self._root(
            "tests/Tracon.AspNetCore.FunctionalTests/Endpoints/RunEndpointsListTests.cs",
            "tests/Tracon.AspNetCore.FunctionalTests/Endpoints/RunEndpointsListTests.Paging.cs",
            "tests/Tracon.AspNetCore.FunctionalTests/Endpoints/SessionEndpointsTests.cs",
            "tests/Tracon.AspNetCore.FunctionalTests/obj/RunEndpointsGeneratedTests.cs")

        commands = self._commands(["src/Tracon.AspNetCore/Endpoints/RunEndpoints.cs"], root)

        builds = [command for command in commands if command.startswith("dotnet build ")]
        self.assertEqual(builds, [
            "dotnet build tests/Tracon.AspNetCore.FunctionalTests/Tracon.AspNetCore.FunctionalTests.csproj -c Release -p:TraconFrontendEnabled=false",
            "dotnet build tests/Tracon.Generators.UnitTests/Tracon.Generators.UnitTests.csproj -c Release -p:TraconFrontendEnabled=false",
        ])
        narrowed = [command for command in commands if "--filter-class" in command and "Tracon.AspNetCore.FunctionalTests" in command]
        self.assertEqual(len(narrowed), 1, commands)
        self.assertTrue(narrowed[0].endswith("--filter-class '*.RunEndpointsListTests'"), narrowed)
        self.assertFalse(any(command.startswith("dotnet test") for command in commands), commands)
        self.assertTrue(any("'*.ExampleCompilationTests'" in command for command in commands), commands)

    def test_a_source_file_with_no_named_class_runs_its_projects_whole(self):
        root = self._root("tests/Tracon.AspNetCore.FunctionalTests/SessionEndpointsTests.cs")

        commands = self._commands(["src/Tracon.AspNetCore/Endpoints/RunEndpoints.cs"], root)

        for project in gate.TEST_PROJECTS["Tracon.AspNetCore"]:
            self.assertIn(
                f"dotnet test --project tests/{project}/{project}.csproj -c Release --no-build", commands)
        self.assertFalse(any("--filter-class '*.SessionEndpointsTests'" in command for command in commands))

    def test_a_project_run_whole_is_not_also_narrowed(self):
        root = self._root("tests/Tracon.AspNetCore.FunctionalTests/RunEndpointsTests.cs")

        commands = self._commands([
            "src/Tracon.AspNetCore/RunEndpoints.cs", "src/Tracon.AspNetCore/Tracon.AspNetCore.csproj"], root)

        self.assertIn(
            "dotnet test --project tests/Tracon.AspNetCore.FunctionalTests/Tracon.AspNetCore.FunctionalTests.csproj "
            "-c Release --no-build", commands)
        self.assertFalse(any("RunEndpointsTests" in command for command in commands), commands)

    def test_a_changed_test_file_runs_its_own_class_and_a_helper_runs_the_project(self):
        root = self._root("tests/Tracon.Core.UnitTests/Architecture/WallClockSiteTests.cs")

        own = self._commands(["tests/Tracon.Core.UnitTests/Architecture/WallClockSiteTests.cs"], root)
        helper = self._commands(["tests/Tracon.Core.UnitTests/Architecture/RepositorySourceSnapshot.cs"], root)

        self.assertEqual(len(own), 2, own)
        self.assertEqual(
            own[0],
            "dotnet build tests/Tracon.Core.UnitTests/Tracon.Core.UnitTests.csproj -c Release -p:TraconFrontendEnabled=false")
        self.assertTrue(own[1].endswith("--filter-class '*.WallClockSiteTests'"), own)
        self.assertIn(
            "dotnet test --project tests/Tracon.Core.UnitTests/Tracon.Core.UnitTests.csproj -c Release --no-build",
            helper)

    def test_a_deleted_test_file_runs_its_project_instead_of_a_filter_that_matches_nothing(self):
        root = self._root()

        commands = self._commands(["tests/Tracon.Core.UnitTests/Architecture/GoneTests.cs"], root)

        self.assertEqual(commands[1:], [
            "dotnet test --project tests/Tracon.Core.UnitTests/Tracon.Core.UnitTests.csproj -c Release --no-build"])

    def test_no_change_runs_only_the_build(self):
        commands = self._commands([], self._root())

        self.assertEqual(len(commands), 1)
        self.assertTrue(commands[0].startswith("dotnet build Tracon.slnx"), commands)

    def test_an_incomplete_map_falls_back_to_the_plain_full_run(self):
        root = self._root()
        paths = ["src/Unknown.Package/Thing.cs"]

        with contextlib.redirect_stdout(io.StringIO()) as output:
            fast = [command.display for command in gate.inner_loop_commands(paths, fast=True, root=root)]
            plain = [command.display for command in gate.inner_loop_commands(paths, root=root)]

        self.assertEqual(fast, plain)
        self.assertIn("--fast cannot narrow a full run", output.getvalue())
        self.assertIsNone(gate.fast_test_selection(paths, root))

    def test_a_site_page_runs_only_the_site_example_compile_test(self):
        commands = self._commands(["docs-site/src/content/docs/guides/x.md"], self._root())

        self.assertEqual(len(commands), 2, commands)
        self.assertTrue(commands[1].endswith("--filter-class '*.SiteExampleCompilationTests'"), commands)

    def test_the_command_line_flag_reaches_the_selection(self):
        with mock.patch.object(gate, "changed_paths", return_value=["docs-site/src/content/docs/guides/x.md"]), \
                contextlib.redirect_stdout(io.StringIO()) as output:
            code = gate.main(["--print-commands", "inner-loop", "--fast", "--base", "abc123"])

        self.assertEqual(code, 0)
        self.assertIn("--filter-class", output.getvalue())

    def test_a_filtered_run_of_a_framework_leg_counts_as_a_multi_target_run(self):
        leg = gate.Command(("/repo/artifacts/bin/Tracon.Core.UnitTests/release_net9.0/Tracon.Core.UnitTests",))
        single = gate.Command(("/repo/artifacts/bin/Tracon.Client.UnitTests/release/Tracon.Client.UnitTests",))

        self.assertTrue(gate.runs_multi_target_tests([leg], root=self._root()))
        self.assertFalse(gate.runs_multi_target_tests([single], root=self._root()))


if __name__ == "__main__":
    unittest.main()
