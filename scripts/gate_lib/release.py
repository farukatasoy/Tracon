"""Release commands: `release-version`, `publish-guard`, `verify-published`, the release rehearsal and `pack` for CI."""
from __future__ import annotations

import dataclasses
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import time
import zipfile
from collections.abc import Callable, Iterable, Mapping

from .constants import (
    EXACT_RANGE_PATTERN,
    GENERATED_THIRD_PARTY_NOTICE_PACKAGES,
    NPM_CLIENT_PACKAGE_DIR,
    PACKAGE_FILE_SUFFIXES,
    PACKAGE_MANIFEST_NAME,
    PACKAGE_REHEARSAL_ROOT,
    PACKAGE_RELEASE_DIR,
    PACKAGE_REPORT_DIR_NAME,
    PRERELEASE_DEPENDENCY_PATTERN,
    PRERELEASE_MAF_EXEMPT_PACKAGE,
    RELEASE_NOTES_PATTERN,
    RELEASE_VERSION_PATTERN,
    REPOSITORY_COMMIT_PATTERN,
    ROOT,
    THIRD_PARTY_NOTICE_PACKAGES,
)
from .packages import (
    LICENSE_EXPRESSION,
    PackageFileError,
    RETIRED_LICENSE_FILE,
    _dirty_tree_rejected,
    _entry_names,
    _head_commit,
    _library_ids,
    _license_file_error,
    _load_manifest,
    _nupkg_version,
    _package_file_names,
    _package_manifest_entries,
    _package_profile,
    _promote_staged_packages,
    _read_nuspec,
    _resolve_package_set,
    _sha256,
    _target_frameworks,
    _third_party_notice_error,
    _write_manifest,
    dependency_floor_errors,
    pack_command,
    packable_project_ids,
    verify_package_directory,
)
from .scan import (
    scan,
)


PUBLISH_REF = "refs/heads/main"
"""The only ref the publish jobs run from. A run asked to publish from another one would finish the whole build
and test run and then skip the publish without a word."""


def release_version_line(
        version: str, *, publish: bool, ref: str | None = None) -> tuple[str | None, str | None]:
    """The `$GITHUB_ENV` line that stamps a manually triggered run with its release version: `(line, error)`.

    An empty `version` is an ordinary run and needs no stamp, unless the run was asked to publish: a publishing
    run without a version has nothing to publish. A publishing run must also start from `PUBLISH_REF`; a caller
    that gives no `ref` (a local run) is not checked. The shape is the one `release --dry-run` enforces
    (`RELEASE_VERSION_PATTERN`), so the stamp and the rehearsal cannot disagree about what a release version is."""
    if publish and ref and ref != PUBLISH_REF:
        return None, (f"a run that publishes must start from main, and this one starts from '{ref}': "
                      "the publish jobs only run there, so the whole run would end without a publish")
    if not version:
        if publish:
            return None, "a run that publishes needs a release version, and the version input is empty"
        return None, None
    if not RELEASE_VERSION_PATTERN.fullmatch(version):
        return None, f"'{version}' is not a release version (expected 1.0.0-preview.N, no spaces)"
    return f"MinVerVersionOverride={version}", None


def stamp_release_version(
        version: str, publish: str, env_file: pathlib.Path | None, ref: str | None = None) -> int:
    """`gate.py release-version`: validate the version input of a manual run and stamp the job's environment with it.

    MinVer reads `MinVerVersionOverride`, so every step after this one builds and packs that version. The value is
    validated before it is written: nothing but a release version reaches `$GITHUB_ENV`."""
    line, error = release_version_line(version, publish=publish.strip().lower() == "true", ref=ref)
    if error:
        print(f"❌ {error}")
        return 1
    if line is None:
        print("ℹ️ No release version was given: this is an ordinary run, the version is whatever MinVer computes.")
        return 0
    if env_file is not None:
        with env_file.open("a", encoding="utf-8", newline="\n") as stream:
            stream.write(line + "\n")
    print(f"✅ This run builds and packs version {version} ({line.split('=')[0]})")
    return 0


def _manifest_release(directory: pathlib.Path) -> tuple[str, str, list[str]] | None:
    """`(version, commit, package ids)` of a package directory's manifest, or `None` after printing why not."""
    manifest, error = _load_manifest(directory)
    if error:
        print(f"❌ {error}")
        return None
    entries = manifest.get("packages") if isinstance(manifest, dict) else None
    version = manifest.get("version") if isinstance(manifest, dict) else None
    commit = manifest.get("commit") if isinstance(manifest, dict) else None
    ids = [entry.get("id") for entry in entries if isinstance(entry, dict)] if isinstance(entries, list) else []
    if not (isinstance(version, str) and isinstance(commit, str) and ids and all(isinstance(i, str) for i in ids)):
        print(f"❌ {PACKAGE_MANIFEST_NAME} does not name a version, a commit and the packages")
        return None
    return version, commit, ids


