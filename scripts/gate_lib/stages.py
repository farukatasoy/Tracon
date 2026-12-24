"""Gate stages: format scope, the preflight receipt, the contract sample, fast test selection, inner-loop, preflight and close command lists."""
from __future__ import annotations

import contextlib
import dataclasses
import fnmatch
import hashlib
import io
import json
import os
import pathlib
import re
import shutil
import subprocess
import time
import xml.etree.ElementTree as ElementTree
from collections.abc import Iterable, Mapping, Sequence
from typing import Any, TYPE_CHECKING

from .commands import (
    Command,
    PUBLIC,
)
from .constants import (
    ARTIFACTS,
    NPM_CLIENT_PACKAGE_DIR,
    ROOT,
)
from .projects import (
    CONTRACT_SAMPLE_DIRECTORY,
    CONTRACT_SAMPLE_FEED_KEY,
    EXAMPLE_COMPILING_TEST_PROJECT,
    HEAVY_TEST_GROUP,
    HEAVY_TEST_LANES,
    SITE_EXAMPLE_PREFIX,
    TEST_PROJECTS,
    UI_TEST_PROJECT,
    _dotnet_test_project,
    affected_test_projects,
    contract_package_changed,
    contract_sample_commands,
    contract_sample_version,
    full_solution_test_command,
    staged_test_commands,
    test_output_directories,
)
from .runner import (
    run_commands,
)

if TYPE_CHECKING:
    from .commands import (
        Extension,
    )


def frontend_changed(paths: Iterable[str]) -> bool:
    return any(path.startswith("src/Tracon.UI/") or path.startswith("packages/tracon-client/") for path in paths)


_SITE_VISIBLE_CS_CHANGE = re.compile(
    r"^\s*///|\bpublic\b|\[\s*(?:Obsolete|Experimental|Flags|AttributeUsage)\b|^\s*namespace\b"
)
PUBLIC_SCRIPT_TEST_PREFIXES = ("scripts/", ".github/")
PUBLIC_SCRIPT_TEST_FILES = frozenset({
    "Directory.Build.props",
    "Directory.Build.targets",
    "Directory.Packages.props",
    "tests/Directory.Build.props",
    "Tracon.slnx",
    "CHANGELOG.md",
    ".gitattributes",
    "docs-site/package.json",
    "docs/openapi/tracon.json",
})


def tracon_client_tests_needed(paths: Sequence[str] | None) -> bool:
    """Run `packages/tracon-client` tests when the OpenAPI document or the client package itself changed."""
    if paths is None:
        return True
    return any(
        path == "docs/openapi/tracon.json" or path.startswith("packages/tracon-client/")
        for path in paths
    )


def public_script_tests_needed(paths: Sequence[str] | None) -> bool:
    """Run `scripts/*_test.py` when scripts, CI, or live contract files validated by them changed."""
    if paths is None:
        return True
    return any(
        path.startswith(PUBLIC_SCRIPT_TEST_PREFIXES)
        or path in PUBLIC_SCRIPT_TEST_FILES
        or path.endswith(".slnf")
        or (path.startswith(("src/", "samples/")) and path.endswith(".csproj"))
        for path in paths
    )


def _cs_diff_touches_site_surface(cs_paths: Sequence[str], base: str, root: pathlib.Path) -> bool:
    """True if the diff of `cs_paths` against `base` touches XML docs, public members, or namespaces.

    Falls back to True on git errors so a broken VCS call never skips the site check silently.
    """
    diff = _git_bytes(root, "diff", "--unified=0", base, "--", *cs_paths)
    if diff is None:
        return True
    for raw_line in diff.decode("utf-8", errors="replace").splitlines():
        if not raw_line or raw_line[0] not in "+-" or raw_line.startswith(("+++", "---")):
            continue
        if _SITE_VISIBLE_CS_CHANGE.search(raw_line[1:]):
            return True
    untracked_raw = _git_bytes(root, "ls-files", "--others", "--exclude-standard", "-z", "--", *cs_paths)
    if untracked_raw is None:
        return True
    for entry in untracked_raw.split(b"\0"):
        if not entry:
            continue
        candidate = root / entry.decode("utf-8", errors="surrogateescape")
        if not candidate.is_file():
            continue
        try:
            text = candidate.read_text(encoding="utf-8", errors="replace")
        except OSError:
            return True
        if any(_SITE_VISIBLE_CS_CHANGE.search(line) for line in text.splitlines()):
            return True
    return False


