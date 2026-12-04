"""Tests of the `scan` stage: secrets, sync copies, stale references, XML and version drift."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class GateScanTests(GateTestHelpers, unittest.TestCase):
    """The scan stage and the prerequisites it reads."""

    def test_git_checks_out_all_text_files_with_lf(self):
        attributes = (ROOT / ".gitattributes").read_text(encoding="utf-8")

        self.assertIn("* text=auto eol=lf", attributes.splitlines())

    def test_first_failure_stops_expensive_gates(self):
        commands = [gate.Command(("first",)), gate.Command(("second",))]
        runner = mock.Mock(side_effect=[mock.Mock(returncode=1), mock.Mock(returncode=0)])
        with tempfile.TemporaryDirectory() as directory:
            result = gate.run_commands(
                "test", commands, runner=runner, measurement_path=pathlib.Path(directory) / "m.jsonl")

        self.assertEqual(result, 1)
        self.assertEqual(runner.call_count, 1)

    def test_repeated_class_flag_accumulates_patterns(self):
        """`--class A --class B` ran only B (argparse writes the second over the
        first); both architecture tests were believed to have run."""
        with mock.patch.object(gate, "test_commands", side_effect=ValueError("stop")) as commands:
            with contextlib.redirect_stdout(io.StringIO()):
                gate.main(["test", "--project", "Tracon.Core.UnitTests", "--class", "*A*", "--class", "*B*", "*C*"])

        self.assertEqual(commands.call_args.args[1], ["*A*", "*B*", "*C*"])

    def test_a_missing_documentation_prerequisite_is_not_reported_as_a_failed_test(self):
        """Only the test project was built: the capability tests found no XML documentation and failed as if the
        examples were wrong. The run now stops before it starts, with an exit code of its own."""
        with mock.patch.object(gate, "missing_package_documentation", return_value=["Tracon.AspNetCore"]), \
                mock.patch.object(gate, "require_test_runtimes", return_value=True), \
                mock.patch.object(gate, "run_commands") as run, contextlib.redirect_stdout(io.StringIO()) as output:
            code = gate.main(["test", "--project", "Tracon.Core.UnitTests", "--class", "*CapabilityExample*"])

        self.assertEqual(code, gate.PREREQUISITE_MISSING_EXIT_CODE)
        self.assertNotIn(code, (0, 1, 2))
        run.assert_not_called()
        self.assertIn("Tracon.AspNetCore", output.getvalue())
        self.assertIn("dotnet build Tracon.src.slnf", output.getvalue())

    def test_a_selection_that_cannot_reach_the_documentation_tests_is_not_blocked(self):
        with mock.patch.object(gate, "missing_package_documentation", return_value=["Tracon.AspNetCore"]), \
                mock.patch.object(gate, "require_test_runtimes", return_value=True), \
                mock.patch.object(gate, "run_commands", return_value=0) as run:
            code = gate.main(["test", "--project", "Tracon.Core.UnitTests", "--class", "*SomethingElse*"])

        self.assertEqual(code, 0)
        run.assert_called_once()

    def test_a_built_documentation_file_satisfies_the_prerequisite(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            for package, entry in (
                    ("Tracon.Built", "static Tracon.BuiltExtensions.AddBuilt(this Tracon.ITraconBuilder builder) -> Tracon.ITraconBuilder!"),
                    ("Tracon.Unbuilt", "static Tracon.UnbuiltExtensions.UseUnbuilt(this Tracon.ITraconBuilder builder) -> Tracon.ITraconBuilder!"),
                    ("Tracon.Helpers", "static Tracon.HelperExtensions.Describe(this string value) -> string!")):
                (root / "src" / package).mkdir(parents=True)
                (root / "src" / package / "PublicAPI.Shipped.txt").write_text(f"#nullable enable\n{entry}\n", encoding="utf-8")
            built = root / "artifacts" / "bin" / "Tracon.Built" / "release_net10.0"
            built.mkdir(parents=True)
            (built / "Tracon.Built.xml").write_text("<doc />", encoding="utf-8")

            self.assertEqual(gate.missing_package_documentation(root), ["Tracon.Unbuilt"])

    def test_documentation_prerequisite_selects_the_capability_tests_by_class_pattern(self):
        for pattern in ("*CapabilityExample*", "*Architecture*", "Tracon.Core.UnitTests.Architecture.CapabilityExampleTests"):
            self.assertTrue(gate.selects_package_documentation_tests("Tracon.Core.UnitTests", [pattern]), pattern)
        self.assertFalse(gate.selects_package_documentation_tests("Tracon.Core.UnitTests", ["*Other*"]))
        self.assertFalse(gate.selects_package_documentation_tests("Tracon.Sqlite.IntegrationTests", ["*CapabilityExample*"]))

    def test_mtp_filter_emits_filter_class(self):
        commands = gate.test_commands("Tracon.Generators.UnitTests", ["*Capability*"], environ={})

        self.assertEqual(len(commands), 1)
        self.assertIn("--filter-class", commands[0].args)
        self.assertNotIn("--filter", commands[0].args)
        # Compared by parts, NOT by separator: on Windows `pathlib` produces a backslash,
        # `endswith("/...")` ALWAYS returns False there and the gate turned red only on the
        # `windows-latest` leg (the production code was right).
        parts = pathlib.PurePath(commands[0].args[0]).parts[-3:]
        self.assertEqual(
            parts, ("Tracon.Generators.UnitTests", "release", "Tracon.Generators.UnitTests"))

    def test_multi_tfm_project_runs_each_leg_separately(self):
        # The output of a multi-target project is release_<tfm>/, NOT release/. The packages
        # target a single TFM today; the infrastructure exercises a second TFM through an environment variable.
        self.assertEqual(
            [pathlib.PurePath(command.args[0]).parts[-2]
             for command in gate.test_commands("Tracon.Core.UnitTests", ["*Capability*"], environ={})],
            ["release_net10.0"])
        self.assertEqual(
            [pathlib.PurePath(command.args[0]).parts[-2]
             for command in gate.test_commands("Tracon.Core.UnitTests", ["*Capability*"], environ={"TraconTestTargetFrameworks": "net10.0;net11.0"})],
            ["release_net10.0", "release_net11.0"])

    def test_tfm_selection_runs_a_single_leg(self):
        commands = gate.test_commands("Tracon.Core.UnitTests", ["*X*"], "net11.0", environ={"TraconTestTargetFrameworks": "net10.0;net11.0"})

        self.assertEqual(len(commands), 1)
        self.assertEqual(
            pathlib.PurePath(commands[0].args[0]).parts[-3:],
            ("Tracon.Core.UnitTests", "release_net11.0", "Tracon.Core.UnitTests"))

    def test_requesting_an_unbuilt_tfm_is_not_skipped_silently(self):
        with self.assertRaises(ValueError):
            gate.test_commands("Tracon.Core.UnitTests", ["*X*"], "net7.0", environ={})
        with self.assertRaises(ValueError):
            # A single-target project builds only net10.0; asking for another TFM
            # would run a stale or non-existent binary.
            gate.test_commands("Tracon.Generators.UnitTests", ["*X*"], "net11.0", environ={})

    def test_representative_set_and_tfm_list_are_read_from_the_props_file(self):
        self.assertEqual(gate.test_target_frameworks(environ={}), ("net10.0",))
        self.assertEqual(gate.single_test_target_framework(), "net10.0")
        self.assertEqual(
            sorted(gate.multi_target_test_projects()),
            sorted([
                "Tracon.Core.UnitTests",
                "Tracon.Sql.Shared.UnitTests",
                "Tracon.OpenAI.UnitTests",
                "Tracon.Anthropic.UnitTests",
                "Tracon.Google.UnitTests",
                "Tracon.Azure.UnitTests",
                "Tracon.Sqlite.IntegrationTests",
                "Tracon.Testing.Contracts.Xunit.UnitTests",
            ]))
        # Every name outside the set is a real test project - a typo
        # silently makes the MSBuild condition false and the project stays on net10.
        for project in gate.multi_target_test_projects():
            csproj = ROOT / "tests" / project / f"{project}.csproj"
            self.assertTrue(csproj.exists(), project)
            # The csproj body is read AFTER the props; a single <TargetFramework>
            # written there silently drops the project to net10 and the runtime
            # sentinel still passes on net10.
            self.assertNotIn("<TargetFramework", csproj.read_text(encoding="utf-8"), project)

    def test_tfm_list_is_read_from_the_environment_variable(self):
        # The environment variable of the same name reaches MSBuild as an initial property;
        # the script must look for the same outputs.
        self.assertEqual(gate.test_target_frameworks(environ={"TraconTestTargetFrameworks": "net10.0;net11.0"}), ("net10.0", "net11.0"))
        self.assertEqual(
            [path.name for path in gate.test_output_directories("Tracon.Core.UnitTests", environ={"TraconTestTargetFrameworks": "net10.0;net11.0"})],
            ["release_net10.0", "release_net11.0"])

    def test_stale_single_target_folder_is_not_selected(self):
        # After a project becomes multi-target, the old release/ folder stays on disk;
        # resolution goes by the DECLARATION, not by the DISK.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "tests").mkdir()
            (root / "tests" / "Directory.Build.props").write_text(
                (ROOT / "tests" / "Directory.Build.props").read_text(encoding="utf-8"), encoding="utf-8")
            (root / "artifacts" / "bin" / "Tracon.Core.UnitTests" / "release").mkdir(parents=True)

            outputs = gate.test_output_directories("Tracon.Core.UnitTests", root=root, environ={})

        self.assertNotIn("release", [path.name for path in outputs])

    def test_sync_scan_finds_file_and_directory_copies(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "tests").mkdir()
            (root / "tests" / "Example 2.cs").write_text("", encoding="utf-8")
            (root / "tests" / "resources 2").mkdir()

            found = gate.find_sync_copies(root)

        self.assertEqual({path.name for path in found}, {"Example 2.cs", "resources 2"})

    def test_secret_scan_finds_a_value_line(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "sample.txt").write_text(
                "Pass" + "word=not-a-real-secret-value\n", encoding="utf-8")

            found, skipped = gate.find_secrets(root)

        self.assertEqual(len(found), 1)
        self.assertIn("sample.txt:1", found[0])
        self.assertEqual(skipped, 0)

    def test_stale_doc_reference_is_found(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "docs").mkdir()
            (root / "docs" / "HERE.md").write_text("", encoding="utf-8")
            (root / "src").mkdir()
            # Written in pieces: this file lives under `scripts/` and falls into the gate's OWN
            # scan; a fixture path written plainly would turn the gate red on its own test
            # source (the same reason and the same method as in the `find_secrets` test).
            missing = "docs/" + "GONE.md"
            present = "docs/" + "HERE.md"
            (root / "src" / "Thing.cs").write_text(
                f"// See {missing} and {present}\n", encoding="utf-8")

            found = gate.find_stale_doc_references(root)

        self.assertEqual(len(found), 1)
        self.assertIn(missing, found[0])

    def test_site_path_is_not_a_stale_reference(self):
        # `docs-site/src/content/docs/...` is a SITE path and does not belong to the `docs/` tree.
        # If it were not told apart, the gate would produce 40+ false positives and be switched off.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "src").mkdir()
            (root / "src" / "Thing.cs").write_text(
                "/// <c>docs-site/src/content/docs/capabilities.md</c>\n", encoding="utf-8")

            self.assertEqual(gate.find_stale_doc_references(root), [])

    def test_placeholder_reference_is_not_stale(self):
        # Scripts and templates write example paths; these never exist
        # and are not a defect.
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "scripts").mkdir()
            (root / "scripts" / "example.py").write_text(
                "# docs" "/X.md -> docs" "/old/Y.md; template: docs" "/NN-UPPER-CASE-NAME.md\n",
                encoding="utf-8")

            self.assertEqual(gate.find_stale_doc_references(root), [])

    def test_repo_has_no_stale_doc_references(self):
        # CLASS GATE: the scan that is real in this repository. When a document was deleted
        # (it used to move to an archive first), other files that mentioned it were once left
        # un-updated (43 stale references were measured).
        self.assertEqual(gate.find_stale_doc_references(), [])

    def test_unproven_public_type_breaks_the_scan_gate(self):
        # `public-surface-inventory.py --check` ran in no gate; the strictness of the rule
        # loosened silently twice (two unproven exceptions).
        runner = mock.Mock(side_effect=[
            mock.Mock(returncode=1, stdout="", stderr="audit: 1 unproven type, 0 stale reasons\n"),
            mock.Mock(returncode=0, stdout="Tracon.Abstractions\tTracon.SampleType\tclass\tunproven\n", stderr=""),
        ])
        with mock.patch.object(gate.subprocess, "run", runner):
            found = gate.public_surface_violations()

        self.assertTrue(any("Tracon.SampleType" in line for line in found), found)
        self.assertIn("public type without evidence", "\n".join(found))

    def test_the_inventory_gets_flags_and_a_class_it_accepts(self):
        # The real script must accept the exact class name. The `--check` call runs for real in
        # `test_repo_public_surface_has_no_unproven_type`; the `--list` call runs only when the audit is red.
        runner = mock.Mock(side_effect=[
            mock.Mock(returncode=1, stdout="", stderr="audit: 1 unproven type, 0 stale reasons\n"),
            mock.Mock(returncode=0, stdout="", stderr=""),
        ])
        with mock.patch.object(gate.subprocess, "run", runner):
            gate.public_surface_violations()

        commands = [call.args[0] for call in runner.call_args_list]
        self.assertEqual([command[2:] for command in commands], [["--check"], ["--list", "unproven"]])
        real = subprocess.run(commands[1], capture_output=True, text=True, encoding="utf-8", check=False)
        self.assertNotEqual(real.returncode, 2, real.stderr)

    def test_clean_inventory_does_not_break_the_scan_gate(self):
        runner = mock.Mock(return_value=mock.Mock(returncode=0, stdout="", stderr=""))
        with mock.patch.object(gate.subprocess, "run", runner):
            self.assertEqual(gate.public_surface_violations(), [])

    def test_scan_exit_code_follows_the_public_surface_finding_alone(self):
        # Every other finding class is emptied, so only the surface finding tells the two outcomes apart: with a
        # temporary root that fails for another reason, `scan` would return 1 both times and prove nothing.
        for violations, expected in (([], 0), (["Tracon.SampleType: unproven"], 1)):
            with self.subTest(violations=violations), tempfile.TemporaryDirectory() as directory, \
                    contextlib.ExitStack() as stack, contextlib.redirect_stdout(io.StringIO()) as output:
                root = self._empty_scan(stack, directory)
                stack.enter_context(mock.patch.object(gate, "public_surface_violations", return_value=violations))
                result = gate.scan(root)

            self.assertEqual(result, expected, output.getvalue())
            self.assertEqual("Tracon.SampleType" in output.getvalue(), expected == 1)

    def test_repo_public_surface_has_no_unproven_type(self):
        # CLASS GATE: the check that is real in this repository.
        self.assertEqual(gate.public_surface_violations(), [])

    def test_context7_tag_equal_to_latest_release_is_clean(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._context7_root(
                directory, {"previousVersions": [{"tag": "v1.0.0-preview.6"}]}, self._CHANGELOG)

            self.assertEqual(gate.context7_version_drift(root), [])

    def test_context7_tag_is_also_read_as_a_string(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._context7_root(directory, {"previousVersions": ["v1.0.0-preview.6"]}, self._CHANGELOG)

            self.assertEqual(gate.context7_version_drift(root), [])

    def test_context7_tag_behind_latest_release_breaks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._context7_root(
                directory, {"previousVersions": [{"tag": "v1.0.0-preview.5"}]}, self._CHANGELOG)

            found = gate.context7_version_drift(root)

        self.assertEqual(len(found), 1, found)
        self.assertIn("v1.0.0-preview.5", found[0])
        self.assertIn("v1.0.0-preview.6", found[0])

    def test_context7_empty_version_list_breaks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._context7_root(directory, {"previousVersions": []}, self._CHANGELOG)

            self.assertEqual(len(gate.context7_version_drift(root)), 1)

    def test_context7_malformed_json_breaks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._context7_root(directory, "{ broken", self._CHANGELOG)

            self.assertEqual(len(gate.context7_version_drift(root)), 1)

    def test_upgrade_baseline_equal_to_latest_release_is_clean(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._baseline_root(directory, {"version": "1.0.0-preview.6"}, self._CHANGELOG)

            self.assertEqual(gate.upgrade_baseline_drift(root), [])

    def test_upgrade_baseline_behind_latest_release_breaks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._baseline_root(directory, {"version": "1.0.0-preview.5"}, self._CHANGELOG)

            found = gate.upgrade_baseline_drift(root)

        self.assertEqual(len(found), 1, found)
        self.assertIn("1.0.0-preview.5", found[0])
        self.assertIn("1.0.0-preview.6", found[0])

    def test_upgrade_baseline_malformed_or_versionless_breaks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._baseline_root(directory, "{ broken", self._CHANGELOG)
            self.assertEqual(len(gate.upgrade_baseline_drift(root)), 1)

        with tempfile.TemporaryDirectory() as directory:
            root = self._baseline_root(directory, {"tag": "v1"}, self._CHANGELOG)
            self.assertEqual(len(gate.upgrade_baseline_drift(root)), 1)

    def test_upgrade_baseline_without_a_dated_release_breaks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._baseline_root(directory, {"version": "1.0.0-preview.6"}, "## [Unreleased]\n")

            self.assertEqual(len(gate.upgrade_baseline_drift(root)), 1)

    def test_repo_upgrade_baseline_is_the_latest_release(self):
        # CLASS GATE: the check that is real in this repository.
        self.assertEqual(gate.upgrade_baseline_drift(), [])

    def test_context7_without_a_dated_release_breaks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._context7_root(
                directory, {"previousVersions": [{"tag": "v1.0.0-preview.6"}]}, "## [Unreleased]\n")

            self.assertEqual(len(gate.context7_version_drift(root)), 1)

    def test_missing_context7_file_skips_the_check(self):
        with tempfile.TemporaryDirectory() as directory:
            self.assertEqual(gate.context7_version_drift(pathlib.Path(directory)), [])

    def test_aspire_sdk_equal_to_the_hosting_packages_is_clean(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._aspire_root(directory, "13.6.5", {"Aspire.Hosting.PostgreSQL": "13.6.5", "Other.Package": "1.0.0"})

            self.assertEqual(gate.aspire_sdk_drift(root), [])

    def test_aspire_sdk_behind_a_hosting_package_breaks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._aspire_root(directory, "13.6.4", {"Aspire.Hosting.PostgreSQL": "13.6.5"})

            found = gate.aspire_sdk_drift(root)

        self.assertEqual(len(found), 1, found)
        self.assertIn("13.6.4", found[0])
        self.assertIn("Aspire.Hosting.PostgreSQL is 13.6.5", found[0])
        self.assertIn("samples/Host/Host.csproj", found[0])

    def test_aspire_sdk_is_held_to_every_hosting_package(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._aspire_root(
                directory, "13.6.5", {"Aspire.Hosting.PostgreSQL": "13.6.5", "Aspire.Hosting.Redis": "13.6.4"})

            found = gate.aspire_sdk_drift(root)

        self.assertEqual(len(found), 1, found)
        self.assertIn("Aspire.Hosting.Redis is 13.6.4", found[0])

    def test_aspire_sdk_with_no_hosting_package_to_match_breaks(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._aspire_root(directory, "13.6.5", {"Other.Package": "1.0.0"})

            self.assertEqual(len(gate.aspire_sdk_drift(root)), 1)

    def test_aspire_sdk_check_is_skipped_without_an_app_host_or_a_package_file(self):
        with tempfile.TemporaryDirectory() as directory:
            self.assertEqual(gate.aspire_sdk_drift(self._aspire_root(directory, None, {"Aspire.Hosting.PostgreSQL": "1.0.0"})), [])

        with tempfile.TemporaryDirectory() as directory:
            self.assertEqual(gate.aspire_sdk_drift(self._aspire_root(directory, "13.6.5", None)), [])

    def test_repo_aspire_sdk_matches_the_hosting_packages(self):
        # CLASS GATE: the check that is real in this repository.
        self.assertEqual(gate.aspire_sdk_drift(), [])

    def test_scan_turns_red_on_aspire_sdk_drift_alone(self):
        for sdk, expected in (("13.6.5", 0), ("13.6.4", 1)):
            with self.subTest(sdk=sdk), tempfile.TemporaryDirectory() as directory, \
                    contextlib.ExitStack() as stack, contextlib.redirect_stdout(io.StringIO()) as output:
                for name, value in {
                    "find_sync_copies": [], "find_secrets": ([], 0), "find_stale_doc_references": [],
                    "public_surface_violations": [], "context7_version_drift": [], "upgrade_baseline_drift": [],
                }.items():
                    stack.enter_context(mock.patch.object(gate, name, return_value=value))
                root = self._aspire_root(directory, sdk, {"Aspire.Hosting.PostgreSQL": "13.6.5"})
                result = gate.scan(root)

            self.assertEqual(result, expected, output.getvalue())
            self.assertEqual("Aspire SDK version drift" in output.getvalue(), expected == 1)

    def test_scan_turns_red_on_context7_drift_alone(self):
        # The others are empty: only the tag tells the outcomes apart; if they were not mocked, `scan` would
        # return 1 in both cases and the test would prove nothing.
        empty = {
            "find_sync_copies": [], "find_secrets": ([], 0), "find_stale_doc_references": [],
            "public_surface_violations": [],
        }
        for tag, expected in (("v1.0.0-preview.6", 0), ("v1.0.0-preview.5", 1)):
            with self.subTest(tag=tag), tempfile.TemporaryDirectory() as directory, \
                    contextlib.ExitStack() as stack, contextlib.redirect_stdout(io.StringIO()) as output:
                for name, value in empty.items():
                    stack.enter_context(mock.patch.object(gate, name, return_value=value))
                root = self._context7_root(directory, {"previousVersions": [{"tag": tag}]}, self._CHANGELOG)
                result = gate.scan(root)

            self.assertEqual(result, expected, output.getvalue())
            self.assertEqual("v1.0.0-preview.5" in output.getvalue(), expected == 1)

    def test_scan_turns_red_with_the_extension_finding_class_title_and_violations(self):
        extension = gate.Extension(scan_checks=(
            gate.ScanCheck("clean class", lambda root: []),
            gate.ScanCheck("dirty class", lambda root: ["a.cs:3: trace", "b.cs:4: trace"]),
        ))
        with tempfile.TemporaryDirectory() as directory, contextlib.ExitStack() as stack, \
                contextlib.redirect_stdout(io.StringIO()) as output:
            result = gate.scan(self._empty_scan(stack, directory), extension)

        self.assertEqual(1, result)
        self.assertIn("Scan: ❌ dirty class", output.getvalue())
        self.assertIn("  a.cs:3: trace", output.getvalue())
        self.assertNotIn("clean class", output.getvalue())

    def test_scan_is_green_when_extension_checks_are_clean_and_passes_the_root(self):
        observed = []
        extension = gate.Extension(scan_checks=(gate.ScanCheck("class", lambda root: observed.append(root) or []),))
        with tempfile.TemporaryDirectory() as directory, contextlib.ExitStack() as stack, \
                contextlib.redirect_stdout(io.StringIO()) as output:
            root = self._empty_scan(stack, directory)
            result = gate.scan(root, extension)

        self.assertEqual(0, result, output.getvalue())
        self.assertEqual([root], observed)

    def test_public_root_without_extension_runs_no_extension_finding_class(self):
        self.assertEqual((), gate.PUBLIC.scan_checks)

    def test_scan_truncates_a_long_extension_violation_list_at_twenty(self):
        extension = gate.Extension(scan_checks=(gate.ScanCheck("class", lambda root: [f"d{i}.cs" for i in range(25)]),))
        with tempfile.TemporaryDirectory() as directory, contextlib.ExitStack() as stack, \
                contextlib.redirect_stdout(io.StringIO()) as output:
            gate.scan(self._empty_scan(stack, directory), extension)

        self.assertIn("  d19.cs", output.getvalue())
        self.assertNotIn("d20.cs", output.getvalue())
        self.assertIn("… +5", output.getvalue())

    def test_repo_context7_version_matches_the_latest_release(self):
        # CLASS GATE: the check that is real in this repository.
        self.assertEqual(gate.context7_version_drift(), [])


class MalformedXmlScanTests(unittest.TestCase):
    def _write(self, root: pathlib.Path, name: str, text: str) -> None:
        path = root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def test_a_double_hyphen_inside_an_xml_comment_is_reported(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._write(root, "samples/NuGet.config", "<configuration><!-- run gate.py release --dry-run --></configuration>")
            self._write(root, "Directory.Build.props", "<Project><!-- fine --></Project>")
            self._write(root, "notes.txt", "<not xml")

            found = gate.find_malformed_xml(root)

        self.assertEqual(1, len(found), found)
        self.assertTrue(found[0].startswith(str(pathlib.Path("samples", "NuGet.config")) + ":"), found)

    def test_excluded_build_trees_are_not_read(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._write(root, "obj/generated.props", "<broken")

            self.assertEqual([], gate.find_malformed_xml(root))

    def test_scan_turns_red_on_a_malformed_configuration_file_alone(self):
        empty = {
            "find_sync_copies": [], "find_secrets": ([], 0), "find_stale_doc_references": [],
            "public_surface_violations": [], "context7_version_drift": [], "upgrade_baseline_drift": [],
        }
        with tempfile.TemporaryDirectory() as directory, contextlib.ExitStack() as stack, \
                contextlib.redirect_stdout(io.StringIO()) as output:
            for name, value in empty.items():
                stack.enter_context(mock.patch.object(gate, name, return_value=value))
            root = pathlib.Path(directory)
            self._write(root, "Directory.Build.targets", "<Project><!-- a -- b --></Project>")

            result = gate.scan(root)

        self.assertEqual(1, result, output.getvalue())
        self.assertIn("not well-formed XML", output.getvalue())

    def test_scan_hands_its_extension_to_the_secret_scan(self):
        extension = gate.Extension(record_dirs=("archive",))
        with tempfile.TemporaryDirectory() as directory, contextlib.ExitStack() as stack, \
                contextlib.redirect_stdout(io.StringIO()):
            for name, value in {
                "find_sync_copies": [], "find_stale_doc_references": [], "public_surface_violations": [],
                "context7_version_drift": [], "upgrade_baseline_drift": [],
            }.items():
                stack.enter_context(mock.patch.object(gate, name, return_value=value))
            secrets = stack.enter_context(mock.patch.object(gate, "find_secrets", return_value=([], 0)))

            gate.scan(pathlib.Path(directory), extension)

        secrets.assert_called_once_with(pathlib.Path(directory), extension)


class SyntheticCredentialTests(unittest.TestCase):
    """The only way to verify a secret scanner is to show it a fake
    credential; an exception is not HIDDEN, it is MARKED."""

    def test_unmarked_credential_is_caught(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = pathlib.Path(temporary)
            (root / "src").mkdir()
            (root / "src" / "a.cs").write_text(SECRET_LINE, encoding="utf-8")

            found, skipped = gate.find_secrets(root)

        self.assertEqual(len(found), 1)
        self.assertEqual(skipped, 0)

    def test_marked_line_is_skipped_and_counted(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = pathlib.Path(temporary)
            (root / "src").mkdir()
            (root / "src" / "a.cs").write_text(SECRET_LINE + "  // " + MARKER, encoding="utf-8")

            found, skipped = gate.find_secrets(root)

        self.assertEqual(found, [])
        self.assertEqual(skipped, 1)

    def test_marker_must_be_on_the_same_line(self):
        # 🚨 A comment on the line above is not enough: the exception must appear on the
        # LINE that carries it, otherwise it gets lost in review.
        with tempfile.TemporaryDirectory() as temporary:
            root = pathlib.Path(temporary)
            (root / "src").mkdir()
            (root / "src" / "a.cs").write_text("// " + MARKER + "\n" + SECRET_LINE, encoding="utf-8")

            found, skipped = gate.find_secrets(root)

        self.assertEqual(len(found), 1)
        self.assertEqual(skipped, 0)


class TwoLayerSecretScanTests(unittest.TestCase):
    """2026-09-19. While the gate was GREEN, a real `ApiKeyGenerator` output sat in the archive
    tree. There were two independent gaps: the pattern did not recognise the product's own
    key format, and the scope never walked the two trees that carry real run output
    (the archive and the manual-test records)."""

    # Real format: `ap_` + tenant suffix + `_` + base64url(32 bytes) = 43 characters.
    GENERATED_KEY = "ap_default_" + ("2zKqRNjJ6MVXcwtTxPKuXkouy85tReMOhGAgYr9MGzo")
    # The directories that hold records of past runs are configured by the extension, not by the public gate.
    EXTENSION = gate.Extension(record_dirs=("archive", "manual-records"))

    def _scan_path(self, relative_path, line):
        with tempfile.TemporaryDirectory() as temporary:
            root = pathlib.Path(temporary)
            path = root / relative_path
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(line + "\n", encoding="utf-8")
            return gate.find_secrets(root, self.EXTENSION)

    def test_generated_key_is_caught_in_the_archive_tree(self):
        # 🚨 This is exactly the case that was missed. An archived record carries REAL run
        # output - it is the one place a generated credential would get pasted.
        found, _ = self._scan_path("archive/past/99-X.md", self.GENERATED_KEY)

        self.assertEqual(len(found), 1)

    def test_generated_key_is_caught_in_the_manual_test_tree(self):
        found, _ = self._scan_path("manual-records/99-X.md", self.GENERATED_KEY)

        self.assertEqual(len(found), 1)

    def test_local_setup_statement_in_the_archive_does_not_break_the_gate(self):
        # In an archived or manual-test record a docker password is not a defect but a
        # reproducibility instruction. Opening the scope to every pattern would have flagged 48 lines,
        # and the exception list would have made the gate itself meaningless.
        found, skipped = self._scan_path("archive/past/99-Y.md", SECRET_LINE)

        self.assertEqual(found, [])
        self.assertEqual(skipped, 0)

    def test_local_setup_statement_in_the_code_tree_is_caught(self):
        found, _ = self._scan_path("src/b.cs", SECRET_LINE)

        self.assertEqual(len(found), 1)

    def test_snake_case_text_is_not_mistaken_for_a_key(self):
        # 🚨 Writing `{43,}` would catch snake_case English text; measured, 70+
        # false positives. The length must be given EXACTLY.
        found, _ = self._scan_path(
            "src/c.cs",
            "ap_on_total_source_code_size_for_JavaScript_files_in_the_TypeScript_x")

        self.assertEqual(found, [])

    def test_short_display_prefix_is_not_mistaken_for_a_key(self):
        # `KeyPrefix` is the 12-character display prefix the product designed itself
        # and it legitimately appears in records.
        found, _ = self._scan_path("archive/past/99-Y.md", 'keyPrefix":"ap_default_2"')

        self.assertEqual(found, [])

    def test_marked_line_in_the_archive_is_skipped_and_counted(self):
        found, skipped = self._scan_path(
            "archive/past/99-X.md", self.GENERATED_KEY + " <!-- " + MARKER + " -->")

        self.assertEqual(found, [])
        self.assertEqual(skipped, 1)


if __name__ == "__main__":
    unittest.main()