def publish_guard(
    directory: pathlib.Path,
    *,
    fetcher: Callable[[str], tuple[int | None, str]] | None = None,
) -> int:
    """`gate.py publish-guard`: may these packages go to nuget.org, given what the version already has there?

    nuget.org has no way back. A second run of the same version builds new bytes, and `--skip-duplicate` would
    quietly mix two builds under one version. So: no package of the version there yet, or only packages of THIS
    commit (the failed job of the same run, run again), lets the push go on. A package of another commit stops it,
    and so does nuget.org not answering: a push that cannot be checked is not made."""
    sys.path.insert(0, str(ROOT / "scripts"))
    import remote_state

    release = _manifest_release(directory)
    if release is None:
        return 1
    version, commit, ids = release

    state = remote_state.release_commits(ids, version, fetcher=fetcher or remote_state.fetch)
    if state.unreachable:
        print(f"❌ nuget.org could not say whether version {version} is already there "
              f"({len(state.unreachable)}/{len(ids)} packages could not be read): {', '.join(state.unreachable)}")
        print("   Nothing is pushed blind. Run the job again when nuget.org answers.")
        return 1

    foreign = state.foreign(commit)
    if foreign:
        print(f"❌ Version {version} is already on nuget.org from another build: this run packed commit {commit}, but")
        for package, named in sorted(foreign.items()):
            print(f"  {package} names {named or '(no commit)'}")
        print("   A new build is new bytes and the version is taken. The release is half done: cut the next number.")
        return 1

    if not state.commits:
        print(f"✅ Version {version}: none of the {len(ids)} packages is on nuget.org yet; the push may go on.")
    else:
        print(f"✅ Version {version}: {len(state.commits)} of {len(ids)} packages are already on nuget.org from this "
              "commit (a job run again); the push skips them.")
    return 0


def verify_published(
    version: str,
    commit: str,
    *,
    root: pathlib.Path = ROOT,
    fetcher: Callable[[str], tuple[int | None, str]] | None = None,
) -> int:
    """`gate.py verify-published`: is every package of `version` on nuget.org, and does each one name `commit`?

    The release page is opened only after this: it must describe packages that exist and were built from the
    commit the tag points at."""
    sys.path.insert(0, str(ROOT / "scripts"))
    import remote_state

    ids = packable_project_ids(root)
    state = remote_state.release_commits(ids, version, fetcher=fetcher or remote_state.fetch)
    problems: list[str] = []
    if state.unreachable:
        problems.append(f"nuget.org could not be read for {', '.join(state.unreachable)}")
    if state.absent:
        problems.append(f"not on nuget.org: {', '.join(state.absent)}")
    problems.extend(f"{package} names {named or '(no commit)'}, not {commit}"
                    for package, named in sorted(state.foreign(commit).items()))
    if problems:
        print(f"❌ Version {version} is not published from commit {commit}:")
        for problem in problems:
            print(f"  {problem}")
        return 1
    print(f"✅ Version {version}: all {len(ids)} packages are on nuget.org and name commit {commit}")
    return 0


@dataclasses.dataclass(frozen=True)
class PackedRelease:
    """What the pack stage hands the artifact stage."""

    baseline: str
    library_ids: tuple[str, ...]
    baseline_ids: tuple[str, ...]