def site_check_triggered(
    paths: Iterable[str],
    *,
    base: str | None = None,
    root: pathlib.Path = ROOT,
) -> bool:
    """Whether a change can affect the documentation site, generated API pages, or agent map."""
    changed_cs: list[str] = []
    for path in paths:
        if path.startswith("docs-site/"):
            return True
        if path in {"README.md", "CHANGELOG.md", "docs/openapi/tracon.json"}:
            return True
        if path.startswith("src/"):
            if path.endswith("/README.md") or pathlib.PurePosixPath(path).name.startswith("PublicAPI."):
                return True
            if path.endswith(".cs"):
                changed_cs.append(path)
    if not changed_cs:
        return False
    if base is None:
        return True
    return _cs_diff_touches_site_surface(changed_cs, base, root)


FULL_FORMAT_TRIGGER_FILES = frozenset({
    ".editorconfig",
    "Directory.Build.props",
    "Directory.Build.targets",
    "Directory.Packages.props",
    "Tracon.slnx",
})


def format_command(
    paths: Sequence[str] | None = None,
    *,
    full: bool = False,
    root: pathlib.Path = ROOT,
) -> Command | None:
    """Build the `dotnet format` gate command.

    The scoped command is the one CI runs, narrowed to the changed `.cs` files: 70 s for two files
    against 100 s for the solution. It is not the `whitespace` subcommand: the build enforces
    neither the order of the usings nor the naming rules (their severity is set on the rule, which
    the compiler does not read), so a green local run was red in CI. Full-solution format runs when
    `--full-format` is passed, git history is unavailable, or build/editorconfig settings changed.
    """
    full_cmd = Command(("dotnet", "format", "Tracon.slnx", "--verify-no-changes"))
    if full or paths is None:
        return full_cmd
    if any(path in FULL_FORMAT_TRIGGER_FILES or path.endswith(".editorconfig") for path in paths):
        return full_cmd
    changed_cs = sorted(
        path for path in paths
        if path.endswith(".cs") and (root / path).is_file()
    )
    if not changed_cs:
        return None
    return Command(("dotnet", "format", "Tracon.slnx", "--verify-no-changes", "--include", *changed_cs))


PREFLIGHT_RECEIPT = ARTIFACTS / "preflight-receipt.json"
PREFLIGHT_RECEIPT_VERSION = 1


def _git_bytes(root: pathlib.Path, *args: str) -> bytes | None:
    try:
        result = subprocess.run(["git", *args], cwd=root, capture_output=True, check=False)
    except OSError:
        return None
    if result.returncode:
        return None
    return result.stdout


def resolve_commit(ref: str, root: pathlib.Path = ROOT) -> str | None:
    raw = _git_bytes(root, "rev-parse", "--verify", f"{ref}^{{commit}}")
    if raw is None:
        return None
    resolved = raw.decode("utf-8", errors="replace").strip()
    return resolved or None


def working_tree_fingerprint(base: str, root: pathlib.Path = ROOT) -> tuple[str, str] | None:
    """Return `(resolved_base_sha, tree_sha256)` for the current working tree, or `None` on git error."""
    base_sha = resolve_commit(base, root)
    head_sha = resolve_commit("HEAD", root)
    if base_sha is None or head_sha is None:
        return None
    status = _git_bytes(root, "status", "--porcelain=v1", "-z", "--", ".", ":(exclude)artifacts")
    diff = _git_bytes(root, "diff", "--binary", "HEAD", "--", ".", ":(exclude)artifacts")
    untracked_raw = _git_bytes(
        root, "ls-files", "--others", "--exclude-standard", "-z", "--", ".", ":(exclude)artifacts")
    if status is None or diff is None or untracked_raw is None:
        return None

    digest = hashlib.sha256()
    digest.update(b"head:")
    digest.update(head_sha.encode("utf-8"))
    digest.update(b"\0status:")
    digest.update(status)
    digest.update(b"\0diff:")
    digest.update(diff)
    digest.update(b"\0untracked:")
    for raw_path in sorted(entry for entry in untracked_raw.split(b"\0") if entry):
        rel = raw_path.decode("utf-8", errors="surrogateescape")
        candidate = root / rel
        if not candidate.is_file():
            continue
        digest.update(raw_path)
        digest.update(b"\0")
        try:
            digest.update(candidate.read_bytes())
        except OSError:
            return None
        digest.update(b"\0")
    return base_sha, digest.hexdigest()


