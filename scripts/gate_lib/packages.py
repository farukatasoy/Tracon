"""Package files: packing, the package manifest and `verify-packages`."""
from __future__ import annotations

import hashlib
import json
import os
import pathlib
import re
import shutil
import zipfile
from collections.abc import Iterable, Mapping, Sequence

from .commands import (
    Command,
)
from .constants import (
    NUSPEC_DEPENDENCY_PATTERN,
    PACKABLE_SOLUTION_FILTER,
    PACKAGE_FILE_SUFFIXES,
    PACKAGE_MANIFEST_NAME,
    PACKAGE_REPORT_DIR_NAME,
    ROOT,
    SHIPPED_DEPENDENCY_FLOORS,
    THIRD_PARTY_NOTICE_NAME,
)
from .vcs import (
    _git,
)


# -----------------------------------------------------------------------------
# `release` - release rehearsal
#
# Writes nothing to a network. It packs the solution (forcing a version via the
# MinVerVersionOverride environment variable when --package-version is given - no git tag
# is created), then reads back exactly what `dotnet pack` produced and checks it
# against the packaging contract every published package must satisfy.
# -----------------------------------------------------------------------------


def packable_project_ids(root: pathlib.Path = ROOT) -> list[str]:
    """Package identities the rehearsal must account for - derived from
    src/*/*.csproj, never hand-written, so a new packable project enters this
    list on its own."""
    ids = []
    for csproj in sorted((root / "src").glob("*/*.csproj")):
        if "<IsPackable>false</IsPackable>" in csproj.read_text(encoding="utf-8"):
            continue
        ids.append(csproj.stem)
    return ids


def _package_profile(root: pathlib.Path, project_id: str) -> str:
    text = (root / "src" / project_id / f"{project_id}.csproj").read_text(encoding="utf-8")
    if "<PackAsTool>true</PackAsTool>" in text:
        return "tool"
    if "<IncludeBuildOutput>false</IncludeBuildOutput>" in text:
        return "content" if "<PackageType>Template</PackageType>" in text else "meta"
    return "library"


# Every package is MIT. The .nuspec names the license by its SPDX expression; the text
# rides along as a plain file at the package root, because MIT asks for the notice to
# travel with every copy. NuGet refuses a declared license FILE next to an expression,
# so the file is checked here by presence and bytes, not through the .nuspec.
LICENSE_EXPRESSION = "MIT"
LICENSE_FILE = "LICENSE.md"
RETIRED_LICENSE_FILE = "LICENSE-MIT.md"


TARGET_FRAMEWORKS_PATTERN = re.compile(r"<TargetFrameworks>([^<]+)</TargetFrameworks>")

SRC_BUILD_PROPS = pathlib.Path("src") / "Directory.Build.props"


def _frameworks_in(path: pathlib.Path) -> tuple[str, ...]:
    match = TARGET_FRAMEWORKS_PATTERN.search(path.read_text(encoding="utf-8"))
    if match and match.group(1).strip():
        return tuple(part.strip() for part in match.group(1).split(";") if part.strip())
    return ()


def _target_frameworks(root: pathlib.Path, project_id: str) -> tuple[str, ...]:
    """Most packages inherit the framework list from src/Directory.Build.props;
    a project that pins a single framework (e.g. Tracon.Cli, which is packed as
    a tool and so cannot cross-target) overrides
    TargetFrameworks (plural) explicitly. The default is read, not restated:
    adding a framework to the packages is then one edit."""
    own = _frameworks_in(root / "src" / project_id / f"{project_id}.csproj")
    if own:
        return own
    inherited = _frameworks_in(root / SRC_BUILD_PROPS)
    if not inherited:
        raise ValueError(f"{SRC_BUILD_PROPS}: <TargetFrameworks> not found")
    return inherited


def _names_own_version(project_id: str, file_name: str) -> bool:
    """True if `file_name` is `<project_id>.<version>.<ext>` for THIS project,
    not a different package that merely starts with the same prefix (e.g.
    "Tracon." also prefixes "Tracon.Core...."). A version always
    starts with a digit right after the id, which no package name does."""
    prefix = f"{project_id}."
    return file_name.startswith(prefix) and file_name[len(prefix) : len(prefix) + 1].isdigit()