def _pack_release(
    root: pathlib.Path,
    output_dir: pathlib.Path,
    report_dir: pathlib.Path,
    *,
    no_build: bool,
    requested_version: str | None,
) -> PackedRelease | int:
    """The pack stage: every check that needs `obj/`, the pack start time or
    the temporary baseline cache runs HERE, next to the pack.

    Returns an exit code on failure. The artifact stage
    (`_finish_release_rehearsal`) never repeats these - in `release-dryrun`
    there is no `obj/` to read."""
    sys.path.insert(0, str(ROOT / "scripts"))
    import breaking_changes

    # Baseline: the last published `v*` version. It is resolved BEFORE the pack,
    # because the pack needs the baseline path. Without git the cleanliness check is
    # skipped with a warning (the MSBuild gate is the second line); the baseline has no
    # second line, so there is no silent skip here.
    try:
        baseline = breaking_changes.resolve_baseline(root)
    except breaking_changes.BaselineError as exception:
        print(f"❌ The baseline could not be resolved: {exception}")
        return 1
    print(f"Baseline: v{baseline} (git describe)")

    stale_flags = breaking_changes.stale_first_release_flags(root, f"{breaking_changes.TAG_PREFIX}{baseline}")
    if stale_flags:
        print(f"❌ The first-release flag is stale - the package already existed at tag v{baseline}; "
              f"remove TraconPackageFirstRelease: {', '.join(stale_flags)}")
        return 1

    library_ids = _library_ids(root, packable_project_ids(root))
    baseline_ids = breaking_changes.baseline_package_ids(root, library_ids)
    # The baseline cache lives OUTSIDE the repo: the developer's cache is never read.
    baseline_work = pathlib.Path(tempfile.mkdtemp(prefix="tracon-baseline-"))
    try:
        try:
            baseline_cache = breaking_changes.restore_baselines(baseline_ids, baseline, baseline_work)
        except breaking_changes.RestoreError as exception:
            print(f"❌ The baseline restore failed: {exception}")
            return 1
        source_violations = breaking_changes.baseline_source_violations(baseline_ids, baseline, baseline_cache)
        if source_violations:
            print("❌ The baseline package did not come from nuget.org:")
            for violation in source_violations:
                print(f"  {violation}")
            return 1
        print(f"Baseline packages from the isolated cache (source api.nuget.org): {len(baseline_ids)}")

        environment = os.environ.copy()
        environment["MSBUILDDISABLENODEREUSE"] = "1"
        if requested_version:
            environment["MinVerVersionOverride"] = requested_version

        command = pack_command(
            output_dir, breaking_changes.pack_properties(baseline_cache, baseline, report_dir), no_build=no_build)
        print(f"$ {command.display}" + (f"  (MinVerVersionOverride={requested_version})" if requested_version else ""), flush=True)
        pack_started = time.time()
        pack_result = subprocess.run(list(command.args), cwd=root, env=environment, check=False)
        if pack_result.returncode:
            print(f"❌ 'dotnet pack' exited with {pack_result.returncode}")
            return pack_result.returncode
    finally:
        shutil.rmtree(baseline_work, ignore_errors=True)

    # The evidence is computed in the process that runs the pack: the semaphore sits in this
    # machine's artifacts/obj/. It is NOT moved to the artifact stage -
    # `release-dryrun` has no obj/; the result goes into the `pack` manifest.
    not_run = breaking_changes.validation_not_run(root, library_ids, pack_started)
    if not_run:
        print("❌ The package validation did not run in this pack:")
        for line in not_run:
            print(f"  {line}")
        return 1
    return PackedRelease(baseline=baseline, library_ids=tuple(library_ids), baseline_ids=tuple(baseline_ids))


def rehearsal_release_dir(version: str, rehearsal_root: pathlib.Path | None = None) -> pathlib.Path:
    """`release --dry-run` pack-mode output: one directory per version.

    Never `release/`: that is the development feed every `dotnet pack`, the
    closing gate and the package tests write into, so a rehearsal promoted
    there met every older version and its sample gate failed after minutes of
    packing. Nothing is deleted; a directory of its own leaves nothing to
    delete. Inside it the same rule still holds: an `<id, version>` pair names one
    artifact, so a NEW commit rehearsed under the same version is refused and
    the existing file stays; the same commit twice is a no-op."""
    return (rehearsal_root or PACKAGE_REHEARSAL_ROOT) / version


def release_rehearsal(
    requested_version: str | None,
    *,
    root: pathlib.Path = ROOT,
    release_dir: pathlib.Path | None = None,
) -> int:
    project_ids = packable_project_ids(root)

    # Early rejection: the working tree is checked BEFORE a `dotnet pack` that
    # takes minutes starts. The MSBuild gate (TraconValidateCleanWorkingTree) would
    # give the same result anyway; this step only brings the feedback forward.
    # It is unconditional - a release rehearsal proves nothing on a dirty tree,
    # so there is NO override here that corresponds to TraconAllowDirtyPack.
    # If git cannot be found (a source tarball, git not on PATH) the gate is
    # SKIPPED - `dotnet pack` tries the same check again through its own MSBuild gate;
    # this is the second line of defense, not the only one.
    if _dirty_tree_rejected(require_git=False):
        return 1
    # The tag run runs the same scan and a published tag cannot be taken back.
    # Everything the scan would fail on (a drifted version tag included) shows up
    # here before the tag exists; the pack that takes minutes is not started.
    if scan(root) != 0:
        return 1
    commit = _head_commit()

    # The result of an earlier green run must not mislead if this run ends red.
    sys.path.insert(0, str(ROOT / "scripts"))
    import breaking_changes

    (root / breaking_changes.RESULT_FILE).unlink(missing_ok=True)

    # The staging directory is unique per run (parallel runs are not
    # supported, but this at least keeps two of them from overwriting EACH OTHER's output).
    # `artifacts/` is in .gitignore - if staging lives there it does not dirty the next
    # run's own "early rejection" check. The report directory is per run for the same
    # reason; also, an output file that disappears makes the SDK re-run its incremental
    # validation target (measured).
    package_root = release_dir.parent if release_dir else PACKAGE_RELEASE_DIR.parent
    staging_root = package_root / "staging"
    staging_root.mkdir(parents=True, exist_ok=True)
    staging_dir = pathlib.Path(tempfile.mkdtemp(prefix="run-", dir=staging_root))
    report_root = package_root / PACKAGE_REPORT_DIR_NAME
    report_root.mkdir(parents=True, exist_ok=True)
    report_dir = pathlib.Path(tempfile.mkdtemp(prefix="run-", dir=report_root))

    try:
        packed = _pack_release(root, staging_dir, report_dir, no_build=False, requested_version=requested_version)
        if isinstance(packed, int):
            return packed

        if release_dir is None:
            package_set = _resolve_package_set(staging_dir, project_ids, requested_version)
            if package_set is None:
                return 1
            release_dir = rehearsal_release_dir(package_set[1])
            print(f"📦 Rehearsal output: {release_dir.relative_to(root) if release_dir.is_relative_to(root) else release_dir}")

        return _finish_release_rehearsal(
            root=root,
            release_dir=release_dir,
            staging_dir=staging_dir,
            project_ids=project_ids,
            requested_version=requested_version,
            commit=commit,
            breaking_gate=BreakingChangeGate(baseline=packed.baseline, report_dir=report_dir),
        )
    finally:
        shutil.rmtree(staging_dir, ignore_errors=True)
        shutil.rmtree(report_dir, ignore_errors=True)