def heavy_test_binaries_present(root: pathlib.Path = ROOT) -> bool:
    """Check that every heavy test project already has a built Release binary on disk."""
    for lane in HEAVY_TEST_LANES:
        for project in lane:
            project_dir = root / "artifacts" / "bin" / project
            if not project_dir.is_dir():
                return False
            found = any(
                (entry / project).is_file() or (entry / f"{project}.dll").is_file()
                for entry in project_dir.iterdir()
                if entry.is_dir() and (entry.name == "release" or entry.name.startswith("release_"))
            )
            if not found:
                return False
    return True


def write_preflight_receipt(
    base: str,
    *,
    site_verified: bool,
    all_scripts: bool,
    closing_phase: Sequence[int] | None,
    extension: Extension = PUBLIC,
    path: pathlib.Path = PREFLIGHT_RECEIPT,
    root: pathlib.Path = ROOT,
) -> pathlib.Path | None:
    fingerprint = working_tree_fingerprint(base, root)
    if fingerprint is None:
        return None
    base_sha, tree_hash = fingerprint
    payload = {
        "version": PREFLIGHT_RECEIPT_VERSION,
        "utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "program": extension.program,
        "base_sha": base_sha,
        "tree_hash": tree_hash,
        "site_verified": site_verified,
        "all_scripts": all_scripts,
        "closing_phase": sorted(set(closing_phase)) if closing_phase else None,
    }
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    except OSError:
        return None
    return path


def clear_preflight_receipt(path: pathlib.Path = PREFLIGHT_RECEIPT) -> None:
    try:
        path.unlink()
    except OSError:
        pass


def load_matching_preflight_receipt(
    base: str,
    *,
    all_scripts: bool,
    closing_phase: Sequence[int] | None,
    extension: Extension = PUBLIC,
    path: pathlib.Path = PREFLIGHT_RECEIPT,
    root: pathlib.Path = ROOT,
) -> dict[str, Any] | None:
    if not path.is_file():
        return None
    try:
        payload = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return None
    if not isinstance(payload, dict) or payload.get("version") != PREFLIGHT_RECEIPT_VERSION:
        return None
    if payload.get("program") != extension.program:
        return None
    if payload.get("closing_phase") != (sorted(set(closing_phase)) if closing_phase else None):
        return None
    if all_scripts and not payload.get("all_scripts"):
        return None
    fingerprint = working_tree_fingerprint(base, root)
    if fingerprint is None:
        return None
    base_sha, tree_hash = fingerprint
    if payload.get("base_sha") != base_sha or payload.get("tree_hash") != tree_hash:
        return None
    if not heavy_test_binaries_present(root):
        return None
    return payload


def prepare_contract_sample(work: pathlib.Path = CONTRACT_SAMPLE_DIRECTORY) -> None:
    """Start the work directory from nothing: an empty feed and a NuGet.config that maps `Tracon*` to it alone."""
    shutil.rmtree(work, ignore_errors=True)
    (work / "feed").mkdir(parents=True)
    configuration = ElementTree.Element("configuration")
    sources = ElementTree.SubElement(configuration, "packageSources")
    ElementTree.SubElement(sources, "clear")
    ElementTree.SubElement(
        sources, "add", key="nuget.org", value="https://api.nuget.org/v3/index.json", protocolVersion="3")
    ElementTree.SubElement(sources, "add", key=CONTRACT_SAMPLE_FEED_KEY, value=str(work / "feed"))
    mapping = ElementTree.SubElement(configuration, "packageSourceMapping")
    for key, pattern in ((CONTRACT_SAMPLE_FEED_KEY, "Tracon*"), ("nuget.org", "*")):
        source = ElementTree.SubElement(mapping, "packageSource", key=key)
        ElementTree.SubElement(source, "package", pattern=pattern)
    ElementTree.indent(configuration)
    ElementTree.ElementTree(configuration).write(work / "NuGet.config", encoding="utf-8", xml_declaration=True)