def _sha256(path: pathlib.Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


# 🚨 MEASURED (2026-09-03): a `.nupkg`/`.snupkg` is an OPC (Open Packaging
# Conventions) zip. NuGet.Packaging writes its core-properties part under a
# RANDOM (Guid.NewGuid()) file name every single `dotnet pack` invocation -
# "package/services/metadata/core-properties/<32 hex>.psmdcp" - and
# `_rels/.rels` embeds that same random name as a relationship target. Packing
# the SAME commit with the SAME MinVerVersionOverride twice in a row therefore
# produces two `.nupkg` files with byte-for-byte IDENTICAL `lib/`, `.nuspec`
# and every other entry, but a DIFFERENT raw SHA-256 - `dotnet pack` itself has
# no deterministic-output guarantee for the outer container, only for the
# compiler's own DLL/PDB output. Comparing raw file hashes here would make
# `gate.py release` report a false "different artifact" conflict on every
# second run against an unchanged commit, which is precisely the false
# positive a hand-run check of this command exists to rule out.
_VOLATILE_OPC_ENTRY = re.compile(r"^_rels/\.rels$|^package/services/metadata/core-properties/[0-9a-f]{32}\.psmdcp$")


class PackageFileError(Exception):
    """A package file that cannot be read as a zip. The message names the file."""


def _content_fingerprint(path: pathlib.Path) -> str:
    """A hash of a `.nupkg`/`.snupkg`'s MEANINGFUL content - every entry
    except the random-named OPC metadata NuGet regenerates on every pack.
    Two packs of the same commit are expected to have the SAME fingerprint;
    the raw file SHA-256 (`_sha256`, used for the published manifest) is not
    expected to match and is not what decides a promote/conflict."""
    digest = hashlib.sha256()
    try:
        with zipfile.ZipFile(path) as archive:
            names = sorted(name for name in archive.namelist() if not _VOLATILE_OPC_ENTRY.match(name))
            for name in names:
                digest.update(name.encode("utf-8"))
                digest.update(archive.read(name))
    except (zipfile.BadZipFile, OSError) as exception:
        raise PackageFileError(f"{path.name}: the package could not be read ({exception})") from exception
    return digest.hexdigest()


def _promote_staged_packages(
    staging_dir: pathlib.Path,
    release_dir: pathlib.Path,
    file_names: Iterable[str],
    *,
    copy: bool = False,
) -> list[str]:
    """Moves each named file from `staging_dir` into `release_dir` - UNLESS an
    identically named file already lives there with a DIFFERENT content
    fingerprint (`_content_fingerprint`, NOT the raw file hash - see its
    docstring), in which case NOTHING is moved and the mismatched names are
    returned so the caller can report them and abort. `release_dir` is
    therefore never left half-updated: either every file promotes, or none
    does. A same-fingerprint match is a deterministic no-op - the existing
    file already carries what this run would have produced, so it is left in
    place as the one true copy.

    `copy=True` (`release --package-directory`) leaves `staging_dir`
    untouched: the input is the artifact CI verified and it must not change.
    Each file is copied under a temporary name that does not end in
    `.nupkg`/`.snupkg` and then renamed with `os.replace`, so an interrupted
    copy never leaves a truncated file under a package name."""
    file_names = list(file_names)
    conflicts = [
        name for name in file_names
        if (release_dir / name).exists() and _content_fingerprint(release_dir / name) != _content_fingerprint(staging_dir / name)
    ]
    if conflicts:
        return conflicts

    release_dir.mkdir(parents=True, exist_ok=True)
    for name in file_names:
        destination = release_dir / name
        if destination.exists():
            continue
        if not copy:
            shutil.move(str(staging_dir / name), str(destination))
            continue
        temporary = release_dir / f".{name}.{os.getpid()}.partial"
        try:
            shutil.copyfile(staging_dir / name, temporary)
            os.replace(temporary, destination)
        finally:
            temporary.unlink(missing_ok=True)
    return []


def _write_manifest(
    release_dir: pathlib.Path,
    *,
    version: str,
    commit: str,
    packages: list[dict[str, str | None]],
    baseline: str | None = None,
    api_compat: list[dict[str, object]] | None = None,
) -> pathlib.Path:
    manifest: dict[str, object] = {"version": version, "commit": commit, "dirty": False}
    if baseline is not None:
        manifest["baseline"] = baseline
    manifest["packages"] = packages
    if api_compat is not None:
        manifest["apiCompat"] = api_compat
    manifest_path = release_dir / PACKAGE_MANIFEST_NAME
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    return manifest_path


def _resolve_nupkg(release_dir: pathlib.Path, project_id: str, requested_version: str | None) -> pathlib.Path | None:
    if requested_version:
        candidate = release_dir / f"{project_id}.{requested_version}.nupkg"
        return candidate if candidate.exists() else None

    # No requested version: pick the package this project produced MOST
    # RECENTLY. The caller always packs into a fresh, run-unique staging
    # directory (release_rehearsal), so every survivor here is from the run
    # that just completed; "most recent" is only a tie-breaker between a
    # project's own multiple TFM-driven writes, not a defense against
    # cross-run staleness - there is no other run's output to be stale against.
    candidates = [path for path in release_dir.glob(f"{project_id}.*.nupkg") if _names_own_version(project_id, path.name)]
    return max(candidates, key=lambda path: path.stat().st_mtime) if candidates else None


def _nupkg_version(project_id: str, nupkg: pathlib.Path) -> str:
    return nupkg.name[len(project_id) + 1 : -len(".nupkg")]


def _read_nuspec(nupkg: pathlib.Path, project_id: str) -> str:
    with zipfile.ZipFile(nupkg) as archive:
        return archive.read(f"{project_id}.nuspec").decode("utf-8")


def _entry_names(nupkg: pathlib.Path) -> set[str]:
    with zipfile.ZipFile(nupkg) as archive:
        return set(archive.namelist())


def dependency_floor_errors(project_id: str, nuspec: str) -> list[str]:
    """Errors where the nuspec's lower bound of a pinned dependency differs from `SHIPPED_DEPENDENCY_FLOORS`.

    The lower bound is written as `version="3.2.2"` (= `>= 3.2.2`) or `[3.2.2, )`. Raising it is
    a compatibility decision, not an update; a missing dependency is an error too,
    otherwise the gate would pass empty."""
    errors: list[str] = []
    for dependency, floor in SHIPPED_DEPENDENCY_FLOORS.get(project_id, {}).items():
        ranges = [
            match.group("range") for match in NUSPEC_DEPENDENCY_PATTERN.finditer(nuspec)
            if match.group("id") == dependency
        ]
        if not ranges:
            errors.append(f"the {dependency} dependency is missing from the nuspec (lower bound {floor} expected)")
            continue
        wrong = sorted({value for value in ranges if value.replace(" ", "") not in (floor, f"[{floor},)")})
        if wrong:
            errors.append(
                f"the {dependency} lower bound is {', '.join(wrong)}; the shipped lower bound is {floor} - "
                "raising it forces consumers onto xunit.v3 4")
    return errors


def _license_file_error(root: pathlib.Path, nupkg: pathlib.Path) -> str | None:
    """None when the package root carries the repository's license text byte for byte."""
    expected_path = root / LICENSE_FILE
    if not expected_path.is_file():
        return f"{LICENSE_FILE} is missing from the repository root"
    with zipfile.ZipFile(nupkg) as archive:
        if LICENSE_FILE not in archive.namelist():
            return f"{LICENSE_FILE} is not INSIDE the package"
        packed = archive.read(LICENSE_FILE)
    if packed != expected_path.read_bytes():
        return f"{LICENSE_FILE} in the package differs from the repository's {LICENSE_FILE}"
    return None


def _third_party_notice_error(root: pathlib.Path, nupkg: pathlib.Path, source: pathlib.PurePath) -> str | None:
    """None when the package root carries the checked-in notice byte for byte."""
    expected_path = root / source
    if not expected_path.is_file():
        return f"{source} is missing - the license notice source is absent"
    with zipfile.ZipFile(nupkg) as archive:
        if THIRD_PARTY_NOTICE_NAME not in archive.namelist():
            return f"{THIRD_PARTY_NOTICE_NAME} is not at the package root"
        packed = archive.read(THIRD_PARTY_NOTICE_NAME)
    if packed != expected_path.read_bytes():
        return f"{THIRD_PARTY_NOTICE_NAME} in the package differs from {source}"
    return None


def _resolve_package_set(
    directory: pathlib.Path, project_ids: Sequence[str], requested_version: str | None
) -> tuple[dict[str, pathlib.Path], str] | None:
    """Every packable project's `.nupkg` in `directory`, on ONE version line.

    Prints the reason and returns None when a package is missing, the set
    spans two versions, the requested version was not produced, or a package
    outside `project_ids` sits next to them. The pack stage (`pack`) and the
    artifact stage (`_finish_release_rehearsal`) share this identity check."""
    resolved: dict[str, pathlib.Path] = {}
    missing: list[str] = []
    for project_id in project_ids:
        nupkg = _resolve_nupkg(directory, project_id, requested_version)
        if nupkg is None:
            missing.append(project_id)
        else:
            resolved[project_id] = nupkg

    if missing:
        print(f"❌ Package not produced: {', '.join(missing)}")
        return None

    versions = {project_id: _nupkg_version(project_id, nupkg) for project_id, nupkg in resolved.items()}
    distinct_versions = sorted(set(versions.values()))
    if len(distinct_versions) != 1:
        print("❌ The packages are not on one version line:")
        for project_id in sorted(versions):
            print(f"  {project_id}: {versions[project_id]}")
        return None

    resolved_version = distinct_versions[0]
    if requested_version and resolved_version != requested_version:
        print(f"❌ The requested version '{requested_version}' was not produced; produced: '{resolved_version}'")
        return None

    # Two-way comparison: not only a MISSING package, an unexpected (extra) package
    # must be caught too - e.g. a test project that became packable by accident.
    # `resolved` is filled only from `project_ids`, so it cannot see this on its own; the
    # set of REAL `.nupkg` files for `resolved_version` in the directory is scanned separately.
    produced_ids = {
        path.name[: -len(f".{resolved_version}.nupkg")]
        for path in directory.glob(f"*.{resolved_version}.nupkg")
    }
    unexpected = sorted(produced_ids - set(project_ids))
    if unexpected:
        print(f"❌ Unexpected package produced: {', '.join(unexpected)}")
        return None
    return resolved, resolved_version


def _package_file_names(resolved: Mapping[str, pathlib.Path]) -> dict[str, list[str]]:
    """`<id>` -> `[<nupkg>]` or `[<nupkg>, <snupkg>]`, in project order."""
    names: dict[str, list[str]] = {}
    for project_id in sorted(resolved):
        nupkg = resolved[project_id]
        names[project_id] = [nupkg.name]
        if nupkg.with_suffix(".snupkg").exists():
            names[project_id].append(nupkg.with_suffix(".snupkg").name)
    return names


def _package_manifest_entries(directory: pathlib.Path, file_names: Mapping[str, list[str]]) -> list[dict[str, str | None]]:
    entries: list[dict[str, str | None]] = []
    for project_id in sorted(file_names):
        names = file_names[project_id]
        entry: dict[str, str | None] = {
            "id": project_id,
            "file": names[0],
            "sha256": _sha256(directory / names[0]),
            "symbolsFile": None,
            "symbolsSha256": None,
        }
        if len(names) > 1:
            entry["symbolsFile"] = names[1]
            entry["symbolsSha256"] = _sha256(directory / names[1])
        entries.append(entry)
    return entries


# -----------------------------------------------------------------------------
# One build, one pack. `pack` packs the build CI just tested;
# `verify-packages` proves a directory still holds exactly what its manifest
# names; `release --package-directory` rehearses those files without packing again.
# -----------------------------------------------------------------------------


def _is_plain_relative(name: object) -> bool:
    """A manifest path is a plain relative POSIX path inside its directory."""
    if not isinstance(name, str) or not name or "\\" in name:
        return False
    path = pathlib.PurePosixPath(name)
    return not path.is_absolute() and ".." not in path.parts and "." not in path.parts


def _manifest_files(manifest: object) -> tuple[dict[str, str], list[str]]:
    """Every file a manifest names -> its SH, and the schema problems."""
    problems: list[str] = []
    files: dict[str, str] = {}
    if not isinstance(manifest, dict):
        return files, [f"{PACKAGE_MANIFEST_NAME}: the root is not a JSON object"]
    if manifest.get("dirty") is not False:
        problems.append(f"{PACKAGE_MANIFEST_NAME}: 'dirty' is not false")

    def add(owner: str, name: object, digest: object) -> None:
        if not _is_plain_relative(name) or not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
            problems.append(f"{PACKAGE_MANIFEST_NAME}: {owner} carries an invalid file/SHA-256 record")
        elif name in files:
            problems.append(f"{PACKAGE_MANIFEST_NAME}: {name} is named twice")
        else:
            files[name] = digest

    packages = manifest.get("packages")
    if not isinstance(packages, list) or not packages:
        problems.append(f"{PACKAGE_MANIFEST_NAME}: 'packages' is empty or not a list")
        packages = []
    for entry in packages:
        if not isinstance(entry, dict):
            problems.append(f"{PACKAGE_MANIFEST_NAME}: 'packages' holds an item that is not an object")
            continue
        owner = str(entry.get("id"))
        add(owner, entry.get("file"), entry.get("sha256"))
        if entry.get("symbolsFile") is not None or entry.get("symbolsSha256") is not None:
            add(owner, entry.get("symbolsFile"), entry.get("symbolsSha256"))

    records = manifest.get("apiCompat", [])
    if not isinstance(records, list):
        problems.append(f"{PACKAGE_MANIFEST_NAME}: 'apiCompat' is not a list")
        records = []
    for record in records:
        if not isinstance(record, dict):
            problems.append(f"{PACKAGE_MANIFEST_NAME}: 'apiCompat' holds an item that is not an object")
            continue
        if record.get("report") is not None or record.get("sha256") is not None:
            add(f"{record.get('id')} report", record.get("report"), record.get("sha256"))
    return files, problems


def _load_manifest(directory: pathlib.Path) -> tuple[object, str | None]:
    path = directory / PACKAGE_MANIFEST_NAME
    if not path.is_file():
        return None, f"{PACKAGE_MANIFEST_NAME} is missing"
    try:
        return json.loads(path.read_text(encoding="utf-8")), None
    except (OSError, ValueError) as exception:
        return None, f"{PACKAGE_MANIFEST_NAME} could not be read: {exception}"


def package_directory_problems(directory: pathlib.Path) -> list[str]:
    """Why `directory` does NOT hold exactly the files its manifest names.

    Every named file (package, symbols package, api-compat report) must
    exist with the recorded raw SH, and no `.nupkg`/`.snupkg` or report
    outside the manifest may sit in the directory. Raw SHA-256 is the right
    measure here - unlike `_content_fingerprint` - because the chain never
    packs twice: the bytes that were hashed are the bytes that are pushed."""
    if not directory.is_dir():
        return [f"{directory}: directory not found"]
    if not any(directory.iterdir()):
        return [f"{directory}: directory is empty"]
    manifest, error = _load_manifest(directory)
    if error:
        return [error]
    files, problems = _manifest_files(manifest)
    for name, digest in sorted(files.items()):
        path = directory / name
        if not path.is_file():
            problems.append(f"missing: {name}")
        elif _sha256(path) != digest:
            problems.append(f"SHA-256 differs: {name}")

    for path in sorted(directory.rglob("*")):
        relative = path.relative_to(directory).as_posix()
        is_package = path.suffix in PACKAGE_FILE_SUFFIXES
        is_report = path.suffix == ".xml" and path.parent.name == PACKAGE_REPORT_DIR_NAME
        if path.is_file() and (is_package or is_report) and relative not in files:
            problems.append(f"file not in the manifest: {relative}")
    return problems


def verify_package_directory(directory: pathlib.Path) -> int:
    problems = package_directory_problems(directory)
    if problems:
        print(f"❌ {directory} does not match its manifest:")
        for problem in problems:
            print(f"  {problem}")
        return 1
    manifest, _ = _load_manifest(directory)
    files, _ = _manifest_files(manifest)
    print(f"✅ {directory}: {len(files)} files match the SHA-256 values in the manifest")
    return 0


def _dirty_tree_rejected(*, require_git: bool) -> bool:
    """The early git rejection, shared by every pack entry point.

    Returns True (after printing why) when the working tree is dirty, or when
    git is unavailable and the caller cannot work without a commit."""
    status_lines = _git("status", "--porcelain")
    if status_lines is None:
        if require_git:
            print("❌ git was not found or this is not a git repository; the package cannot be tied to a commit")
            return True
        print("⚠️ git was not found or this is not a git repository; the working tree could not be checked for cleanliness here")
        return False
    if status_lines:
        print("❌ The working tree is not clean ('git status --porcelain'):")
        for line in status_lines:
            print(f"  {line}")
        print("A release rehearsal proves nothing on a dirty tree; commit or stash, then try again.")
        return True
    return False


def _head_commit() -> str:
    commit_lines = _git("rev-parse", "HEAD")
    return commit_lines[0] if commit_lines else "unknown"


def _library_ids(root: pathlib.Path, project_ids: Iterable[str]) -> list[str]:
    return [project_id for project_id in project_ids if _package_profile(root, project_id) == "library"]


def pack_command(
    output_dir: pathlib.Path | str,
    pack_properties: Sequence[str],
    *,
    no_build: bool,
) -> Command:
    """The ONE `dotnet pack` a release artifact comes from.

    `--no-build` packs the build the caller already tested (`pack`, CI);
    without it the pack builds first (`release --dry-run`, a human's rehearsal).
    Neither shape carries `TraconSkipCleanWorkingTreeCheck` or
    `TraconAllowDirtyPack`: a release candidate stays gated."""
    return Command((
        "dotnet", "pack", str(PACKABLE_SOLUTION_FILTER), "-c", "Release",
        *(("--no-build",) if no_build else ()),
        "-o", str(output_dir), *pack_properties,
    ))