def pack_for_ci(output_dir: pathlib.Path, *, root: pathlib.Path = ROOT) -> int:
    """`gate.py pack` - packs the build the caller already tested.

    `output_dir` must be missing or empty: an interrupted run leaves a
    manifest-less directory that the next run REFUSES instead of deleting
    (a partial set must never be mistaken for a verified one). The manifest
    is written last and records, besides every package's raw SH, the
    baseline and one api-compat record per library package with a baseline -
    the pack-time proof `release --package-directory` cannot recompute."""
    if output_dir.exists() and (not output_dir.is_dir() or any(output_dir.iterdir())):
        print(f"❌ The output directory is not empty: {output_dir} - nothing was deleted; give an empty or new directory")
        return 1
    if _dirty_tree_rejected(require_git=True):
        return 1
    commit = _head_commit()
    project_ids = packable_project_ids(root)

    output_dir.mkdir(parents=True, exist_ok=True)
    report_dir = output_dir / PACKAGE_REPORT_DIR_NAME
    report_dir.mkdir()
    packed = _pack_release(root, output_dir, report_dir, no_build=True, requested_version=None)
    if isinstance(packed, int):
        return packed

    package_set = _resolve_package_set(output_dir, project_ids, None)
    if package_set is None:
        return 1
    resolved, version = package_set

    api_compat: list[dict[str, object]] = []
    for project_id in sorted(packed.baseline_ids):
        report = report_dir / f"{project_id}.xml"
        # For a package with no difference the SDK does NOT write a report. "No report" is a
        # legitimate value; the semaphore proved that the validation ran (above).
        api_compat.append({
            "id": project_id,
            "report": report.relative_to(output_dir).as_posix() if report.exists() else None,
            "sha256": _sha256(report) if report.exists() else None,
            "validationRan": True,
        })

    manifest_path = _write_manifest(
        output_dir,
        version=version,
        commit=commit,
        baseline=packed.baseline,
        packages=_package_manifest_entries(output_dir, _package_file_names(resolved)),
        api_compat=api_compat,
    )
    reports = sum(1 for record in api_compat if record["report"])
    print(f"📄 {manifest_path} written: {len(resolved)} packages, version '{version}', "
          f"{len(api_compat)} api-compat records ({reports} reports)")
    return 0


def _report_record_problems(manifest: Mapping[str, object], expected_ids: Iterable[str]) -> list[str]:
    """Every expected library package carries a record that says validation
    ran. The expected set comes from the rehearsal's OWN checkout, never from
    the manifest: an empty `api-compat/` is not "no breaking change"."""
    records = {
        record.get("id"): record
        for record in manifest.get("apiCompat", []) or []
        if isinstance(record, dict)
    }
    problems = []
    expected = sorted(expected_ids)
    for project_id in expected:
        record = records.get(project_id)
        if record is None:
            problems.append(f"report missing: {project_id}")
        elif record.get("validationRan") is not True:
            problems.append(f"report missing: {project_id} (no record that validation ran)")
    for project_id in sorted(set(records) - set(expected), key=str):
        problems.append(f"unexpected api-compat record: {project_id}")
    return problems