def run_with_contract_sample(
    stage: str,
    commands: Sequence[Command],
    *,
    dry_run: bool = False,
    work: pathlib.Path = CONTRACT_SAMPLE_DIRECTORY,
) -> int:
    """Run `commands`, which hold the sample steps, with the work directory present and removed afterwards.

    The removal is in a `finally`: a red step, a Ctrl+C and a crash leave nothing behind. A listing writes nothing."""
    if dry_run:
        return run_commands(stage, commands, dry_run=True)
    prepare_contract_sample(work)
    try:
        return run_commands(stage, commands)
    finally:
        shutil.rmtree(work, ignore_errors=True)


# The test class `--fast` runs in the example-compiling project for a source change, and for a site page change:
# the reason that project is selected at all.
FAST_EXAMPLE_CLASSES = {"src/": "ExampleCompilationTests", SITE_EXAMPLE_PREFIX: "SiteExampleCompilationTests"}
_TEST_CLASS_FILE = re.compile(r"^(?P<name>[A-Za-z_]\w*Tests)(?:\.[^/]*)?\.cs$")


@dataclasses.dataclass(frozen=True)
class FastSelection:
    """What `inner-loop --fast` runs: named test classes per project, and the projects it runs whole."""

    classes: dict[str, tuple[str, ...]]
    whole: tuple[str, ...]


def _test_classes_in(project: str, root: pathlib.Path) -> list[str]:
    """The test class names of a test project, read from its file names (`FooTests.cs`, `FooTests.Part.cs`)."""
    directory = root / "tests" / project
    if not directory.is_dir():
        return []
    names: set[str] = set()
    for file in directory.rglob("*.cs"):
        if {"bin", "obj"} & set(file.relative_to(directory).parts):
            continue
        match = _TEST_CLASS_FILE.match(file.name)
        if match:
            names.add(match.group("name"))
    return sorted(names)


def fast_test_selection(paths: Sequence[str], root: pathlib.Path = ROOT) -> FastSelection | None:
    """Narrow the affected test projects to the test classes named after the changed files.

    A changed `src/<Package>/.../Foo.cs` selects every `Foo*Tests` class in the test projects of its package; a
    changed test file selects its own class. A path that names no class - no matching test file, a project file,
    a helper beside the tests, a sample - runs its affected projects whole, as the plain inner loop does. None when
    the map is incomplete and the plain inner loop would run the full solution.
    """
    _, needs_full = affected_test_projects(paths)
    if needs_full:
        return None
    classes: dict[str, set[str]] = {}
    whole: set[str] = set()
    catalog: dict[str, list[str]] = {}

    def known(project: str) -> list[str]:
        if project not in catalog:
            catalog[project] = _test_classes_in(project, root)
        return catalog[project]

    for path in paths:
        name = pathlib.PurePosixPath(path).name
        if path.startswith(SITE_EXAMPLE_PREFIX):
            classes.setdefault(EXAMPLE_COMPILING_TEST_PROJECT, set()).add(FAST_EXAMPLE_CLASSES[SITE_EXAMPLE_PREFIX])
            continue
        if path.startswith("src/"):
            # The example-compiling project is selected for any source change because of the `<example>` blocks;
            # its compile test stays, and the package's own test projects are narrowed below.
            classes.setdefault(EXAMPLE_COMPILING_TEST_PROJECT, set()).add(FAST_EXAMPLE_CLASSES["src/"])
            package = path.split("/")[1].removesuffix(".csproj")
            projects = list(TEST_PROJECTS.get(package, ()))
            if not path.endswith(".cs"):
                whole.update(projects)
                continue
            stem = name.split(".", 1)[0]
            matched = {
                project: [test for test in known(project) if test.startswith(stem) and test != stem]
                for project in projects
            }
            matched = {project: tests for project, tests in matched.items() if tests}
            if not matched:
                whole.update(projects)
            for project, tests in matched.items():
                classes.setdefault(project, set()).update(tests)
            continue
        with contextlib.redirect_stdout(io.StringIO()):
            projects, _ = affected_test_projects([path])
        match = _TEST_CLASS_FILE.match(name)
        # A deleted test file names a class that no longer exists; a filter on it would run zero tests.
        if path.startswith("tests/") and match and len(projects) == 1 and (root / path).is_file():
            classes.setdefault(projects[0], set()).add(match.group("name"))
        else:
            whole.update(projects)
    return FastSelection(
        classes={
            project: tuple(sorted(names)) for project, names in sorted(classes.items()) if project not in whole},
        whole=tuple(sorted(whole)),
    )


