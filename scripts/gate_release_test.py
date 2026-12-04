"""Tests of package verification and the release rehearsal."""
from __future__ import annotations

from gate_test_support import *  # noqa: F403 - the shared loader, fixtures and helpers
from gate_test_support import setUpModule, tearDownModule  # noqa: F401 - module fixtures


class ReleaseTests(unittest.TestCase):
    """`scripts/gate.py release` - the pure Python logic. The end-to-end behavior that
    needs `dotnet pack` lives in `ReleaseArtifactTests.cs`."""

    def _write_csproj(self, root: pathlib.Path, project_id: str, body: str = "") -> None:
        directory = root / "src" / project_id
        directory.mkdir(parents=True)
        (directory / f"{project_id}.csproj").write_text(
            f'<Project Sdk="Microsoft.NET.Sdk">\n{body}\n</Project>\n', encoding="utf-8")
        _write_src_build_props(root)

    def test_packable_project_ids_exclude_ispackable_false(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._write_csproj(root, "Tracon.Core")
            self._write_csproj(root, "Tracon.Generators", "<PropertyGroup><IsPackable>false</IsPackable></PropertyGroup>")

            self.assertEqual(gate.packable_project_ids(root), ["Tracon.Core"])

    def test_package_profile_tells_tool_content_meta_and_library_apart(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._write_csproj(root, "Tracon.Cli", "<PropertyGroup><PackAsTool>true</PackAsTool></PropertyGroup>")
            self._write_csproj(
                root, "Tracon.Templates",
                "<PropertyGroup><IncludeBuildOutput>false</IncludeBuildOutput><PackageType>Template</PackageType></PropertyGroup>")
            self._write_csproj(root, "Tracon", "<PropertyGroup><IncludeBuildOutput>false</IncludeBuildOutput></PropertyGroup>")
            self._write_csproj(root, "Tracon.Core")

            self.assertEqual(gate._package_profile(root, "Tracon.Cli"), "tool")
            self.assertEqual(gate._package_profile(root, "Tracon.Templates"), "content")
            self.assertEqual(gate._package_profile(root, "Tracon"), "meta")
            self.assertEqual(gate._package_profile(root, "Tracon.Core"), "library")

    def test_naming_own_version_does_not_mix_up_another_package(self):
        """The file of another package whose id starts with the 'Tracon.' prefix
        ("Tracon.Core...") must not be taken as the package's own."""
        self.assertTrue(gate._names_own_version("Tracon", "Tracon.1.0.0-preview.1.nupkg"))
        self.assertFalse(gate._names_own_version("Tracon", "Tracon.Core.1.0.0-preview.1.nupkg"))
        self.assertTrue(gate._names_own_version("Tracon.Core", "Tracon.Core.1.0.0-preview.1.nupkg"))

    def test_when_a_version_is_requested_the_exact_file_name_is_looked_up(self):
        with tempfile.TemporaryDirectory() as directory:
            release_dir = pathlib.Path(directory)
            (release_dir / "Tracon.Core.1.0.0-preview.1.nupkg").write_bytes(b"")

            found = gate._resolve_nupkg(release_dir, "Tracon.Core", "1.0.0-preview.1")
            missing = gate._resolve_nupkg(release_dir, "Tracon.Core", "1.0.0-preview.2")

        self.assertIsNotNone(found)
        self.assertIsNone(missing)

    def test_when_no_version_is_requested_the_most_recently_written_own_file_is_chosen(self):
        """An older "most recently written" selection could pick a stale file left over from an
        EARLIER --package-version run, because an incremental `dotnet pack` may not regenerate the
        output of an unchanged project. Keeping stale files out of the directory is the job of the
        staging step; here only the choice of the CORRECT (newest) one of the two remaining
        candidates is measured."""
        with tempfile.TemporaryDirectory() as directory:
            release_dir = pathlib.Path(directory)
            old = release_dir / "Tracon.Core.1.0.0-preview.1.nupkg"
            new = release_dir / "Tracon.Core.0.0.0-preview.0.400.nupkg"
            old.write_bytes(b"")
            new.write_bytes(b"")
            os.utime(old, (1, 1))
            os.utime(new, (2, 2))

            found = gate._resolve_nupkg(release_dir, "Tracon.Core", None)

        self.assertEqual(found, new)

    def test_target_frameworks_read_the_single_project_override(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._write_csproj(root, "Tracon.Testing", "<PropertyGroup><TargetFrameworks>net10.0</TargetFrameworks></PropertyGroup>")
            self._write_csproj(root, "Tracon.Core")
            _write_src_build_props(root, "net10.0;net11.0")

            self.assertEqual(gate._target_frameworks(root, "Tracon.Testing"), ("net10.0",))
            # The default is READ from the props; it is not repeated in the script.
            self.assertEqual(gate._target_frameworks(root, "Tracon.Core"), ("net10.0", "net11.0"))

            (root / "src" / "Directory.Build.props").write_text("<Project />\n", encoding="utf-8")
            with self.assertRaises(ValueError):
                gate._target_frameworks(root, "Tracon.Core")

    @staticmethod
    def _write_fake_nupkg(path: pathlib.Path, *, content: bytes, psmdcp_guid: str = "0" * 32) -> None:
        """A minimal but REAL zip, shaped enough to exercise `_content_fingerprint`:
        one meaningful entry plus the two OPC entries NuGet regenerates with a
        random name on every real `dotnet pack` (see `_VOLATILE_OPC_ENTRY`)."""
        with zipfile.ZipFile(path, "w") as archive:
            archive.writestr("lib/net10.0/Thing.dll", content)
            archive.writestr("_rels/.rels", f"<Relationships><Relationship Target=\"/package/services/metadata/core-properties/{psmdcp_guid}.psmdcp\" /></Relationships>")
            archive.writestr(f"package/services/metadata/core-properties/{psmdcp_guid}.psmdcp", "<coreProperties />")

    # The "a stale package is cleaned" claim (the old `_clean_stale_packages` silently
    # deleted everything with the same identity BEFORE the run) gave way to the claim
    # "the same identity with different content is not promoted" - moving from staging to
    # release_dir now requires passing a content-fingerprint comparison
    # (not the raw SHA-256 - see `_content_fingerprint`).
    def test_new_package_moves_from_the_staging_directory_to_the_release_directory(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            staging_dir, release_dir = root / "staging", root / "release"
            staging_dir.mkdir()
            name = "Tracon.Core.1.0.0-preview.1.nupkg"
            self._write_fake_nupkg(staging_dir / name, content=b"content")

            conflicts = gate._promote_staged_packages(staging_dir, release_dir, [name])

            self.assertEqual(conflicts, [])
            self.assertTrue((release_dir / name).exists())
            self.assertFalse((staging_dir / name).exists())

    def test_same_content_fingerprint_passes_as_a_deterministic_no_op(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            staging_dir, release_dir = root / "staging", root / "release"
            staging_dir.mkdir()
            release_dir.mkdir()
            name = "Tracon.Core.1.0.0-preview.1.nupkg"
            self._write_fake_nupkg(staging_dir / name, content=b"same-content")
            self._write_fake_nupkg(release_dir / name, content=b"same-content")

            conflicts = gate._promote_staged_packages(staging_dir, release_dir, [name])

            self.assertEqual(conflicts, [])

    def test_different_random_opc_name_alone_is_not_a_conflict(self):
        """🚨 Measured (2026-09-03): on EVERY `dotnet pack` run NuGet writes
        `package/services/metadata/core-properties/<random>.psmdcp` with a
        NEW GUID and `_rels/.rels` carries that name - even packing the same commit
        twice in a row produces a DIFFERENT raw SHA-256. Had the raw file hash
        been compared, the SECOND run of an unchanged version would have been
        rejected every time as a 'different artifact'."""
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            staging_dir, release_dir = root / "staging", root / "release"
            staging_dir.mkdir()
            release_dir.mkdir()
            name = "Tracon.Core.1.0.0-preview.1.nupkg"
            self._write_fake_nupkg(staging_dir / name, content=b"same-content", psmdcp_guid="a" * 32)
            self._write_fake_nupkg(release_dir / name, content=b"same-content", psmdcp_guid="b" * 32)
            self.assertNotEqual(gate._sha256(staging_dir / name), gate._sha256(release_dir / name))

            conflicts = gate._promote_staged_packages(staging_dir, release_dir, [name])

            self.assertEqual(conflicts, [])

    def test_different_content_stops_the_run_and_keeps_the_existing_artifact(self):
        """Genuinely different content under the same identity (id+version): no file is
        promoted - not even the non-conflicting one - and the existing release_dir stays
        as it is."""
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            staging_dir, release_dir = root / "staging", root / "release"
            staging_dir.mkdir()
            release_dir.mkdir()
            conflicting = "Tracon.Core.1.0.0-preview.1.nupkg"
            clean = "Tracon.Abstractions.1.0.0-preview.1.nupkg"
            self._write_fake_nupkg(staging_dir / conflicting, content=b"new-content")
            self._write_fake_nupkg(release_dir / conflicting, content=b"old-content")
            self._write_fake_nupkg(staging_dir / clean, content=b"non-conflicting")

            conflicts = gate._promote_staged_packages(staging_dir, release_dir, [conflicting, clean])

            with zipfile.ZipFile(release_dir / conflicting) as archive:
                untouched_content = archive.read("lib/net10.0/Thing.dll")

            self.assertEqual(conflicts, [conflicting])
            self.assertEqual(untouched_content, b"old-content")
            self.assertFalse((release_dir / clean).exists())
            self.assertTrue((staging_dir / clean).exists())

    def test_manifest_carries_id_file_and_sha256_for_every_package(self):
        with tempfile.TemporaryDirectory() as directory:
            release_dir = pathlib.Path(directory)

            manifest_path = gate._write_manifest(
                release_dir,
                version="1.0.0-preview.1",
                commit="0123456789abcdef0123456789abcdef01234567",
                packages=[
                    {"id": "Tracon.Core", "file": "Tracon.Core.1.0.0-preview.1.nupkg", "sha256": "abc",
                     "symbolsFile": "Tracon.Core.1.0.0-preview.1.snupkg", "symbolsSha256": "def"},
                ],
            )
            manifest = json.loads(manifest_path.read_text(encoding="utf-8"))

        self.assertEqual(manifest["version"], "1.0.0-preview.1")
        self.assertEqual(manifest["dirty"], False)
        self.assertEqual(manifest["packages"][0]["id"], "Tracon.Core")
        self.assertEqual(manifest["packages"][0]["sha256"], "abc")

    def test_release_rejects_a_dirty_tree_early_and_tries_no_pack(self):
        with mock.patch.object(gate, "_git", return_value=[" M src/Directory.Build.props"]):
            with mock.patch("subprocess.run") as run:
                result = gate.release_rehearsal(None)

        self.assertEqual(result, 1)
        run.assert_not_called()

    def test_release_tries_no_pack_when_the_scan_is_red(self):
        """The tag run executes `scan` and a published tag cannot be taken back.
        Everything the scan would fail on (version-tag drift included) must show up BEFORE the tag,
        in the rehearsal; pack is never entered."""
        with mock.patch.object(gate, "_git", return_value=[]), \
                mock.patch.object(gate, "scan", return_value=1) as scan, \
                mock.patch.object(gate, "_pack_release", return_value=1) as pack:
            result = gate.release_rehearsal(None)

        self.assertEqual(result, 1)
        scan.assert_called_once()
        pack.assert_not_called()

    def test_release_without_git_cannot_resolve_the_baseline_and_tries_no_pack(self):
        """Without git the cleanliness check is skipped with a warning (the MSBuild gate
        is the second line of defence). The baseline step has no second line - red
        instead of a silent skip, and pack is never tried."""
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "src").mkdir()
            output = io.StringIO()

            with mock.patch.object(gate, "_git", return_value=None), \
                    mock.patch.object(gate, "scan", return_value=0):
                with mock.patch("subprocess.run", side_effect=OSError("no git")) as run:
                    with contextlib.redirect_stdout(output):
                        result = gate.release_rehearsal(None, root=root, release_dir=root / "artifacts" / "package" / "release")

        self.assertEqual(result, 1)
        self.assertIn("The baseline could not be resolved", output.getvalue())
        self.assertFalse(any(call.args[0][0] == "dotnet" for call in run.call_args_list))

    # --- Baseline, isolated restore and the order of the breaking gate -------------

    @staticmethod
    def _breaking_changes_module():
        # The gate.py module picks it up with `import breaking_changes`; the tests must patch the same
        # object (the sys.modules entry), not a copy.
        sys.path.insert(0, str(ROOT / "scripts"))
        return importlib.import_module("breaking_changes")

    def _rehearse(self, root: pathlib.Path, *, finish=None, restore=None, baseline="1.0.0-preview.2", not_run=None,
                  default_release_dir=False):
        bc = self._breaking_changes_module()
        pack_calls: list[list[str]] = []

        def fake_run(command, **kwargs):
            pack_calls.append(list(command))
            return mock.Mock(returncode=0)

        output = io.StringIO()
        resolve = mock.Mock(return_value=baseline) if isinstance(baseline, str) else mock.Mock(side_effect=baseline)
        with contextlib.ExitStack() as stack:
            stack.enter_context(mock.patch.object(gate, "_git", return_value=[]))
            stack.enter_context(mock.patch.object(gate, "scan", return_value=0))
            stack.enter_context(mock.patch.object(bc, "resolve_baseline", resolve))
            stack.enter_context(mock.patch.object(
                bc, "restore_baselines", restore or (lambda ids, version, work: work / "packages")))
            stack.enter_context(mock.patch.object(bc, "baseline_source_violations", return_value=[]))
            stack.enter_context(mock.patch.object(bc, "validation_not_run", not_run or mock.Mock(return_value=[])))
            stack.enter_context(mock.patch("subprocess.run", side_effect=fake_run))
            finish_mock = stack.enter_context(mock.patch.object(
                gate, "_finish_release_rehearsal", finish or mock.Mock(return_value=0)))
            stack.enter_context(contextlib.redirect_stdout(output))
            release_dir = None if default_release_dir else root / "artifacts" / "package" / "release"
            result = gate.release_rehearsal(None, root=root, release_dir=release_dir)
        return result, pack_calls, finish_mock, output.getvalue()

    def _library_root(self, directory: str) -> pathlib.Path:
        root = pathlib.Path(directory)
        self._write_csproj(root, "Tracon.Core")
        self._write_csproj(root, "Tracon", "<PropertyGroup><IncludeBuildOutput>false</IncludeBuildOutput></PropertyGroup>")
        return root

    def test_unresolvable_baseline_tries_no_pack(self):
        bc = self._breaking_changes_module()
        with tempfile.TemporaryDirectory() as directory:
            root = self._library_root(directory)

            result, pack_calls, finish, output = self._rehearse(
                root, baseline=bc.BaselineError("no 'v*' tag is reachable from HEAD"))

        self.assertEqual(result, 1)
        self.assertEqual(pack_calls, [])
        finish.assert_not_called()
        self.assertIn("❌ The baseline could not be resolved: no 'v*' tag is reachable from HEAD", output)

    def test_restore_error_names_the_package_and_tries_no_pack(self):
        bc = self._breaking_changes_module()

        def failing_restore(ids, version, work):
            raise bc.RestoreError(f"baseline packages could not be fetched from nuget.org (v{version}; {', '.join(ids)})")

        with tempfile.TemporaryDirectory() as directory:
            root = self._library_root(directory)

            result, pack_calls, finish, output = self._rehearse(root, restore=failing_restore)

        self.assertEqual(result, 1)
        self.assertEqual(pack_calls, [])
        finish.assert_not_called()
        # Only the baseline of the library package is requested; the meta package has no baseline.
        self.assertIn("(v1.0.0-preview.2; Tracon.Core)", output)

    def test_pack_receives_the_baseline_properties_and_the_report_directory(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._library_root(directory)

            result, pack_calls, finish, output = self._rehearse(root)

            gate = finish.call_args.kwargs["breaking_gate"]
            arguments = pack_calls[0]
            self.assertEqual(result, 0)
            self.assertEqual(len(pack_calls), 1)
            self.assertIn("-p:TraconPackageBaselineVersion=1.0.0-preview.2", arguments)
            self.assertIn(f"-p:TraconApiCompatReportDir={gate.report_dir}", arguments)
            self.assertTrue(any(argument.startswith("-p:TraconPackageBaselineRoot=") for argument in arguments))
            self.assertEqual(gate.report_dir.parent, root / "artifacts" / "package" / "api-compat")
            self.assertEqual(gate.baseline, "1.0.0-preview.2")
            self.assertIn("Baseline: v1.0.0-preview.2 (git describe)", output)
            self.assertIn("Baseline packages from the isolated cache (source api.nuget.org): 1", output)

    def test_report_directory_is_unique_per_run(self):
        with tempfile.TemporaryDirectory() as directory:
            root = self._library_root(directory)

            _, _, first, _ = self._rehearse(root)
            _, _, second, _ = self._rehearse(root)

            self.assertNotEqual(first.call_args.kwargs["breaking_gate"].report_dir,
                                second.call_args.kwargs["breaking_gate"].report_dir)

    def test_temporary_directories_are_deleted_on_an_exception_and_nothing_is_promoted(self):
        seen: dict[str, pathlib.Path] = {}

        def exploding_finish(**kwargs):
            seen["report"] = kwargs["breaking_gate"].report_dir
            seen["staging"] = kwargs["staging_dir"]
            raise KeyboardInterrupt

        def restore(ids, version, work):
            seen["work"] = work
            return work / "packages"

        with tempfile.TemporaryDirectory() as directory:
            root = self._library_root(directory)

            with self.assertRaises(KeyboardInterrupt):
                self._rehearse(root, finish=exploding_finish, restore=restore)

            self.assertFalse(seen["report"].exists())
            self.assertFalse(seen["staging"].exists())
            self.assertFalse(seen["work"].exists())
            self.assertFalse((root / "artifacts" / "package" / "release").exists())

    def test_rehearsal_writes_to_the_version_and_commit_directory_by_default_and_leaves_release_alone(self):
        """`release/` is the development feed; old versions there used to fail the rehearsal's sample
        gate AFTER minutes of packing (2026-09-24)."""
        with tempfile.TemporaryDirectory() as directory:
            root = self._library_root(directory)
            package_root = root / "artifacts" / "package"
            (package_root / "release").mkdir(parents=True)
            stale = package_root / "release" / "Tracon.Core.1.0.0-preview.2.82.nupkg"
            stale.write_bytes(b"old")

            with mock.patch.object(gate, "PACKAGE_RELEASE_DIR", package_root / "release"), \
                    mock.patch.object(gate, "PACKAGE_REHEARSAL_ROOT", package_root / "rehearsal"), \
                    mock.patch.object(gate, "_head_commit", return_value="0123456789abcdef0123"), \
                    mock.patch.object(gate, "_resolve_package_set", return_value=({}, "1.0.0-preview.3")):
                result, _, finish, output = self._rehearse(root, default_release_dir=True)

            self.assertEqual(result, 0, output)
            self.assertEqual(finish.call_args.kwargs["release_dir"], package_root / "rehearsal" / "1.0.0-preview.3")
            self.assertEqual(finish.call_args.kwargs["staging_dir"].parent, package_root / "staging")
            self.assertEqual(stale.read_bytes(), b"old")
            self.assertIn("Rehearsal output:", output)

    def test_rehearsal_directory_is_per_version(self):
        """Still holds INSIDE the directory: a new commit of the same version lands in the same
        directory and different content is rejected."""
        root = pathlib.Path("/x")

        self.assertEqual(gate.rehearsal_release_dir("1.0.0-preview.3", root), root / "1.0.0-preview.3")
        self.assertNotEqual(gate.rehearsal_release_dir("1.0.0-preview.3", root),
                            gate.rehearsal_release_dir("1.0.0-preview.2", root))

    def test_stale_first_release_flag_tries_no_pack(self):
        bc = self._breaking_changes_module()
        with tempfile.TemporaryDirectory() as directory:
            root = self._library_root(directory)

            with mock.patch.object(bc, "stale_first_release_flags", return_value=["Tracon.Voice"]):
                result, pack_calls, _, output = self._rehearse(root)

        self.assertEqual(result, 1)
        self.assertEqual(pack_calls, [])
        self.assertIn("remove TraconPackageFirstRelease: Tracon.Voice", output)

    @staticmethod
    def _write_valid_library_nupkg(staging_dir: pathlib.Path, project_id: str, version: str) -> None:
        """Enough of a real package to pass every metadata check that runs
        before the breaking-change gate, so the gate is what decides."""
        nuspec = (
            f'<package><metadata><id>{project_id}</id><license type="expression">MIT</license>'
            '<repository type="git" url="https://example.invalid" commit="abcdef1234" />'
            f"<releaseNotes>https://tracon.dev/changelog/{version}</releaseNotes></metadata></package>")
        with zipfile.ZipFile(staging_dir / f"{project_id}.{version}.nupkg", "w") as archive:
            for entry in ("icon.png", "README.md"):
                archive.writestr(entry, "x")
            archive.writestr("LICENSE.md", FAKE_LICENSE_TEXT)
            archive.writestr(f"{project_id}.nuspec", nuspec)
            archive.writestr(f"lib/net10.0/{project_id}.xml", "<doc />")
        (staging_dir / f"{project_id}.{version}.snupkg").write_bytes(b"")

    def _finish(self, root: pathlib.Path, gate_result: int):
        staging_dir = root / "staging"
        staging_dir.mkdir()
        release_dir = root / "release"
        self._write_valid_library_nupkg(staging_dir, "Tracon.Core", "1.0.0-preview.2.47")
        sys.path.insert(0, str(ROOT / "scripts"))
        samples = importlib.import_module("release_extension_samples")
        breaking_gate = gate.BreakingChangeGate(baseline="1.0.0-preview.2", report_dir=root / "reports")
        output = io.StringIO()
        with mock.patch.object(gate, "_check_breaking_changes", return_value=gate_result) as checked, \
                mock.patch.object(gate, "_npm_dry_run", return_value=0), \
                mock.patch.object(samples, "verify", return_value=0), \
                contextlib.redirect_stdout(output):
            result = gate._finish_release_rehearsal(
                root=root, release_dir=release_dir, staging_dir=staging_dir, project_ids=["Tracon.Core"],
                requested_version=None, commit="abcdef1234", breaking_gate=breaking_gate)
        checked.assert_called_once_with(root, breaking_gate, "1.0.0-preview.2.47")
        return result, release_dir, output.getvalue()

    def _finish_packages(self, root: pathlib.Path, packages: dict[str, tuple[str, dict[str, bytes]]]):
        """`_finish_release_rehearsal` over hand-made packages: id -> (nuspec
        dependency XML, extra root entries). The breaking gate is green."""
        staging_dir = root / "staging"
        staging_dir.mkdir()
        release_dir = root / "release"
        # A version that is not in tag form: the CHANGELOG gate is not the subject of these tests.
        version = "1.0.0-preview.2.47"
        for project_id, (dependencies, extra) in packages.items():
            project_dir = root / "src" / project_id
            project_dir.mkdir(parents=True, exist_ok=True)
            (project_dir / f"{project_id}.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk" />\n', encoding="utf-8")
            _write_src_build_props(root)
            self._write_valid_library_nupkg(staging_dir, project_id, version)
            nupkg = staging_dir / f"{project_id}.{version}.nupkg"
            with zipfile.ZipFile(nupkg) as archive:
                entries = {name: archive.read(name) for name in archive.namelist()}
            nuspec = entries[f"{project_id}.nuspec"].decode()
            entries[f"{project_id}.nuspec"] = nuspec.replace(
                "</metadata>", f"<dependencies>{dependencies}</dependencies></metadata>").encode()
            entries.update(extra)
            with zipfile.ZipFile(nupkg, "w") as archive:
                for name, data in entries.items():
                    archive.writestr(name, data)
        sys.path.insert(0, str(ROOT / "scripts"))
        samples = importlib.import_module("release_extension_samples")
        breaking_gate = gate.BreakingChangeGate(baseline="1.0.0-preview.2", report_dir=root / "reports")
        output = io.StringIO()
        with mock.patch.object(gate, "_check_breaking_changes", return_value=0), \
                mock.patch.object(gate, "_npm_dry_run", return_value=0), \
                mock.patch.object(samples, "verify", return_value=0), \
                contextlib.redirect_stdout(output):
            result = gate._finish_release_rehearsal(
                root=root, release_dir=release_dir, staging_dir=staging_dir, project_ids=sorted(packages),
                requested_version=None, commit="abcdef1234", breaking_gate=breaking_gate)
        return result, output.getvalue()

    HOSTING = '<dependency id="Microsoft.Agents.AI.Hosting" version="{0}" exclude="Build,Analyzers" />'

    def test_prerelease_third_party_dependency_with_an_open_lower_bound_turns_red(self):
        """`version="x"` means `>= x`; the published preview.2 restored without a warning
        against Hosting 1.22 and then failed at run time."""
        with tempfile.TemporaryDirectory() as directory:
            result, output = self._finish_packages(pathlib.Path(directory), {
                "Tracon.AspNetCore": (self.HOSTING.format("1.20.0-preview.260831.1"), {})})

        self.assertEqual(result, 1, output)
        self.assertIn("is not an exact range: Microsoft.Agents.AI.Hosting 1.20.0-preview.260831.1", output)

    def test_prerelease_third_party_dependency_with_an_exact_range_passes(self):
        with tempfile.TemporaryDirectory() as directory:
            result, output = self._finish_packages(pathlib.Path(directory), {
                "Tracon.AspNetCore": (
                    self.HOSTING.format("[1.20.0-preview.260831.1]")
                    + self.HOSTING.replace("Hosting", "Hosting.A2A").format(
                        "[1.20.0-preview.260831.1, 1.20.0-preview.260831.1]"), {})})

        self.assertEqual(result, 0, output)

    def test_prerelease_range_with_two_different_bounds_is_not_exact(self):
        self.assertIsNone(gate.EXACT_RANGE_PATTERN.fullmatch("[1.0.0-preview.1, 1.0.0-preview.2]"))
        self.assertIsNone(gate.EXACT_RANGE_PATTERN.fullmatch("[1.0.0-preview.1, )"))
        self.assertIsNotNone(gate.EXACT_RANGE_PATTERN.fullmatch("[1.0.0-preview.1]"))

    def _ui_notice(self, root: pathlib.Path, text: bytes) -> None:
        source = root / gate.THIRD_PARTY_NOTICE_PACKAGES["Tracon.UI"]
        source.parent.mkdir(parents=True, exist_ok=True)
        source.write_bytes(text)

    def test_ui_package_without_the_license_notice_turns_red(self):
        """The embedded React/TanStack is packed, and the MIT notice travels with the copy."""
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._ui_notice(root, b"react\n")
            result, output = self._finish_packages(root, {"Tracon.UI": ("", {})})

        self.assertEqual(result, 1, output)
        self.assertIn("THIRD-PARTY-NOTICES.txt is not at the package root", output)

    def test_ui_notice_that_differs_from_the_source_turns_red(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._ui_notice(root, b"react\n")
            result, output = self._finish_packages(
                root, {"Tracon.UI": ("", {"THIRD-PARTY-NOTICES.txt": b"old\n"})})

        self.assertEqual(result, 1, output)
        self.assertIn("differs from", output)

    def test_ui_notice_equal_to_the_source_passes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._ui_notice(root, b"react\n")
            result, output = self._finish_packages(
                root, {"Tracon.UI": ("", {"THIRD-PARTY-NOTICES.txt": b"react\n"})})

        self.assertEqual(result, 0, output)

    def _cli_notice(self, root: pathlib.Path, text: bytes) -> None:
        source = root / gate.THIRD_PARTY_NOTICE_PACKAGES["Tracon.Cli"]
        source.parent.mkdir(parents=True, exist_ok=True)
        source.write_bytes(text)

    def test_cli_package_without_the_notice_of_the_packages_it_bundles_turns_red(self):
        """A global tool ships its whole publish output; the packages in it travel without their licences."""
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._cli_notice(root, b"notice\n")
            result, output = self._finish_packages(root, {"Tracon.Cli": ("", {})})

        self.assertEqual(result, 1, output)
        self.assertIn("THIRD-PARTY-NOTICES.txt is not at the package root", output)

    def test_cli_notice_that_no_longer_matches_the_packages_the_tool_ships_turns_red(self):
        """The packed bytes equal the source, but the source is stale against the tool's dependency manifest."""
        sys.path.insert(0, str(ROOT / "scripts"))
        notices = importlib.import_module("third_party_notices")
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._cli_notice(root, b"notice\n")
            with mock.patch.object(notices, "drift_error", return_value="the notice does not match the packages the tool ships"):
                result, output = self._finish_packages(
                    root, {"Tracon.Cli": ("", {"THIRD-PARTY-NOTICES.txt": b"notice\n"})})

        self.assertEqual(result, 1, output)
        self.assertIn("does not match the packages the tool ships", output)

    def test_cli_notice_that_matches_the_packages_the_tool_ships_passes(self):
        sys.path.insert(0, str(ROOT / "scripts"))
        notices = importlib.import_module("third_party_notices")
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._cli_notice(root, b"notice\n")
            with mock.patch.object(notices, "drift_error", return_value=None) as checked:
                result, output = self._finish_packages(
                    root, {"Tracon.Cli": ("", {"THIRD-PARTY-NOTICES.txt": b"notice\n"})})

        self.assertEqual(result, 0, output)
        checked.assert_called_once()

    def test_the_fake_repository_holds_the_exact_licence_bytes_a_fake_package_carries(self):
        """One clear failure where a line-ending translation would otherwise fail every rehearsal test at once."""
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            _write_src_build_props(root)

            self.assertEqual((root / "LICENSE.md").read_bytes(), FAKE_LICENSE_TEXT.encode("utf-8"))

    def _licence_case(self, extra: dict[str, bytes]):
        with tempfile.TemporaryDirectory() as directory:
            return self._finish_packages(pathlib.Path(directory), {"Tracon.Core": ("", extra)})

    @staticmethod
    def _nuspec(licence: str) -> dict[str, bytes]:
        return {"Tracon.Core.nuspec": (
            f"<package><metadata><id>Tracon.Core</id>{licence}"
            '<repository type="git" url="https://example.invalid" commit="abcdef1234" />'
            "<releaseNotes>https://tracon.dev/changelog/1.0.0-preview.2.47</releaseNotes>"
            "<dependencies></dependencies></metadata></package>").encode()}

    def test_licence_control_passes(self):
        """Control for the four cases below: the same package with nothing changed is green."""
        result, output = self._licence_case({})
        self.assertEqual(result, 0, output)

    def test_a_package_without_the_mit_expression_turns_red(self):
        result, output = self._licence_case(self._nuspec('<license type="file">LICENSE.md</license>'))
        self.assertEqual(result, 1, output)
        self.assertIn('does not carry \'<license type="expression">MIT</license>\'', output)
        self.assertIn("declares a license file", output)

    def test_a_package_that_asks_for_licence_acceptance_turns_red(self):
        result, output = self._licence_case(self._nuspec(
            '<license type="expression">MIT</license><requireLicenseAcceptance>true</requireLicenseAcceptance>'))
        self.assertEqual(result, 1, output)
        self.assertIn("must not ask for requireLicenseAcceptance", output)

    def test_a_packed_licence_that_differs_from_the_root_file_turns_red(self):
        result, output = self._licence_case({"LICENSE.md": b"PolyForm Small Business License 1.0.0\n"})
        self.assertEqual(result, 1, output)
        self.assertIn("LICENSE.md in the package differs", output)

    def test_a_package_that_packs_the_retired_licence_file_turns_red(self):
        result, output = self._licence_case({"LICENSE-MIT.md": FAKE_LICENSE_TEXT.encode()})
        self.assertEqual(result, 1, output)
        self.assertIn("the retired license file is packed", output)

    def test_nothing_is_promoted_while_the_breaking_gate_is_red(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._write_csproj(root, "Tracon.Core")

            result, release_dir, output = self._finish(root, gate_result=1)

            self.assertEqual(result, 1, output)
            self.assertFalse(release_dir.exists())

    def test_packages_are_promoted_when_the_breaking_gate_is_green(self):
        """Control: the fake package passes every check before the gate - the red result
        above comes from the gate, not from the metadata check."""
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self._write_csproj(root, "Tracon.Core")

            result, release_dir, output = self._finish(root, gate_result=0)

            self.assertEqual(result, 0, output)
            self.assertTrue((release_dir / "Tracon.Core.1.0.0-preview.2.47.nupkg").exists())

    def test_gate_is_red_when_the_version_equals_the_baseline(self):
        breaking_gate = gate.BreakingChangeGate(baseline="1.0.0-preview.2", report_dir=pathlib.Path("/missing"))
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            result = gate._check_breaking_changes(ROOT, breaking_gate, "1.0.0-preview.2")

        self.assertEqual(result, 1)
        self.assertIn("is not above the baseline (v1.0.0-preview.2)", output.getvalue())

    def test_gate_hands_the_repository_to_the_surface_readers(self):
        """The PublicAPI, `required` and contract readers need the repo whose tag is the baseline."""
        breaking_gate = gate.BreakingChangeGate(baseline="1.0.0-preview.2", report_dir=pathlib.Path("/missing"))
        sys.path.insert(0, str(ROOT / "scripts"))
        import breaking_changes

        import contract_breaks

        with mock.patch.object(breaking_changes, "check", return_value=0) as checked, \
                mock.patch.object(contract_breaks, "check", return_value=0):
            result = gate._check_breaking_changes(ROOT, breaking_gate, "1.0.0-preview.3")

        self.assertEqual(result, 0)
        self.assertEqual(checked.call_args.kwargs["repo"], ROOT)
        self.assertEqual(checked.call_args.kwargs["version"], "1.0.0-preview.3")

    def test_gate_reads_the_contract_surfaces_after_the_apicompat_gate(self):
        """The non-.NET surfaces are read after ApiCompat, with the same baseline, version and repo."""
        breaking_gate = gate.BreakingChangeGate(baseline="1.0.0-preview.2", report_dir=pathlib.Path("/missing"))
        sys.path.insert(0, str(ROOT / "scripts"))
        import breaking_changes
        import contract_breaks

        order: list[str] = []
        with mock.patch.object(breaking_changes, "check", side_effect=lambda **_: order.append("apicompat") or 0), \
                mock.patch.object(contract_breaks, "check", side_effect=lambda **_: order.append("contract") or 0) as surfaces:
            result = gate._check_breaking_changes(ROOT, breaking_gate, "1.0.0-preview.3")

        self.assertEqual(result, 0)
        self.assertEqual(order, ["apicompat", "contract"])
        self.assertEqual(surfaces.call_args.kwargs["repo"], ROOT)
        self.assertEqual(surfaces.call_args.kwargs["baseline"], "1.0.0-preview.2")
        self.assertEqual(surfaces.call_args.kwargs["version"], "1.0.0-preview.3")

    def test_apicompat_red_does_not_run_the_contract_reader(self):
        breaking_gate = gate.BreakingChangeGate(baseline="1.0.0-preview.2", report_dir=pathlib.Path("/missing"))
        sys.path.insert(0, str(ROOT / "scripts"))
        import breaking_changes
        import contract_breaks

        with mock.patch.object(breaking_changes, "check", return_value=1), \
                mock.patch.object(contract_breaks, "check", return_value=0) as surfaces:
            result = gate._check_breaking_changes(ROOT, breaking_gate, "1.0.0-preview.3")

        self.assertEqual(result, 1)
        surfaces.assert_not_called()

    def test_contract_reader_red_turns_the_rehearsal_red(self):
        breaking_gate = gate.BreakingChangeGate(baseline="1.0.0-preview.2", report_dir=pathlib.Path("/missing"))
        sys.path.insert(0, str(ROOT / "scripts"))
        import breaking_changes
        import contract_breaks

        with mock.patch.object(breaking_changes, "check", return_value=0), \
                mock.patch.object(contract_breaks, "check", return_value=1):
            result = gate._check_breaking_changes(ROOT, breaking_gate, "1.0.0-preview.3")

        self.assertEqual(result, 1)


if __name__ == "__main__":
    unittest.main()