def rehearse_package_directory(
    package_dir: pathlib.Path,
    requested_version: str | None,
    *,
    root: pathlib.Path = ROOT,
    release_dir: pathlib.Path | None = None,
) -> int:
    """`gate.py release --dry-run --package-directory` - rehearses packages it did NOT
    produce. `dotnet pack` never runs; `package_dir` is never modified."""
    release_dir = release_dir or PACKAGE_RELEASE_DIR
    if _dirty_tree_rejected(require_git=True):
        return 1
    commit = _head_commit()

    if verify_package_directory(package_dir):
        return 1
    manifest, _ = _load_manifest(package_dir)
    assert isinstance(manifest, dict)  # package_directory_problems proved it

    if manifest.get("commit") != commit:
        print(f"❌ The packages come from another commit: manifest '{manifest.get('commit')}', HEAD '{commit}'")
        return 1

    sys.path.insert(0, str(ROOT / "scripts"))
    import breaking_changes

    try:
        baseline = breaking_changes.resolve_baseline(root)
    except breaking_changes.BaselineError as exception:
        print(f"❌ The baseline could not be resolved: {exception}")
        return 1
    print(f"Baseline: v{baseline} (git describe)")
    if manifest.get("baseline") != baseline:
        print(f"❌ The packages were validated against another baseline: manifest 'v{manifest.get('baseline')}', this checkout 'v{baseline}'")
        return 1

    project_ids = packable_project_ids(root)
    problems = _report_record_problems(
        manifest, breaking_changes.baseline_package_ids(root, _library_ids(root, project_ids)))
    if problems:
        print("❌ The proof of the breaking-change report is missing:")
        for problem in problems:
            print(f"  {problem}")
        return 1

    # Reject if `release_dir` holds packages outside the input. It is said before the
    # copy starts; no file is deleted.
    input_files = {entry["file"] for entry in manifest["packages"]} | {
        entry["symbolsFile"] for entry in manifest["packages"] if entry.get("symbolsFile")}
    foreign = sorted(
        path.name for path in release_dir.glob("*")
        if path.suffix in PACKAGE_FILE_SUFFIXES and path.name not in input_files
    ) if release_dir.is_dir() else []
    if foreign:
        print(f"❌ {release_dir} holds packages outside the input ({len(foreign)}): {', '.join(foreign[:5])}"
              + (" …" if len(foreign) > 5 else ""))
        print(f"   Old local versions are not cleaned up; if you need to: rm -rf {release_dir}")
        return 1

    (root / breaking_changes.RESULT_FILE).unlink(missing_ok=True)
    return _finish_release_rehearsal(
        root=root,
        release_dir=release_dir,
        staging_dir=package_dir,
        project_ids=project_ids,
        requested_version=requested_version,
        commit=commit,
        breaking_gate=BreakingChangeGate(baseline=baseline, report_dir=package_dir / PACKAGE_REPORT_DIR_NAME),
        input_manifest=manifest,
    )


@dataclasses.dataclass(frozen=True)
class BreakingChangeGate:
    """What the breaking-change gate needs from the pack it follows.

    Only artifact-time input: the pack-time proof (semaphore) was checked by
    `_pack_release` and never travels here."""

    baseline: str
    report_dir: pathlib.Path


def _check_breaking_changes(root: pathlib.Path, gate: BreakingChangeGate, resolved_version: str) -> int:
    sys.path.insert(0, str(ROOT / "scripts"))
    import breaking_changes

    if not breaking_changes.version_is_above_baseline(resolved_version, gate.baseline):
        print(f"❌ The resolved version '{resolved_version}' is not above the baseline (v{gate.baseline}); "
              "comparing a version with itself would give a silent 'no breaking changes'")
        return 1

    result = breaking_changes.check(
        report_dir=gate.report_dir,
        baseline=gate.baseline,
        version=resolved_version,
        changelog=root / "CHANGELOG.md",
        result_path=root / breaking_changes.RESULT_FILE,
        repo=root,
    )
    if result:
        return result

    # ApiCompat reads .NET assemblies; the comparison with the last release for HTTP, SSE,
    # telemetry, configuration, error codes and the CLI is a separate reader and runs AFTER
    # ApiCompat (the release-line statement is printed twice; the second belongs to these surfaces).
    import contract_breaks

    return contract_breaks.check(
        repo=root,
        baseline=gate.baseline,
        version=resolved_version,
        changelog=root / "CHANGELOG.md",
    )


_MANIFEST_COMPARED_FIELDS = ("version", "commit", "dirty", "baseline", "packages")