def inner_loop_commands(paths: list[str], *, fast: bool = False, root: pathlib.Path = ROOT) -> list[Command]:
    projects, needs_full = affected_test_projects(paths)
    # The E2E suite serves the UI assets embedded by this build. A run
    # that reaches it (a full run, or the E2E project itself) built without
    # them failed every E2E test and buried the real regression in that noise.
    needs_frontend = frontend_changed(paths) or needs_full or UI_TEST_PROJECT in projects
    frontend_flag = () if needs_frontend else ("-p:TraconFrontendEnabled=false",)
    commands = [Command(("dotnet", "build", "Tracon.slnx", "-c", "Release", *frontend_flag))]
    if contract_package_changed(paths):
        # Right after the build, which they pack, and before the test projects: the sample is quicker than the
        # container-backed ones. They do not depend on which projects the selection names.
        commands.extend(contract_sample_commands(contract_sample_version()))
    if needs_full:
        if fast:
            print("⚠️ --fast cannot narrow a full run; the plain inner loop runs instead.")
        print("⚠️ The affected-project map is incomplete; the test selection grew to a full run.")
        return commands + [full_solution_test_command()]
    if fast:
        selection = fast_test_selection(paths, root)
        if selection is not None:
            print(
                "⚡ --fast runs only the test classes named after the changed files; the plain inner loop and "
                "`preflight` still gate the change.")
            selected_projects = sorted(set(selection.whole) | set(selection.classes))
            needs_all_xml = any(
                selects_package_documentation_tests(project, [f"*.{name}" for name in names])
                for project, names in selection.classes.items()
            ) or any(project in PACKAGE_DOCUMENTATION_TEST_CLASSES for project in selection.whole)
            if selected_projects and len(selected_projects) <= 4 and not contract_package_changed(paths) and not needs_all_xml:
                commands = [
                    Command(("dotnet", "build", f"tests/{project}/{project}.csproj", "-c", "Release", *frontend_flag))
                    for project in selected_projects
                ]
            narrowed = [
                command
                for project, names in selection.classes.items()
                for command in test_commands(project, [f"*.{name}" for name in names], root=root)
            ]
            return commands + [_dotnet_test_project(project) for project in selection.whole] + narrowed
    return commands + [_dotnet_test_project(project) for project in projects]


def generation_commands(extension: Extension = PUBLIC) -> list[Command]:
    """Regenerate the committed generated files whose freshness CI checks.

    Measured (October 2026): 11 of 42 red closing runs stopped at
    `build-agent-map.mjs --check` - the map was edited around but never
    regenerated. That is a forgetting class: a check can only report it, a
    generator removes it. CI keeps checking the same files (`ci.yml` runs
    `build-agent-map.mjs --check`), so a
    regenerated file that was never committed is still caught there.

    The agent map reads the release-notes pages (`reference/changelog.md`, `reference/releases/`),
    which are generated from CHANGELOG.md and ignored by git. On a fresh worktree they do not
    exist, so the map was written without them and differed from the committed one; CI builds
    them first for the same reason. The changelog build needs no npm dependency.
    """
    return [
        *extension.generation,
        Command(("node", "docs-site/scripts/build-changelog.mjs")),
        Command(("node", "docs-site/scripts/build-agent-map.mjs")),
    ]


READ_ONLY_FAST_GROUP = "read-only-fast"
READ_ONLY_GROUP = "read-only"


