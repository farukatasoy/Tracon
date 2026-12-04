"""Tests of the single-build chain: pack once in CI, verify, rehearse and publish the same packages."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class BuildOnceChainTests(unittest.TestCase):
    """`pack` · `verify-packages` · `release --package-directory`.

    A fake repository root carries two packages: `Tracon.Core` (library, with baseline
    validation) and `Tracon` (meta, no `.snupkg`)."""

    COMMIT = "0123456789abcdef0123456789abcdef01234567"
    VERSION = "1.0.0-preview.2.47"
    BASELINE = "1.0.0-preview.2"

    @staticmethod
    def _bc():
        sys.path.insert(0, str(ROOT / "scripts"))
        return importlib.import_module("breaking_changes")

    def _root(self, directory: str) -> pathlib.Path:
        root = pathlib.Path(directory) / "repo"
        for project_id, body in (
                ("Tracon.Core", ""),
                ("Tracon", "<PropertyGroup><IncludeBuildOutput>false</IncludeBuildOutput></PropertyGroup>")):
            project = root / "src" / project_id
            project.mkdir(parents=True)
            (project / f"{project_id}.csproj").write_text(
                f'<Project Sdk="Microsoft.NET.Sdk">\n{body}\n</Project>\n', encoding="utf-8")
        _write_src_build_props(root)
        return root

    def _write_package(self, directory: pathlib.Path, project_id: str, *, version: str | None = None,
                       commit: str | None = None) -> None:
        version = version or self.VERSION
        commit = commit or self.COMMIT
        library = project_id == "Tracon.Core"
        nuspec = (
            f'<package><metadata><id>{project_id}</id><license type="expression">MIT</license>'
            f'<repository type="git" url="https://example.invalid" commit="{commit}" />'
            f"<releaseNotes>https://tracon.dev/changelog/{version}</releaseNotes></metadata></package>")
        with zipfile.ZipFile(directory / f"{project_id}.{version}.nupkg", "w") as archive:
            for entry in ("icon.png", "README.md"):
                archive.writestr(entry, "x")
            archive.writestr("LICENSE.md", FAKE_LICENSE_TEXT)
            archive.writestr(f"{project_id}.nuspec", nuspec)
            if library:
                archive.writestr(f"lib/net10.0/{project_id}.xml", "<doc />")
        if library:
            with zipfile.ZipFile(directory / f"{project_id}.{version}.snupkg", "w") as archive:
                archive.writestr(f"lib/net10.0/{project_id}.pdb", "pdb")

    def _git(self, *, status=(), commit=None):
        head = commit or self.COMMIT

        def fake(*args):
            if args[0] == "status":
                return list(status)
            if args[:2] == ("rev-parse", "HEAD"):
                return [head]
            return []
        return fake

    def _pack(self, root: pathlib.Path, output: pathlib.Path, *, report: bool = True, status=(), not_run=(),
              version: str | None = None):
        """`pack_for_ci` with the dotnet pack replaced by a writer of fake packages."""
        bc = self._bc()
        calls: list[list[str]] = []

        def fake_run(command, **kwargs):
            calls.append(list(command))
            self._write_package(output, "Tracon.Core", version=version)
            self._write_package(output, "Tracon", version=version)
            if report:
                (output / "api-compat" / "Tracon.Core.xml").write_text("<Suppressions />", encoding="utf-8")
            return mock.Mock(returncode=0)

        text = io.StringIO()
        with contextlib.ExitStack() as stack:
            stack.enter_context(mock.patch.object(gate, "_git", side_effect=self._git(status=status)))
            stack.enter_context(mock.patch.object(bc, "resolve_baseline", return_value=self.BASELINE))
            stack.enter_context(mock.patch.object(bc, "stale_first_release_flags", return_value=[]))
            stack.enter_context(mock.patch.object(bc, "restore_baselines", lambda ids, version, work: work / "packages"))
            stack.enter_context(mock.patch.object(bc, "baseline_source_violations", return_value=[]))
            stack.enter_context(mock.patch.object(bc, "validation_not_run", return_value=list(not_run)))
            stack.enter_context(mock.patch("subprocess.run", side_effect=fake_run))
            stack.enter_context(contextlib.redirect_stdout(text))
            result = gate.pack_for_ci(output, root=root)
        return result, calls, text.getvalue()

    def _rehearse(self, root: pathlib.Path, package_dir: pathlib.Path, *, commit=None, version=None,
                  breaking=0, baseline=None):
        bc = self._bc()
        samples = importlib.import_module("release_extension_samples")
        release_dir = root / "artifacts" / "package" / "release"
        text = io.StringIO()
        with contextlib.ExitStack() as stack:
            stack.enter_context(mock.patch.object(gate, "_git", side_effect=self._git(commit=commit)))
            stack.enter_context(mock.patch.object(bc, "resolve_baseline", return_value=baseline or self.BASELINE))
            not_run = stack.enter_context(mock.patch.object(bc, "validation_not_run", return_value=[]))
            check = stack.enter_context(mock.patch.object(bc, "check", return_value=breaking))
            # The surfaces of the other kinds are read after ApiCompat; their own tests are in contract_breaks_test.py.
            stack.enter_context(mock.patch.object(importlib.import_module("contract_breaks"), "check", return_value=0))
            run = stack.enter_context(mock.patch("subprocess.run"))
            stack.enter_context(mock.patch.object(gate, "_npm_dry_run", return_value=0))
            stack.enter_context(mock.patch.object(samples, "verify", return_value=0))
            stack.enter_context(contextlib.redirect_stdout(text))
            result = gate.rehearse_package_directory(package_dir, version, root=root, release_dir=release_dir)
        return result, release_dir, text.getvalue(), run, not_run, check

    def _packed(self, directory: str, **kwargs) -> tuple[pathlib.Path, pathlib.Path]:
        root = self._root(directory)
        output = pathlib.Path(directory) / "ci-packages"
        result, _, text = self._pack(root, output, **kwargs)
        self.assertEqual(result, 0, text)
        return root, output

    @staticmethod
    def _manifest(directory: pathlib.Path) -> dict:
        return json.loads((directory / "package-manifest.json").read_text(encoding="utf-8"))

    @staticmethod
    def _rewrite_manifest(directory: pathlib.Path, change) -> None:
        path = directory / "package-manifest.json"
        manifest = json.loads(path.read_text(encoding="utf-8"))
        change(manifest)
        path.write_text(json.dumps(manifest), encoding="utf-8")

    @staticmethod
    def _snapshot(directory: pathlib.Path) -> dict[str, str]:
        return {path.relative_to(directory).as_posix(): gate._sha256(path)
                for path in directory.rglob("*") if path.is_file()}

    # --- pack ------------------------------------------------------------------

    def test_pack_writes_a_single_pack_with_no_build_and_a_manifest(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._root(directory)
            output = pathlib.Path(directory) / "ci-packages"

            result, calls, text = self._pack(root, output)
            manifest = self._manifest(output)

        self.assertEqual(result, 0, text)
        self.assertEqual(len(calls), 1)
        self.assertEqual(calls[0][:2], ["dotnet", "pack"])
        self.assertIn("--no-build", calls[0])
        self.assertIn(f"-p:TraconApiCompatReportDir={output / 'api-compat'}", calls[0])
        self.assertEqual(manifest["commit"], self.COMMIT)
        self.assertEqual(manifest["version"], self.VERSION)
        self.assertEqual(manifest["baseline"], self.BASELINE)
        self.assertEqual([entry["id"] for entry in manifest["packages"]], ["Tracon", "Tracon.Core"])
        self.assertIsNone(manifest["packages"][0]["symbolsFile"])
        self.assertEqual(manifest["apiCompat"], [{
            "id": "Tracon.Core", "report": "api-compat/Tracon.Core.xml",
            "sha256": manifest["apiCompat"][0]["sha256"], "validationRan": True}])

    def test_pack_of_an_unchanged_package_without_a_report_is_a_legitimate_record(self):
        """For an unchanged package the SDK writes no report."""
        with tempfile.TemporaryDirectory() as directory:
            _, output = self._packed(directory, report=False)

            records = self._manifest(output)["apiCompat"]

        self.assertEqual(records, [{"id": "Tracon.Core", "report": None, "sha256": None, "validationRan": True}])

    def test_pack_carries_no_bypass_flag(self):
        """`pack` is a public command: it offers no way to bypass the cleanliness check."""
        with tempfile.TemporaryDirectory() as directory:
            root = self._root(directory)
            _, calls, _ = self._pack(root, pathlib.Path(directory) / "ci-packages")
        help_text = io.StringIO()
        with contextlib.redirect_stdout(help_text), self.assertRaises(SystemExit):
            gate.main(["pack", "--help"])

        for flag in ("TraconSkipCleanWorkingTreeCheck", "TraconAllowDirtyPack"):
            self.assertFalse(any(flag in argument for argument in calls[0]), flag)
            self.assertNotIn(flag, help_text.getvalue())
        self.assertNotIn("--izin", help_text.getvalue())  # legacy-name
        self.assertNotIn("--allow", help_text.getvalue())

    def test_pack_tries_no_pack_on_a_dirty_tree(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._root(directory)
            output = pathlib.Path(directory) / "ci-packages"

            result, calls, text = self._pack(root, output, status=["?? notes.txt"])

            self.assertFalse(output.exists())
        self.assertEqual(result, 1)
        self.assertEqual(calls, [])
        self.assertIn("?? notes.txt", text)

    def test_pack_rejects_when_git_is_missing(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._root(directory)
            text = io.StringIO()
            with mock.patch.object(gate, "_git", return_value=None), \
                    mock.patch("subprocess.run") as run, contextlib.redirect_stdout(text):
                result = gate.pack_for_ci(pathlib.Path(directory) / "ci-packages", root=root)

        self.assertEqual(result, 1)
        run.assert_not_called()

    def test_pack_rejects_a_non_empty_directory_without_deleting_it(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._root(directory)
            output = pathlib.Path(directory) / "ci-packages"
            output.mkdir()
            leftover = output / "Tracon.Core.1.0.0-preview.2.46.nupkg"
            leftover.write_bytes(b"half written")

            result, calls, text = self._pack(root, output)

            self.assertTrue(leftover.exists())
            self.assertEqual(leftover.read_bytes(), b"half written")
        self.assertEqual(result, 1)
        self.assertEqual(calls, [])
        self.assertIn("The output directory is not empty", text)

    def test_pack_rejects_a_second_run_into_the_same_directory(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            before = self._snapshot(output)

            result, calls, _ = self._pack(root, output)

            self.assertEqual(self._snapshot(output), before)
        self.assertEqual(result, 1)
        self.assertEqual(calls, [])

    def test_pack_writes_no_manifest_when_the_validation_did_not_run(self):
        """The semaphore lives in the pack stage; if it is red, the half-written directory stays without
        a manifest and the next run rejects it."""
        with tempfile.TemporaryDirectory() as directory:
            root = self._root(directory)
            output = pathlib.Path(directory) / "ci-packages"

            result, _, text = self._pack(root, output, not_run=["Tracon.Core: package validation did not run in this pack"])

            self.assertFalse((output / "package-manifest.json").exists())
            self.assertEqual(gate.package_directory_problems(output), ["package-manifest.json is missing"])
        self.assertEqual(result, 1)
        self.assertIn("The package validation did not run in this pack", text)

    # --- verify-packages --------------------------------------------------------

    def test_verify_packages_green(self):
        with tempfile.TemporaryDirectory() as directory:
            _, output = self._packed(directory)

            self.assertEqual(gate.package_directory_problems(output), [])

    def test_verify_packages_reports_a_single_byte_difference_with_the_file_name(self):
        with tempfile.TemporaryDirectory() as directory:
            _, output = self._packed(directory)
            with (output / f"Tracon.Core.{self.VERSION}.nupkg").open("ab") as handle:
                handle.write(b"\0")

            problems = gate.package_directory_problems(output)

        self.assertEqual(problems, [f"SHA-256 differs: Tracon.Core.{self.VERSION}.nupkg"])

    def test_verify_packages_reports_a_missing_and_an_extra_file(self):
        with tempfile.TemporaryDirectory() as directory:
            _, output = self._packed(directory)
            (output / f"Tracon.Core.{self.VERSION}.snupkg").unlink()
            (output / "Tracon.Extra.1.0.0.nupkg").write_bytes(b"x")
            (output / "api-compat" / "Tracon.Extra.xml").write_text("<x />", encoding="utf-8")

            problems = gate.package_directory_problems(output)

        self.assertIn(f"missing: Tracon.Core.{self.VERSION}.snupkg", problems)
        self.assertIn("file not in the manifest: Tracon.Extra.1.0.0.nupkg", problems)
        self.assertIn("file not in the manifest: api-compat/Tracon.Extra.xml", problems)

    def test_verify_packages_reports_an_empty_a_missing_and_a_malformed_manifest(self):
        with tempfile.TemporaryDirectory() as directory:
            base = pathlib.Path(directory)
            (base / "empty").mkdir()
            (base / "no-manifest").mkdir()
            (base / "no-manifest" / "Tracon.Core.1.nupkg").write_bytes(b"x")
            (base / "malformed").mkdir()
            (base / "malformed" / "package-manifest.json").write_text("{", encoding="utf-8")
            (base / "schema").mkdir()
            (base / "schema" / "package-manifest.json").write_text(
                json.dumps({"dirty": False, "packages": [{"id": "X", "file": "../X.nupkg", "sha256": "0" * 64}]}),
                encoding="utf-8")

            self.assertEqual(gate.package_directory_problems(base / "absent"), [f"{base / 'absent'}: directory not found"])
            self.assertEqual(gate.package_directory_problems(base / "empty"), [f"{base / 'empty'}: directory is empty"])
            self.assertEqual(gate.package_directory_problems(base / "no-manifest"), ["package-manifest.json is missing"])
            self.assertTrue(gate.package_directory_problems(base / "malformed")[0].startswith("package-manifest.json could not be read"))
            self.assertIn("package-manifest.json: X carries an invalid file/SHA-256 record",
                          gate.package_directory_problems(base / "schema"))

    def test_verify_packages_command_exit_code(self):
        with tempfile.TemporaryDirectory() as directory:
            _, output = self._packed(directory)
            text = io.StringIO()
            with contextlib.redirect_stdout(text):
                green = gate.main(["verify-packages", str(output)])
                (output / f"Tracon.{self.VERSION}.nupkg").unlink()
                red = gate.main(["verify-packages", str(output)])

        self.assertEqual((green, red), (0, 1))
        self.assertIn(f"missing: Tracon.{self.VERSION}.nupkg", text.getvalue())

    # --- release --dry-run --package-directory ---------------------------------------

    def test_package_directory_mode_calls_no_pack_and_no_semaphore_and_runs_the_shared_path(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)

            with mock.patch.object(gate, "_finish_release_rehearsal", return_value=0) as finish:
                result, _, text, run, not_run, _ = self._rehearse(root, output)

        self.assertEqual(result, 0, text)
        run.assert_not_called()
        not_run.assert_not_called()
        finish.assert_called_once()
        self.assertEqual(finish.call_args.kwargs["staging_dir"], output)
        self.assertEqual(finish.call_args.kwargs["breaking_gate"].report_dir, output / "api-compat")
        self.assertIsNotNone(finish.call_args.kwargs["input_manifest"])

    def test_package_directory_mode_green_input_unchanged_and_manifest_equal(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            before = self._snapshot(output)

            result, release_dir, text, run, not_run, check = self._rehearse(root, output)

            self.assertEqual(result, 0, text)
            # The pack-time evidence is not called on the shared path either.
            not_run.assert_not_called()
            self.assertEqual(self._snapshot(output), before)
            written = self._manifest(release_dir)
            source = self._manifest(output)
            for field in ("version", "commit", "baseline", "packages"):
                self.assertEqual(written[field], source[field], field)
            self.assertEqual(gate.package_directory_problems(release_dir), [])
            self.assertEqual(check.call_args.kwargs["report_dir"], output / "api-compat")
        run.assert_not_called()
        self.assertIn("The manifest matches the input", text)

    def test_package_directory_mode_makes_no_copy_while_the_breaking_gate_is_red(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)

            result, release_dir, _, _, _, _ = self._rehearse(root, output, breaking=1)

            self.assertFalse(release_dir.exists())
        self.assertEqual(result, 1)

    def test_package_directory_mode_reports_a_missing_report_when_there_is_no_report_record(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            (output / "api-compat" / "Tracon.Core.xml").unlink()
            self._rewrite_manifest(output, lambda manifest: manifest.update(apiCompat=[]))

            result, _, text, *_ = self._rehearse(root, output)

        self.assertEqual(result, 1)
        self.assertIn("report missing: Tracon.Core", text)

    def test_package_directory_mode_is_red_when_the_report_file_is_missing(self):
        """The record claims a report but `api-compat/` is empty: it does not count as 'no breaking change'."""
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            (output / "api-compat" / "Tracon.Core.xml").unlink()

            result, _, text, *_ = self._rehearse(root, output)

        self.assertEqual(result, 1)
        self.assertIn("missing: api-compat/Tracon.Core.xml", text)

    def test_package_directory_mode_is_red_without_a_record_that_validation_ran(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory, report=False)
            self._rewrite_manifest(output, lambda manifest: manifest["apiCompat"][0].update(validationRan=False))

            result, _, text, *_ = self._rehearse(root, output)

        self.assertEqual(result, 1)
        self.assertIn("report missing: Tracon.Core (no record that validation ran)", text)

    def test_package_directory_mode_rejects_another_commit(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)

            result, release_dir, text, *_ = self._rehearse(root, output, commit="f" * 40)

            self.assertFalse(release_dir.exists())
        self.assertEqual(result, 1)
        self.assertIn("The packages come from another commit", text)

    def test_nuspec_commit_that_is_not_head_turns_red(self):
        """The manifest commit is right but the package itself names another commit."""
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            self._write_package(output, "Tracon.Core", commit="e" * 40)
            self._rewrite_manifest(output, lambda manifest: [
                entry.update(sha256=gate._sha256(output / entry["file"]))
                for entry in manifest["packages"] if entry["id"] == "Tracon.Core"])

            result, _, text, *_ = self._rehearse(root, output)

        self.assertEqual(result, 1)
        self.assertIn(f"the repository commit '{'e' * 40}' is not HEAD", text)

    def test_package_directory_mode_rejects_another_baseline(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)

            result, _, text, *_ = self._rehearse(root, output, baseline="1.0.0-preview.1")

        self.assertEqual(result, 1)
        self.assertIn("validated against another baseline", text)

    def test_package_directory_mode_rejects_two_version_lines(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            self._write_package(output, "Tracon", version="1.0.0-preview.2.48")
            (output / f"Tracon.{self.VERSION}.nupkg").unlink()
            self._rewrite_manifest(output, lambda manifest: [
                entry.update(file=f"Tracon.1.0.0-preview.2.48.nupkg",
                             sha256=gate._sha256(output / "Tracon.1.0.0-preview.2.48.nupkg"))
                for entry in manifest["packages"] if entry["id"] == "Tracon"])

            result, _, text, *_ = self._rehearse(root, output)

        self.assertEqual(result, 1)
        self.assertIn("not on one version line", text)

    def test_package_directory_mode_checks_the_version_as_the_expected_version(self):
        """--package-version together with --package-directory is allowed."""
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)

            result, _, text, *_ = self._rehearse(root, output, version="1.0.0-preview.3")

        self.assertEqual(result, 1)
        self.assertIn("Package not produced", text)

    CUT = "1.0.0-preview.3"

    def _publishing_rehearsal(self, changelog: str, *, version: str | None = CUT):
        """The rehearsal of a manual run that publishes: packages of CUT, the version input, a CHANGELOG.md."""
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory, version=self.CUT)
            (root / "CHANGELOG.md").write_text(changelog, encoding="utf-8")

            result, _, text, *_ = self._rehearse(root, output, version=version)
        return result, text

    def test_publishing_a_version_needs_its_dated_section_in_the_changelog(self):
        result, text = self._publishing_rehearsal("# Changelog\n\n## [Unreleased]\n\n- Something.\n")

        self.assertEqual(result, 1)
        self.assertIn("no dated '## [1.0.0-preview.3] - <date>' section", text)

    def test_publishing_a_version_that_is_not_the_cut_waiting_for_its_tag_is_refused(self):
        result, text = self._publishing_rehearsal(
            "# Changelog\n\n## [Unreleased]\n\n## [1.0.0-preview.4] - 2026-10-02\n- b\n"
            "## [1.0.0-preview.3] - 2026-10-01\n- a\n")

        self.assertEqual(result, 1)
        self.assertIn("The cut waiting for its tag is '1.0.0-preview.4', not '1.0.0-preview.3'", text)

    def test_publishing_the_cut_that_waits_for_its_tag_passes(self):
        result, text = self._publishing_rehearsal(
            "# Changelog\n\n## [Unreleased]\n\n## [1.0.0-preview.3] - 2026-10-01\n- a\n"
            "## [1.0.0-preview.2] - 2026-09-20\n- y\n")

        self.assertEqual(result, 0, text)
        self.assertNotIn("[Unreleased]", text)

    def test_a_run_with_no_version_input_is_not_held_to_the_cut_rule(self):
        """An ordinary run only rehearses: it never reaches the publish jobs, so no section is demanded."""
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory, version=self.CUT)
            (root / "CHANGELOG.md").write_text("# Changelog\n\n## [Unreleased]\n\n- Something.\n", encoding="utf-8")

            result, _, text, *_ = self._rehearse(root, output)

        self.assertEqual(result, 0, text)

    def test_package_directory_mode_rejects_a_package_outside_the_input_in_release_dir(self):
        """Rejection only; no file is deleted."""
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            release_dir = root / "artifacts" / "package" / "release"
            release_dir.mkdir(parents=True)
            old = release_dir / "Tracon.Core.1.0.0-preview.2.10.nupkg"
            old.write_bytes(b"old")

            result, _, text, *_ = self._rehearse(root, output)

            self.assertTrue(old.exists())
            self.assertEqual(sorted(path.name for path in release_dir.iterdir()), [old.name])
        self.assertEqual(result, 1)
        self.assertIn("holds packages outside the input (1): Tracon.Core.1.0.0-preview.2.10.nupkg", text)
        self.assertIn(f"rm -rf {release_dir}", text)

    def test_package_directory_mode_protects_the_same_identity_with_different_content(self):
        """On the copy path too: same name, different content -> no file is copied."""
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            release_dir = root / "artifacts" / "package" / "release"
            release_dir.mkdir(parents=True)
            name = f"Tracon.Core.{self.VERSION}.nupkg"
            with zipfile.ZipFile(release_dir / name, "w") as archive:
                archive.writestr("lib/net10.0/Tracon.Core.dll", "other")

            result, _, text, *_ = self._rehearse(root, output)

            self.assertEqual(sorted(path.name for path in release_dir.iterdir()), [name])
        self.assertEqual(result, 1)
        self.assertIn("but DIFFERENT content already exists", text)

    def test_truncated_package_in_release_dir_exits_1_with_the_file_name(self):
        """`_content_fingerprint` gives the file name, not a BadZipFile traceback."""
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            release_dir = root / "artifacts" / "package" / "release"
            release_dir.mkdir(parents=True)
            name = f"Tracon.Core.{self.VERSION}.nupkg"
            (release_dir / name).write_bytes((output / name).read_bytes()[:40])

            result, _, text, *_ = self._rehearse(root, output)

        self.assertEqual(result, 1)
        self.assertIn(f"❌ {name}: the package could not be read", text)

    def test_same_fingerprint_with_different_bytes_gives_a_manifest_mismatch(self):
        """An old copy carries the same content with different OPC bytes: a no-op promote
        does not change the raw SHA-256, and the manifest comparison catches it."""
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            release_dir = root / "artifacts" / "package" / "release"
            release_dir.mkdir(parents=True)
            name = f"Tracon.Core.{self.VERSION}.nupkg"
            with zipfile.ZipFile(output / name) as source, zipfile.ZipFile(release_dir / name, "w") as target:
                for entry in source.namelist():
                    target.writestr(entry, source.read(entry))
                target.writestr("package/services/metadata/core-properties/" + "a" * 32 + ".psmdcp", "random")

            result, _, text, *_ = self._rehearse(root, output)

        self.assertEqual(result, 1)
        self.assertIn("differs from the input manifest: packages", text)

    def test_interrupted_copy_leaves_no_file_under_the_final_name(self):
        with tempfile.TemporaryDirectory() as directory:
            base = pathlib.Path(directory)
            source = base / "input"
            release_dir = base / "release"
            source.mkdir()
            name = "Tracon.Core.1.0.0.nupkg"
            BuildOnceChainTests._zip(source / name)

            with mock.patch("os.replace", side_effect=KeyboardInterrupt), self.assertRaises(KeyboardInterrupt):
                gate._promote_staged_packages(source, release_dir, [name], copy=True)

            self.assertEqual(list(release_dir.iterdir()), [])
            self.assertTrue((source / name).exists())

    def test_copy_mode_does_not_move_the_input(self):
        with tempfile.TemporaryDirectory() as directory:
            base = pathlib.Path(directory)
            source = base / "input"
            release_dir = base / "release"
            source.mkdir()
            name = "Tracon.Core.1.0.0.nupkg"
            BuildOnceChainTests._zip(source / name)

            conflicts = gate._promote_staged_packages(source, release_dir, [name], copy=True)

            self.assertEqual(conflicts, [])
            self.assertEqual(gate._sha256(source / name), gate._sha256(release_dir / name))
            self.assertEqual([path.name for path in release_dir.iterdir()], [name])

    @staticmethod
    def _zip(path: pathlib.Path) -> None:
        with zipfile.ZipFile(path, "w") as archive:
            archive.writestr("lib/net10.0/Tracon.Core.dll", "dll")

    def test_package_outside_the_manifest_in_the_input_directory_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root, output = self._packed(directory)
            (output / "Tracon.Sneaky.1.0.0.nupkg").write_bytes(b"x")

            result, _, text, run, *_ = self._rehearse(root, output)

        self.assertEqual(result, 1)
        run.assert_not_called()
        self.assertIn("file not in the manifest: Tracon.Sneaky.1.0.0.nupkg", text)


if __name__ == "__main__":
    unittest.main()