def _release_cut_error(changelog_path: pathlib.Path, version: str, baseline: str) -> str | None:
    """Why `CHANGELOG.md` does not back a release of `version` that is about to be published, or `None`.

    A release is cut before it is published: its section carries a date, and it is the one cut waiting for its tag.
    The given version, the changelog and the packages must name the same release; the packages are compared
    with the version by the caller."""
    sys.path.insert(0, str(ROOT / "scripts"))
    import breaking_changes
    import changelog as changelog_module

    if version not in changelog_module.released_versions(changelog_path.read_text(encoding="utf-8")):
        return (f"CHANGELOG.md has no dated '## [{version}] - <date>' section: cut the release first, "
                "because the tag is placed on the commit these packages were built from")
    cut = breaking_changes.pending_cut(changelog_path, baseline)
    if cut is not None and cut != version:
        return f"The cut waiting for its tag is '{cut}', not '{version}': the version input and CHANGELOG.md disagree"
    return None


def _finish_release_rehearsal(
    *,
    root: pathlib.Path,
    release_dir: pathlib.Path,
    staging_dir: pathlib.Path,
    project_ids: list[str],
    requested_version: str | None,
    commit: str,
    breaking_gate: BreakingChangeGate,
    input_manifest: Mapping[str, object] | None = None,
) -> int:
    """The artifact stage, shared by both rehearsal modes. It reads only the
    package directory, git and `CHANGELOG.md`.

    `input_manifest` marks the package-directory mode: `staging_dir` is the
    verified input, so files are COPIED (never moved) and the manifest written
    to `release_dir` must equal the input's field by field."""
    try:
        return _finish_release_rehearsal_unchecked(
            root=root, release_dir=release_dir, staging_dir=staging_dir, project_ids=project_ids,
            requested_version=requested_version, commit=commit, breaking_gate=breaking_gate,
            input_manifest=input_manifest)
    except PackageFileError as exception:
        print(f"❌ {exception}")
        return 1