def read_only_commands(
    base: str,
    extension: Extension = PUBLIC,
    *,
    paths: Sequence[str] | None = None,
    all_scripts: bool = False,
    closing_phase: Sequence[int] | None = None,
    include_remote_state: bool = True,
) -> list[Command]:
    """Two-stage read-only checks: fast local checks fail immediately before network and test suites."""
    fast = [
        Command(("python3", extension.program, "scan")),
        *(extension.fast_after_scan(base, closing_phase) if extension.fast_after_scan else ()),
    ]
    slow = [
        *extension.after_scan(base),
        *(extension.slow_after_scan(base, paths, all_scripts) if extension.slow_after_scan else ()),
    ]
    if include_remote_state:
        # Reads the remote: the last release tag's packages and the last CI run.
        slow.append(Command(("python3", extension.program, "remote-state")))
    if all_scripts or public_script_tests_needed(paths):
        slow.append(Command(("python3", "scripts/py_test_runner.py", "-s", "scripts")))
    if all_scripts or tracon_client_tests_needed(paths):
        slow.append(Command(("npm", "test"), NPM_CLIENT_PACKAGE_DIR))
    return [
        *(dataclasses.replace(command, group=READ_ONLY_FAST_GROUP) for command in fast),
        *(dataclasses.replace(command, group=READ_ONLY_GROUP) for command in slow),
    ]


def preflight_commands(
    base: str,
    *,
    site: bool = False,
    extension: Extension = PUBLIC,
    paths: Sequence[str] | None = None,
    all_scripts: bool = False,
    closing_phase: Sequence[int] | None = None,
    include_remote_state: bool = False,
) -> list[Command]:
    """The cheap part of the closing gate, as one run of a few minutes: everything but the heavy test lanes.

    Keeps going after a red and lists every red at once. When green, writes a working-tree receipt so
    an immediate `close` on the same unchanged tree skips the already-verified steps. Network-only
    `remote-state` is omitted by default in preflight and always runs in `close`.
    """
    commands = [
        *generation_commands(extension),
        *read_only_commands(
            base, extension, paths=paths, all_scripts=all_scripts, closing_phase=closing_phase,
            include_remote_state=include_remote_state),
        # With the frontend: its type check and its unit tests run inside this build.
        Command(("dotnet", "build", "Tracon.slnx", "-c", "Release")),
    ]
    if site:
        commands.append(Command(("npm", "run", "check"), ROOT / "docs-site"))
    commands.extend(command for command in staged_test_commands() if command.group != HEAVY_TEST_GROUP)
    return commands


def closing_commands(
    base: str,
    *,
    site: bool = True,
    performance: bool = True,
    extension: Extension = PUBLIC,
    contract_sample: bool = False,
    paths: Sequence[str] | None = None,
    all_scripts: bool = False,
    closing_phase: Sequence[int] | None = None,
    full_format: bool = False,
    reuse_preflight: bool = False,
    include_generation: bool = True,
) -> list[Command]:
    # Cheapest first; the heavy test lanes are the most expensive step and run LAST.
    # When `reuse_preflight` is True, the caller already verified an exact tree-hash receipt from
    # a green `preflight` run on the same unchanged tree, so only the delta steps run.
    commands: list[Command] = []
    if not reuse_preflight:
        if include_generation:
            commands.extend(generation_commands(extension))
        commands.extend(
            read_only_commands(
                base, extension, paths=paths, all_scripts=all_scripts, closing_phase=closing_phase,
                include_remote_state=True)
        )
    # A cached restore is a no-op and never re-runs the NuGet audit, so
    # an advisory published after the last restore stayed invisible here while
    # CI's cold checkout turned it into NU1902/NU1903 (a warning-as-error).
    # `--force` re-evaluates every project (~3 s measured).
    commands.append(Command(("dotnet", "restore", "Tracon.slnx", "--force")))
    if reuse_preflight:
        # Preflight omits network-only `remote-state`; the closing gate always verifies it.
        commands.append(Command(("python3", extension.program, "remote-state")))
    if not reuse_preflight:
        commands.append(Command(("dotnet", "build", "Tracon.slnx", "-c", "Release")))
    # TraconSkipCleanWorkingTreeCheck: this pack validates the
    # PACKAGING CONTRACT (README, icon) during iteration - it is not
    # a release candidate, so it must still work on an uncommitted tree.
    commands.append(Command((
        "dotnet", "pack", "Tracon.slnx", "-c", "Release", "--no-build",
        "-p:TraconSkipCleanWorkingTreeCheck=true")))
    # Path-triggered like `perf`: only a change to the contract package or to the abstractions it is built on can move the
    # sample store's result.
    if contract_sample:
        commands.extend(contract_sample_commands(contract_sample_version()))
    commands.append(Command(("python3", "scripts/build_evidence_samples.py")))
    if site:
        commands.append(Command(("npm", "run", "check"), ROOT / "docs-site"))
    fmt = format_command(paths, full=full_format)
    if fmt is not None:
        commands.append(fmt)
    if performance:
        commands.append(Command(("python3", "scripts/gate.py", "perf")))
    if reuse_preflight:
        commands.extend(command for command in staged_test_commands() if command.group == HEAVY_TEST_GROUP)
    else:
        commands.extend(staged_test_commands())
    return commands