def _finish_release_rehearsal_unchecked(
    *,
    root: pathlib.Path,
    release_dir: pathlib.Path,
    staging_dir: pathlib.Path,
    project_ids: list[str],
    requested_version: str | None,
    commit: str,
    breaking_gate: BreakingChangeGate,
    input_manifest: Mapping[str, object] | None,
) -> int:
    package_set = _resolve_package_set(staging_dir, project_ids, requested_version)
    if package_set is None:
        return 1
    resolved, resolved_version = package_set
    versions = {project_id: _nupkg_version(project_id, nupkg) for project_id, nupkg in resolved.items()}

    if not RELEASE_VERSION_PATTERN.fullmatch(resolved_version):
        print(
            f"⚠️ The version does not match the '1.0.0-preview.N' pattern: '{resolved_version}' "
            "(expected in an untagged run; not an error unless --package-version forced it)"
        )
    else:
        # Enforced only in a run that resolves to a REAL version shape - either a local
        # rehearsal by a person with `--package-version`, or a real `v*` tag. Every
        # routine CI run without a tag takes the branch above and never sees this gate.
        sys.path.insert(0, str(ROOT / "scripts"))
        import changelog

        changelog_path = root / "CHANGELOG.md"
        if not changelog_path.exists():
            print("❌ CHANGELOG.md not found")
            return 1
        # The version section is written at TAG time: the `## [Unreleased]` heading is
        # turned into the version and the ship date. Until then the notes of the next
        # version sit under Unreleased, so the rehearsal reads them from there. What the
        # gate protects is not "is there a section" but that NO VERSION SHIPS WITHOUT NOTES.
        _, notes_heading = changelog.read_release_notes(changelog_path, resolved_version)
        if notes_heading is None:
            print(
                f"❌ CHANGELOG.md has neither a '## [{resolved_version}]' nor a "
                "'## [Unreleased]' section; both are missing or empty"
            )
            return 1
        if notes_heading == changelog.UNRELEASED:
            print(
                f"ℹ️ The release notes were read from the '## [Unreleased]' section; "
                f"when 'v{resolved_version}' is cut, this heading is renamed "
                f"to '## [{resolved_version}] - <date>' "
                "(release notes rule)"
            )
        # Packages that are about to be published (a given version over a package directory) must have been
        # cut: the tag that follows the publish is placed on a commit whose CHANGELOG carries the dated section.
        if input_manifest is not None and requested_version:
            cut_error = _release_cut_error(changelog_path, requested_version, breaking_gate.baseline)
            if cut_error:
                print(f"❌ {cut_error}")
                return 1

    errors: list[str] = []
    for project_id in sorted(resolved):
        nupkg = resolved[project_id]
        try:
            entries = _entry_names(nupkg)
            nuspec = _read_nuspec(nupkg, project_id)
        except (zipfile.BadZipFile, KeyError, OSError) as exception:
            errors.append(f"{project_id}: {nupkg.name} could not be read ({exception})")
            continue
        profile = _package_profile(root, project_id)

        if "icon.png" not in entries:
            errors.append(f"{project_id}: icon.png is missing")
        if "README.md" not in entries:
            errors.append(f"{project_id}: README.md is missing")
        # The license is verified from three sides at once: what the .nuspec DECLARES, that
        # it asks for no acceptance prompt, and the text INSIDE the package. A project file
        # that overrides one of them would otherwise ship terms the others do not state.
        if f'<license type="expression">{LICENSE_EXPRESSION}</license>' not in nuspec:
            errors.append(
                f"{project_id}: the .nuspec does not carry "
                f"'<license type=\"expression\">{LICENSE_EXPRESSION}</license>'")
        if '<license type="file">' in nuspec:
            errors.append(f"{project_id}: the .nuspec declares a license file; the license is an expression")
        # Measured: NuGet writes requireLicenseAcceptance only when it is TRUE; false is
        # the default and the element never shows up.
        if "<requireLicenseAcceptance>true</requireLicenseAcceptance>" in nuspec:
            errors.append(f"{project_id}: an MIT package must not ask for requireLicenseAcceptance")
        license_error = _license_file_error(root, nupkg)
        if license_error is not None:
            errors.append(f"{project_id}: {license_error}")
        if RETIRED_LICENSE_FILE in entries:
            errors.append(f"{project_id}: the retired license file is packed: {RETIRED_LICENSE_FILE}")
        # Not only EXISTENCE, the VALUE too. In a PR two jobs check out the same merge
        # commit; a package that comes from another commit fails here. Without git
        # (commit 'unknown') only existence is checked.
        repository_match = REPOSITORY_COMMIT_PATTERN.search(nuspec)
        if repository_match is None:
            errors.append(f"{project_id}: the repository/commit metadata is missing")
        elif commit != "unknown" and repository_match.group("commit") != commit:
            errors.append(
                f"{project_id}: the repository commit '{repository_match.group('commit')}' is not HEAD ('{commit}')")

        release_notes_match = RELEASE_NOTES_PATTERN.search(nuspec)
        if release_notes_match is None:
            errors.append(f"{project_id}: releaseNotes is missing")
        elif "$(Version)" in release_notes_match.group("url"):
            errors.append(f"{project_id}: releaseNotes holds a raw $(Version) - not resolved")
        elif resolved_version not in release_notes_match.group("url"):
            errors.append(f"{project_id}: releaseNotes does not carry the resolved version ('{resolved_version}')")

        # `content` and `meta` compile nothing (IncludeBuildOutput=false), so there is no
        # .pdb to make symbols from; both write IncludeSymbols=false. In `content` an empty
        # symbols package breaks the build with NU5017; in `meta` it did NOT break (the
        # nuspec lists dependencies) and a .snupkg with 0 PDBs shipped silently - measured
        # 2026-09-15.
        snupkg_exists = nupkg.with_suffix(".snupkg").exists()
        if profile in ("content", "meta"):
            if snupkg_exists:
                errors.append(f"{project_id}: a package with no build output must NOT carry a .snupkg")
        elif not snupkg_exists:
            errors.append(f"{project_id}: .snupkg is missing")

        if profile in ("library", "tool"):
            expected_xml_count = len(_target_frameworks(root, project_id)) if profile == "library" else 1
            xml_count = sum(1 for name in entries if name.endswith(f"/{project_id}.xml"))
            if xml_count != expected_xml_count:
                errors.append(f"{project_id}: expected {expected_xml_count} XML doc files, found {xml_count}")

        prerelease = [
            (match.group("id"), match.group("range"))
            for match in PRERELEASE_DEPENDENCY_PATTERN.finditer(nuspec)
            if not match.group("id").startswith("Tracon")
        ]
        if project_id != PRERELEASE_MAF_EXEMPT_PACKAGE:
            offenders = sorted({dependency for dependency, _ in prerelease})
            if offenders:
                errors.append(f"{project_id}: the prerelease boundary was violated - prerelease dependencies: {', '.join(offenders)}")
        # A prerelease upstream breaks between its own previews. An open lower bound
        # (`version="x"` = `>= x`) let a consumer's upgrade restore without a warning
        # and then fail at run time; with an exact range NuGet reports it at
        # restore (NU1608 / NU1107).
        open_ranges = sorted({
            f"{dependency} {version_range}"
            for dependency, version_range in prerelease
            if not EXACT_RANGE_PATTERN.fullmatch(version_range)
        })
        if open_ranges:
            errors.append(f"{project_id}: a prerelease dependency is not an exact range: {', '.join(open_ranges)}")

        errors.extend(f"{project_id}: {error}" for error in dependency_floor_errors(project_id, nuspec))

        notice_source = THIRD_PARTY_NOTICE_PACKAGES.get(project_id)
        if notice_source is not None:
            notice_error = _third_party_notice_error(root, nupkg, notice_source)
            if notice_error is None and project_id in GENERATED_THIRD_PARTY_NOTICE_PACKAGES:
                sys.path.insert(0, str(root / "scripts"))
                import third_party_notices
                notice_error = third_party_notices.drift_error(root, nupkg)
            if notice_error:
                errors.append(f"{project_id}: {notice_error}")

    if errors:
        print("❌ The metadata/prerelease contract was violated:")
        for error in errors:
            print(f"  {error}")
        return 1

    # BEFORE the promote: a red breaking-change gate leaves no package in the release
    # directory. Reading the notes needs the resolved version, so it runs AFTER version
    # resolution. It reads on every run (not only a version-shaped one): it allows a
    # breaking change, it does not allow shipping one unannounced.
    breaking_result = _check_breaking_changes(root, breaking_gate, resolved_version)
    if breaking_result:
        return breaking_result

    # Overwrite protection and the manifest. Packages validated in staging are moved
    # to release_dir only here (promote); if `_promote_staged_packages` finds a DIFFERENT
    # SHA-256 under the same name it moves NO file and the existing release_dir stays as
    # it is (all or nothing). In package-directory mode it copies instead of moving - the
    # input is the artifact CI validated.
    staged_file_names = _package_file_names(resolved)
    all_file_names = [name for names in staged_file_names.values() for name in names]
    conflicts = _promote_staged_packages(staging_dir, release_dir, all_file_names, copy=input_manifest is not None)
    if conflicts:
        print("❌ An artifact with the same identity (id+version) but DIFFERENT content already exists - the existing file was kept:")
        for name in conflicts:
            print(f"  {name}")
        if input_manifest is None:
            print(f"   If you rehearse this version from a new commit on purpose, remove the old candidate: rm -rf {release_dir}")
        return 1

    packages_manifest = _package_manifest_entries(release_dir, staged_file_names)
    manifest_path = _write_manifest(
        release_dir, version=resolved_version, commit=commit, baseline=breaking_gate.baseline, packages=packages_manifest)
    print(f"📄 {manifest_path.relative_to(root) if manifest_path.is_relative_to(root) else manifest_path} "
          f"written ({len(packages_manifest)} packages)")

    if input_manifest is not None:
        written = json.loads(manifest_path.read_text(encoding="utf-8"))
        differing = [field for field in _MANIFEST_COMPARED_FIELDS if written.get(field) != input_manifest.get(field)]
        if differing:
            print(f"❌ The manifest in {release_dir} differs from the input manifest: {', '.join(differing)}")
            print(f"   An old copy with the same name may remain; if you need to: rm -rf {release_dir}")
            return 1
        print(f"✅ The manifest matches the input: {len(packages_manifest)} packages, version, commit, baseline")
        if verify_package_directory(release_dir):
            return 1

    print(f"✅ {len(resolved)} packages, version '{resolved_version}':")
    for project_id in sorted(resolved):
        print(f"  {project_id}  {versions[project_id]}")

    npm_result = _npm_dry_run()
    if npm_result:
        return npm_result

    # Every extension sample in the inventory and the AOT smoke run against the packages
    # this run produced, at the one exact version, with an isolated NUGET_PACKAGES cache
    # (the inventory gate). Like `dotnet pack`/npm, it writes nothing to the network.
    sys.path.insert(0, str(ROOT / "scripts"))
    import release_extension_samples

    return release_extension_samples.verify(root, release_dir, resolved_version)


def _npm_dry_run() -> int:
    if shutil.which("npm") is None:
        print("⚠️ npm was not found; 'npm publish --dry-run' was SKIPPED")
        return 0

    print(f"$ (cd {NPM_CLIENT_PACKAGE_DIR.relative_to(ROOT)} && npm publish --dry-run)", flush=True)
    try:
        result = subprocess.run(
            ["npm", "publish", "--dry-run"],
            cwd=NPM_CLIENT_PACKAGE_DIR,
            check=False,
            timeout=180,
        )
    except (OSError, subprocess.TimeoutExpired) as exception:
        print(f"⚠️ 'npm publish --dry-run' could not run (there may be no network access) - SKIPPED: {exception}")
        return 0

    if result.returncode:
        print(f"❌ 'npm publish --dry-run' exited with {result.returncode}")
        return result.returncode

    print("✅ npm publish --dry-run")
    return 0


def capacity_measurement(profile: str, version: str, output: pathlib.Path) -> int:
    """Run the capacity measurement.

    🚨 This is NOT A GATE. Load and fault measurements are reports, and no
    threshold is tied to the time; `close` does not call this command and no
    profile is added to the standard close, the PR path or the release line.
    The measurement logic lives in `scripts/capacity.py`; only the command
    surface is gathered here, in one place."""
    sys.path.insert(0, str(ROOT / "scripts"))
    import capacity  # noqa: PLC0415 - lazy import for the command surface

    try:
        return capacity.measure(profile, version, output)
    except capacity.CapacityError as error:
        print(f"❌ {error}")
        return 1