def test_commands(
    project: str,
    patterns: Sequence[str],
    framework: str | None = None,
    *,
    root: pathlib.Path = ROOT,
    environ: Mapping[str, str] = os.environ,
) -> list[Command]:
    """One filtered run per framework leg; `framework` narrows a multi-targeted project to one."""
    return [
        Command((str(output / project), "--filter-class", *patterns))
        for output in test_output_directories(project, framework, root=root, environ=environ)
    ]


# Test classes that read the XML documentation of the packable projects from `artifacts/bin`, by test project. The
# documentation is written by a build of those projects. A run on a tree where only the test project was built
# (`dotnet build tests/Tracon.Core.UnitTests`) failed `Every_registration_entry_point_shows_a_worked_example` with
# "No XML documentation was found": a missing prerequisite that reads like a defect in the examples.
PACKAGE_DOCUMENTATION_TEST_CLASSES: dict[str, tuple[str, ...]] = {
    "Tracon.Core.UnitTests": ("Tracon.Core.UnitTests.Architecture.CapabilityExampleTests",),
}
# The framework leg whose documentation those tests read; `CapabilityExampleTests.ReadTargetFramework` names the same.
PACKAGE_DOCUMENTATION_FRAMEWORK = "net10.0"
# A registration entry point as the tracked public API writes it: a member of the builder, or an `Add`/`Use`/`Map`
# extension method. Wider than the test's own reader (any receiver counts), so a package the test reads is never missed;
# a package only this pattern finds merely has to be built too.
_REGISTRATION_ENTRY_POINT = re.compile(
    r"^(?:Tracon\.ITraconBuilder\.|~?static [A-Za-z0-9_.]+\.(?:Add|Use|Map)[A-Za-z0-9_]*(?:<[^(]*>)?\(this )")

# Exit code of `test` when a prerequisite of the selected tests is missing; 1 stays for a failed run and 2 for a usage error.
PREREQUISITE_MISSING_EXIT_CODE = 3


def selects_package_documentation_tests(project: str, patterns: Sequence[str]) -> bool:
    """True if a `--class` selection can reach a test class that reads the packages' XML documentation."""
    return any(
        fnmatch.fnmatchcase(name, pattern)
        for name in PACKAGE_DOCUMENTATION_TEST_CLASSES.get(project, ())
        for pattern in patterns)


def missing_package_documentation(root: pathlib.Path = ROOT) -> list[str]:
    """The packages that declare a registration entry point and have no built XML documentation file."""
    missing: list[str] = []
    source = root / "src"
    if not source.is_dir():
        return missing
    for directory in sorted(source.iterdir()):
        files = [directory / name for name in ("PublicAPI.Shipped.txt", "PublicAPI.Unshipped.txt")]
        if not any(
                _REGISTRATION_ENTRY_POINT.match(line)
                for file in files if file.is_file()
                for line in file.read_text(encoding="utf-8").splitlines()):
            continue
        documentation = (root / "artifacts" / "bin" / directory.name
                         / f"release_{PACKAGE_DOCUMENTATION_FRAMEWORK}" / f"{directory.name}.xml")
        if not documentation.is_file():
            missing.append(directory.name)
    return missing
