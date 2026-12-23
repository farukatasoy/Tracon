"""The test project catalogue: affected-project mapping, target frameworks and installed runtimes."""
from __future__ import annotations

import dataclasses
import os
import pathlib
import platform
import re
import subprocess
import time
from collections.abc import Iterable, Mapping, Sequence
from typing import TYPE_CHECKING

from .commands import (
    Command,
)
from .constants import (
    ARTIFACTS,
    ROOT,
    TEST_MAX_CPU_COUNT,
    TEST_RESULTS_DIRECTORY,
)

if TYPE_CHECKING:
    from .commands import (
        Runner,
    )


# src/Tracon.Providers.Shared and tests/Shared/Providers are linked into all four provider
# test projects at once (<Compile Include>); the blast radius is exactly these four.
PROVIDER_TEST_PROJECTS: tuple[str, ...] = (
    "Tracon.OpenAI.UnitTests",
    "Tracon.Anthropic.UnitTests",
    "Tracon.Google.UnitTests",
    "Tracon.Azure.UnitTests",
)

# tests/Shared/Upgrade is the source of the upgrade gate; it is linked into the integration
# projects of the three SQL providers and (for the data files) into Sql.Shared.UnitTests.
UPGRADE_GATE_TEST_PROJECTS: tuple[str, ...] = (
    "Tracon.Sqlite.IntegrationTests",
    "Tracon.PostgreSql.IntegrationTests",
    "Tracon.SqlServer.IntegrationTests",
    "Tracon.Sql.Shared.UnitTests",
)

TEST_PROJECTS: dict[str, tuple[str, ...]] = {
    # Tracon.Sql.Shared.UnitTests is selected here too: the two cases the registration parity
    # gate (SqlProviderRegistrationParityTests) catches -- a new store forgotten in all three
    # providers at once, and an Auditing* decorator added only to AddTracon -- are born
    # only from a Core/Abstractions change.
    "Tracon.Abstractions": ("Tracon.Core.UnitTests", "Tracon.Sql.Shared.UnitTests", "Tracon.PackageOptions.UnitTests"),
    "Tracon.Core": (
        "Tracon.Core.UnitTests", "Tracon.AspNetCore.FunctionalTests", "Tracon.Sql.Shared.UnitTests",
        "Tracon.PackageOptions.UnitTests"),
    "Tracon.Generators": ("Tracon.Generators.UnitTests",),
    "Tracon.InternalAnalyzers": ("Tracon.Generators.UnitTests",),
    # The shared gates of the three SQL providers (registration parity, migration parity,
    # SQL text snapshot) live in Tracon.Sql.Shared.UnitTests. If a change that touches a single
    # Use* file does not select them too, drift shows up only in the full run.
    # The two-node acceptance set runs on both server providers; when the query of one provider
    # (counter upsert, lease, cancellation request) changes, it is selected too. Tracon.Sqlite is not
    # selected: SQLite is not in this set.
    "Tracon.PostgreSql": (
        "Tracon.PostgreSql.IntegrationTests", "Tracon.Sql.Shared.UnitTests", "Tracon.TwoNode.IntegrationTests",
        "Tracon.PackageOptions.UnitTests"),
    "Tracon.SqlServer": (
        "Tracon.SqlServer.IntegrationTests", "Tracon.Sql.Shared.UnitTests", "Tracon.TwoNode.IntegrationTests",
        "Tracon.PackageOptions.UnitTests"),
    "Tracon.Sqlite": ("Tracon.Sqlite.IntegrationTests", "Tracon.Sql.Shared.UnitTests", "Tracon.PackageOptions.UnitTests"),
    "Tracon.OpenAI": ("Tracon.OpenAI.UnitTests", "Tracon.Generators.UnitTests", "Tracon.PackageOptions.UnitTests"),
    "Tracon.Anthropic": ("Tracon.Anthropic.UnitTests", "Tracon.PackageOptions.UnitTests"),
    "Tracon.Google": ("Tracon.Google.UnitTests", "Tracon.PackageOptions.UnitTests"),
    "Tracon.Azure": ("Tracon.Azure.UnitTests", "Tracon.PackageOptions.UnitTests"),
    # The guard runs inside the model pipeline of a real host: the functional project proves the seam.
    "Tracon.Azure.ContentSafety": (
        "Tracon.Azure.ContentSafety.UnitTests", "Tracon.AspNetCore.FunctionalTests", "Tracon.PackageOptions.UnitTests"),
    # NOT a package: shared source compiled into the four provider packages.
    # Without an entry here it would fall back to the full run; but the full blast radius is these
    # four projects and the PackageOptions project, which drives the provider option sections
    # through the real container.
    "Tracon.Providers.Shared": (*PROVIDER_TEST_PROJECTS, "Tracon.PackageOptions.UnitTests"),
    # NOT a package; shared source compiled into the two packages that use the OpenAI
    # client library (Tracon.OpenAI, Tracon.Azure).
    "Tracon.OpenAI.Shared": ("Tracon.OpenAI.UnitTests", "Tracon.Azure.UnitTests"),
    "Tracon.Voice": ("Tracon.Voice.UnitTests", "Tracon.PackageOptions.UnitTests"),
    "Tracon.Mcp": ("Tracon.Mcp.UnitTests", "Tracon.PackageOptions.UnitTests"),
    "Tracon.Workflows": ("Tracon.Workflows.UnitTests", "Tracon.PackageOptions.UnitTests"),
    # AG-UI shares it: turn setup (AgentTurnService) lives in AspNetCore, so a change there selects the AG-UI tests too.
    "Tracon.AspNetCore": ("Tracon.AspNetCore.FunctionalTests", "Tracon.AGUI.FunctionalTests"),
    "Tracon.AGUI": ("Tracon.AGUI.FunctionalTests",),
    "Tracon.UI": ("Tracon.Ui.E2ETests",),
    "Tracon.Testing": ("Tracon.Testing.UnitTests",),
    # The shipped contract package: its own unit tests and every project that derives
    # the contract (the in-memory stores in Core, the provider options contract in the four
    # providers, the store contracts in the three SQL providers). While it was missing from
    # this map every change widened to the full run (2026-10-13).
    "Tracon.Testing.Contracts.Xunit": (
        "Tracon.Testing.Contracts.Xunit.UnitTests", "Tracon.Core.UnitTests",
        *PROVIDER_TEST_PROJECTS,
        "Tracon.PostgreSql.IntegrationTests", "Tracon.SqlServer.IntegrationTests",
        "Tracon.Sqlite.IntegrationTests"),
    # NOT a package: shared source compiled into the three SQL packages.
    "Tracon.Sql.Shared": (
        "Tracon.Sql.Shared.UnitTests", "Tracon.PostgreSql.IntegrationTests",
        "Tracon.SqlServer.IntegrationTests", "Tracon.Sqlite.IntegrationTests",
        "Tracon.PackageOptions.UnitTests"),
    "Tracon.Client": ("Tracon.Client.UnitTests",),
    # The tool's database commands are proven against real servers in the two server provider projects, and the two-node
    # acceptance set runs the tool as a process of its own; the three need Docker. Its own functional project does not,
    # and runs on every leg.
    "Tracon.Cli": (
        "Tracon.Cli.FunctionalTests", "Tracon.PostgreSql.IntegrationTests", "Tracon.SqlServer.IntegrationTests",
        "Tracon.TwoNode.IntegrationTests"),
}


# Every src/ change reaches this project, whatever the package: its
# ExampleExtractor enumerates src/**/*.cs and COMPILES every <example> block it
# finds, so an XML doc comment added anywhere under src/ can break it. Measured
# escape: a change was caught only by the full solution test run, not by
# Tracon.Core.UnitTests alone - the inner loop selected Core.UnitTests +
# AspNetCore.FunctionalTests and never ran the project that actually failed.
# Costs 2.4 s measured (2026-09-04 per-project profile).
EXAMPLE_COMPILING_TEST_PROJECT = "Tracon.Generators.UnitTests"

# The only test project that needs the UI built into the solution: it serves
# the embedded assets and waits for pages a UI-less build never ships.
UI_TEST_PROJECT = "Tracon.Ui.E2ETests"

# A sample directory the solution really tests, and the project that tests it
# (via ProjectReference). Measured escape: a sixth embedding point,
# samples/Tracon.Embedded, fell behind, and `inner-loop` selected NO test
# project at all for a samples/ change.
SAMPLE_TEST_PROJECTS: dict[str, str] = {
    "Tracon.Embedded": "Tracon.Embedded.Tests",
}

# These ship as consumer-facing samples but are NOT in Tracon.slnx: they
# compile against packed NuGet packages, so no closing-gate test run covers
# them. Only `gate.py release` (release_extension_samples.py) does. Saying so out
# loud beats selecting nothing silently. One exception: a change to the contract
# package also runs the file store sample against a pack of it (below).
RELEASE_ONLY_SAMPLE_PREFIX = "samples/Tracon.Samples."


# -----------------------------------------------------------------------------
# The contract package against the sample store
#
# samples/Tracon.Samples.FileRunStore.Tests takes Tracon.Testing.Contracts.Xunit
# as a PACKAGE (a version override), and the sample sits in no solution. A contract
# case added under src/ therefore reached it only in the release rehearsal: a
# change that added eight cases to the run store contract broke the sample and
# `inner-loop` stayed green.
#
# When the changed paths include the contract package or the abstractions package, `inner-loop` and `close`
# pack it, and what it needs, under a throwaway version into a feed of this run,
# restore the sample from that feed and run its tests. Measured: about 12.5 s
# (two packs 2 s, restore 0.8 s, 206 tests 9.7 s).
#
# - The pack is `--no-build`: it packs the tree the step before just built, so no
#   second build of the shared outputs happens. Measured: a build of
#   Tracon.Abstractions under another version recompiles it, and so does the next
#   build under the default one. The version names the nuspec only.
# - The feed, the package folder and a generated NuGet.config live in ONE work
#   directory that is removed before the run and again after it, green or red.
#   The sample's own NuGet.config points at the shared development feed, where a
#   version that already sits in the global cache is never restored again.
# - The developer's global package cache is a read-only FALLBACK folder: the
#   third-party packages come from it, the throwaway Tracon packages are
#   extracted into the work directory and leave with it.
# -----------------------------------------------------------------------------

CONTRACT_PACKAGE = "Tracon.Testing.Contracts.Xunit"
CONTRACT_SAMPLE_PROJECT = "samples/Tracon.Samples.FileRunStore.Tests/Tracon.Samples.FileRunStore.Tests.csproj"
CONTRACT_SAMPLE_DIRECTORY = ARTIFACTS / "contract-sample"
CONTRACT_SAMPLE_FEED_KEY = "tracon-contract-sample"
_PROJECT_REFERENCE_PATTERN = re.compile(r'<ProjectReference\s+Include="(?P<path>[^"]+)"')


# The contract package and the package it is built on: a member added to or changed in Tracon.Abstractions (the
# signature of an `IRunStore` member) breaks the sample store exactly as a case added to the suite does.
CONTRACT_SAMPLE_TRIGGER_PREFIXES = (f"src/{CONTRACT_PACKAGE}/", "src/Tracon.Abstractions/")


def contract_package_changed(paths: Iterable[str]) -> bool:
    """True if any changed path is under the contract package's or the abstractions package's directory (not a
    sibling that shares the prefix)."""
    return any(path.startswith(CONTRACT_SAMPLE_TRIGGER_PREFIXES) for path in paths)


def contract_sample_packages(
    root: pathlib.Path = ROOT, contract_package: str = CONTRACT_PACKAGE,
) -> tuple[str, ...]:
    """The packages the temporary feed must hold: the contract package and its project references, dependencies first.

    Read from the project files, so a reference the contract package gains later is packed without an edit here."""
    ordered: list[str] = []

    def visit(package: str, trail: tuple[str, ...]) -> None:
        if package in ordered:
            return
        if package in trail:
            raise ValueError(f"project reference cycle: {' -> '.join((*trail, package))}")
        project = root / "src" / package / f"{package}.csproj"
        for match in _PROJECT_REFERENCE_PATTERN.finditer(project.read_text(encoding="utf-8")):
            visit(pathlib.PurePosixPath(match.group("path").replace("\\", "/")).stem, (*trail, package))
        ordered.append(package)

    visit(contract_package, ())
    return tuple(ordered)


def contract_sample_version() -> str:
    """A version of this run only. `0.0.0` sorts below every published version, so it can never be mistaken for one."""
    return f"0.0.0-contract-sample.{int(time.time())}"


def global_packages_folder(environ: Mapping[str, str] = os.environ) -> pathlib.Path:
    """The developer's global package cache: `NUGET_PACKAGES` when set, else the NuGet default location."""
    configured = environ.get("NUGET_PACKAGES", "").strip()
    return pathlib.Path(configured) if configured else pathlib.Path.home() / ".nuget" / "packages"


def _path_argument(path: pathlib.Path) -> str:
    """A path as the commands name it: relative to the repository root when it sits under it."""
    try:
        return path.relative_to(ROOT).as_posix()
    except ValueError:
        return str(path)


def contract_sample_commands(
    version: str,
    *,
    work: pathlib.Path = CONTRACT_SAMPLE_DIRECTORY,
    global_packages: pathlib.Path | None = None,
) -> list[Command]:
    """Pack the contract package and what it needs, restore the sample from that feed, run the sample's tests.

    They need the build that ran before them (`--no-build`) and the work directory `prepare_contract_sample` writes."""
    feed = _path_argument(work / "feed")
    cache = global_packages_folder() if global_packages is None else global_packages
    # A missing cache is not an error: the restore then downloads what it needs into the work directory.
    fallback = (f"-p:RestoreAdditionalProjectFallbackFolders={cache}",) if cache.is_dir() else ()
    sample_version = f"-p:TraconSamplePackageVersion={version}"
    commands = [
        Command((
            "dotnet", "pack", f"src/{package}/{package}.csproj", "-c", "Release", "--no-build", "-o", feed,
            f"-p:MinVerVersionOverride={version}",
            # An uncommitted tree is what the inner loop has; the pack of `close` already checks the packaging contract.
            "-p:TraconSkipCleanWorkingTreeCheck=true"))
        for package in contract_sample_packages()
    ]
    commands.append(Command((
        "dotnet", "restore", CONTRACT_SAMPLE_PROJECT,
        "--configfile", _path_argument(work / "NuGet.config"), "--packages", _path_argument(work / "packages"),
        sample_version, *fallback)))
    # `--no-restore`: a second restore would read the sample's own NuGet.config and float to another version.
    commands.append(Command((
        "dotnet", "test", "--project", CONTRACT_SAMPLE_PROJECT, "-c", "Release", "--no-restore", sample_version)))
    return commands


# -----------------------------------------------------------------------------
# Test framework matrix
#
# A representative set of test projects runs on every framework the packages
# ship; the rest stays on net10.0. The set and the framework list live in ONE
# place, tests/Directory.Build.props, and are read from there - a second copy
# here would drift the first time the set changes. A multi-targeted project's
# output moves from artifacts/bin/<P>/release/ to release_<tfm>/, so every path
# this script builds to a test executable or a TRX goes through these helpers.
# -----------------------------------------------------------------------------

TESTS_BUILD_PROPS = pathlib.PurePath("tests", "Directory.Build.props")
TEST_FRAMEWORKS_ENV = "TraconTestTargetFrameworks"
_TEST_FRAMEWORKS_PROPERTY = re.compile(
    r"<TraconTestTargetFrameworks\b[^>]*>(?P<value>[^<]+)</TraconTestTargetFrameworks>")
_SINGLE_TEST_FRAMEWORK_PROPERTY = re.compile(r"<TargetFramework\b[^>]*>(?P<value>[^<]+)</TargetFramework>")
_MULTI_TARGET_PROPERTY = re.compile(
    r"<TraconMultiTargetTest\b(?P<condition>[^>]*)>true</TraconMultiTargetTest>", re.DOTALL)
_PROJECT_NAME_CONDITION = re.compile(r"'\$\(MSBuildProjectName\)'\s*==\s*'(?P<name>[^']+)'")


def _tests_build_props(root: pathlib.Path) -> str:
    return (root / TESTS_BUILD_PROPS).read_text(encoding="utf-8")


def test_target_frameworks(
    root: pathlib.Path = ROOT, environ: Mapping[str, str] = os.environ,
) -> tuple[str, ...]:
    """The frameworks a multi-targeted test project builds for.

    An environment variable of the same name wins, exactly as it does for
    MSBuild (environment variables are initial properties) - a run narrowed
    that way must look for the same output directories MSBuild produced."""
    override = environ.get(TEST_FRAMEWORKS_ENV, "").strip()
    if override:
        value = override
    else:
        match = _TEST_FRAMEWORKS_PROPERTY.search(_tests_build_props(root))
        if match is None:
            raise ValueError(f"{TESTS_BUILD_PROPS}: TraconTestTargetFrameworks not found")
        value = match.group("value")
    return tuple(part.strip() for part in value.split(";") if part.strip())


def single_test_target_framework(root: pathlib.Path = ROOT) -> str:
    match = _SINGLE_TEST_FRAMEWORK_PROPERTY.search(_tests_build_props(root))
    if match is None:
        raise ValueError(f"{TESTS_BUILD_PROPS}: single TargetFramework not found")
    return match.group("value").strip()


def multi_target_test_projects(root: pathlib.Path = ROOT) -> tuple[str, ...]:
    match = _MULTI_TARGET_PROPERTY.search(_tests_build_props(root))
    if match is None:
        return ()
    return tuple(found.group("name") for found in _PROJECT_NAME_CONDITION.finditer(match.group("condition")))


def test_output_directories(
    project: str,
    framework: str | None = None,
    *,
    root: pathlib.Path = ROOT,
    environ: Mapping[str, str] = os.environ,
) -> list[pathlib.Path]:
    """Every output directory a test project's executable lands in.

    🚨 Resolved from the DECLARED frameworks, never from what exists on disk: a
    project that just became multi-targeted still has a stale release/ folder
    from its last single-framework build, and running that binary would report
    on code that no longer exists."""
    project_bin = root / "artifacts" / "bin" / project
    if project in multi_target_test_projects(root):
        frameworks = test_target_frameworks(root, environ)
        if framework is not None:
            if framework not in frameworks:
                raise ValueError(f"{project} is not built for {framework} (built for: {', '.join(frameworks)})")
            frameworks = (framework,)
        return [project_bin / f"release_{name}" for name in frameworks]

    only = single_test_target_framework(root)
    if framework is not None and framework != only:
        raise ValueError(f"{project} is built only for {only}; the multi-TFM set lives in {TESTS_BUILD_PROPS}")
    return [project_bin / "release"]


def _runtime_majors_in(directory: pathlib.Path) -> set[int]:
    majors: set[int] = set()
    if directory.is_dir():
        for child in directory.iterdir():
            head = child.name.split(".", 1)[0]
            if child.is_dir() and head.isdigit():
                majors.add(int(head))
    return majors


_APPHOST_ARCHITECTURES = {"arm64": "arm64", "aarch64": "arm64", "x86_64": "x64", "amd64": "x64"}
DOTNET_INSTALL_LOCATION_DIR = pathlib.Path("/etc/dotnet")
_DEFAULT_GLOBAL_DOTNET_ROOT = {"Darwin": "/usr/local/share/dotnet", "Linux": "/usr/share/dotnet"}


def _apphost_architecture(machine: str | None = None) -> str | None:
    return _APPHOST_ARCHITECTURES.get((machine or platform.machine()).lower())


def _apphost_dotnet_root(environ: Mapping[str, str], machine: str | None = None) -> str:
    """The root the apphost reads first: DOTNET_ROOT_<ARCH> wins over DOTNET_ROOT."""
    architecture = _apphost_architecture(machine)
    keys = ((f"DOTNET_ROOT_{architecture.upper()}",) if architecture else ()) + ("DOTNET_ROOT",)
    for key in keys:
        value = environ.get(key, "").strip()
        if value:
            return value
    return ""


def _global_dotnet_root(
    system: str | None = None,
    machine: str | None = None,
    install_location_dir: pathlib.Path = DOTNET_INSTALL_LOCATION_DIR,
) -> str | None:
    """Where a Unix apphost looks when no DOTNET_ROOT is set.

    Measured (this machine): /etc/dotnet/install_location_arm64 names
    /usr/local/share/dotnet while the plain install_location names .../x64 -
    the architecture-specific file wins. None on Windows (registry-based):
    the caller then falls back to the muxer on PATH."""
    system = system or platform.system()
    if system not in _DEFAULT_GLOBAL_DOTNET_ROOT:
        return None
    architecture = _apphost_architecture(machine)
    names = ((f"install_location_{architecture}",) if architecture else ()) + ("install_location",)
    for name in names:
        try:
            lines = (install_location_dir / name).read_text(encoding="utf-8").splitlines()
        except OSError:
            continue
        if lines and lines[0].strip():
            return lines[0].strip()
    return _DEFAULT_GLOBAL_DOTNET_ROOT[system]


def installed_runtime_majors(
    environ: Mapping[str, str] = os.environ,
    runner: Runner = subprocess.run,
    *,
    system: str | None = None,
    machine: str | None = None,
    install_location_dir: pathlib.Path = DOTNET_INSTALL_LOCATION_DIR,
) -> tuple[str, set[int]] | None:
    """(root, majors) of the Microsoft.NETCore.App runtimes a test apphost can load.

    Measured: `dotnet test` starts each MTP test through its apphost,
    and the apphost resolves the runtime from DOTNET_ROOT_<ARCH> or DOTNET_ROOT,
    then from the GLOBAL install location - never from the `dotnet` muxer that
    happens to be on PATH. A private SDK put first on PATH without DOTNET_ROOT
    would otherwise pass this check while every leg it serves fails."""
    dotnet_root = _apphost_dotnet_root(environ, machine) or _global_dotnet_root(
        system, machine, install_location_dir)
    if dotnet_root:
        shared = pathlib.Path(dotnet_root) / "shared" / "Microsoft.NETCore.App"
        return (dotnet_root, _runtime_majors_in(shared)) if shared.is_dir() else None
    try:
        result = runner(["dotnet", "--list-runtimes"], capture_output=True, text=True, check=False)
    except OSError:
        return None
    if int(result.returncode) != 0:
        return None
    majors: set[int] = set()
    root = "dotnet"
    for line in str(result.stdout).splitlines():
        match = re.match(r"Microsoft\.NETCore\.App (?P<major>\d+)\.\S+ \[(?P<path>[^\]]+)\]", line.strip())
        if match:
            majors.add(int(match.group("major")))
            root = str(pathlib.PurePath(match.group("path")).parent.parent)
    return root, majors


def _missing_frameworks(frameworks: Iterable[str], majors: set[int]) -> list[str]:
    return [
        framework for framework in frameworks
        if int(framework.removeprefix("net").split(".", 1)[0]) not in majors
    ]


def missing_test_runtimes(
    frameworks: Iterable[str],
    *,
    environ: Mapping[str, str] = os.environ,
    runner: Runner = subprocess.run,
    system: str | None = None,
    machine: str | None = None,
    install_location_dir: pathlib.Path = DOTNET_INSTALL_LOCATION_DIR,
) -> list[str]:
    """Frameworks whose runtime the test apphost cannot find.

    Without this a missing runtime surfaces minutes later as a failed
    test leg, and the isolated re-run then calls it a REAL regression. An
    unreadable runtime list blocks nothing: the real command then fails on its
    own, with its own message."""
    found = installed_runtime_majors(
        environ, runner, system=system, machine=machine, install_location_dir=install_location_dir)
    return [] if found is None else _missing_frameworks(frameworks, found[1])


def require_test_runtimes(
    frameworks: Iterable[str],
    *,
    environ: Mapping[str, str] = os.environ,
    runner: Runner = subprocess.run,
    system: str | None = None,
    machine: str | None = None,
    install_location_dir: pathlib.Path = DOTNET_INSTALL_LOCATION_DIR,
    purpose: str = "Multi-TFM test projects",
) -> bool:
    found = installed_runtime_majors(
        environ, runner, system=system, machine=machine, install_location_dir=install_location_dir)
    if found is None:
        return True
    root, majors = found
    missing = _missing_frameworks(frameworks, majors)
    if not missing:
        return True
    print(f"❌ {purpose} need these runtimes: {', '.join(missing)} — not found under `{root}`"
          f" (installed: {', '.join(str(major) for major in sorted(majors)) or 'none'}).")
    print("   The test apphost resolves the runtime from DOTNET_ROOT_<ARCH>/DOTNET_ROOT, or else from the"
          " global install — NOT from the `dotnet` on PATH."
          " Fix: set DOTNET_ROOT to the directory where those runtimes are installed.")
    return False


def _test_target(args: Sequence[str]) -> str:
    """The project or solution a `dotnet test` command targets.

    MTP mode takes the target with `--solution` / `--project`; the first positional
    argument (the old form) is still accepted."""
    for flag in ("--solution", "--project"):
        if flag in args and args.index(flag) + 1 < len(args):
            return args[args.index(flag) + 1]
    return args[2]


def runs_multi_target_tests(commands: Iterable[Command], root: pathlib.Path = ROOT) -> bool:
    """True if a `dotnet test` in `commands` reaches a multi-targeted project."""
    multi = set(multi_target_test_projects(root))
    for command in commands:
        # A filtered run starts the test executable of one framework leg (`artifacts/bin/<Project>/release_<tfm>/`).
        if command.args and pathlib.PurePath(command.args[0]).parent.name.startswith("release_"):
            return True
        if command.args[:2] != ("dotnet", "test") or len(command.args) < 3:
            continue
        target = pathlib.PurePath(_test_target(command.args))
        if target.suffix in (".slnx", ".slnf", ".sln") or target.stem in multi or target.name in multi:
            return True
    return False


CONTRACT_PACKAGE_PREFIX = "src/Tracon.Testing.Contracts.Xunit/"


def contract_package_warning(paths: Iterable[str]) -> str | None:
    """A warning when the shipped contract suite changed, `None` otherwise.

    The sample stores under `samples/Tracon.Samples.*` run that suite and are in no solution, so neither the inner
    loop nor the closing run covers them: a case added to the suite broke one of them while both were green. Only the
    release rehearsal runs them against the packed suite."""
    touched = [path for path in paths if path.startswith(CONTRACT_PACKAGE_PREFIX)]
    if not touched:
        return None
    more = f" (+{len(touched) - 1} more)" if len(touched) > 1 else ""
    return (
        f"⚠️ {touched[0]}{more}: the shipped contract suite also runs in the samples under "
        "samples/Tracon.Samples.*, which are not in the solution, so this run does not cover them. "
        "Run `python3 scripts/gate.py release --dry-run` before you close.")


SITE_EXAMPLE_PREFIX = "docs-site/src/content/"


def affected_test_projects(paths: Iterable[str]) -> tuple[list[str], bool]:
    projects: set[str] = set()
    needs_full = False
    for path in paths:
        if path.startswith("tests/Shared/Providers/"):
            projects.update(PROVIDER_TEST_PROJECTS)
            continue
        if path.startswith("tests/Shared/TargetFramework/"):
            projects.update(multi_target_test_projects())
            continue
        if path.startswith("tests/Shared/Upgrade/"):
            projects.update(UPGRADE_GATE_TEST_PROJECTS)
            continue
        if path.startswith("tests/Shared/"):
            needs_full = True
            continue
        if path.startswith("tests/"):
            match = re.match(r"tests/([^/]+)/", path)
            if match:
                projects.add(match.group(1))
            else:
                # tests/Directory.Build.props and friends reach every test
                # project. This branch used to select NOTHING, silently.
                needs_full = True
            continue
        if path.startswith("src/"):
            projects.add(EXAMPLE_COMPILING_TEST_PROJECT)
            match = re.match(r"src/([^/]+)/", path)
            package = match.group(1).removesuffix(".csproj") if match else ""
            if package in TEST_PROJECTS:
                projects.update(TEST_PROJECTS[package])
            else:
                needs_full = True
        elif path.startswith("samples/"):
            if path.startswith(RELEASE_ONLY_SAMPLE_PREFIX):
                print(
                    f"⚠️ {path}: this sample is not in the solution; only "
                    "`python3 scripts/gate.py release` runs it against the packed release.")
                continue
            match = re.match(r"samples/([^/]+)/", path)
            sample = match.group(1) if match else ""
            if sample in SAMPLE_TEST_PROJECTS:
                projects.add(SAMPLE_TEST_PROJECTS[sample])
        elif path.startswith(SITE_EXAMPLE_PREFIX):
            # The hand-written pages carry C# blocks that the example-compiling project builds; a change to a page
            # alone used to select no test project, and a block that did not compile reached the closing gate.
            projects.add(EXAMPLE_COMPILING_TEST_PROJECT)
        elif path.startswith("packages/") or path.startswith("scripts/"):
            projects.add("Tracon.Client.UnitTests" if path.startswith("packages/") else "Tracon.Core.UnitTests")
    return sorted(projects), needs_full


def _dotnet_test_project(project: str) -> Command:
    return Command((
        "dotnet", "test", "--project", f"tests/{project}/{project}.csproj", "-c", "Release", "--no-build"))


def _trx_test_command(target_flag: str, target: str, parallel_modules: int) -> Command:
    """A `dotnet test` run that writes TRX reports, with the flags every gate test run shares.

    The TRX flags equal those of the CI test steps: a failed test is machine-readable and
    `isolate_failed_tests` can rerun it alone. Measured (2026-09-04): writing TRX stays below the noise of a run
    (557 s with, 561 s without)."""
    return Command((
        "dotnet", "test", target_flag, target, "-c", "Release", "--no-build",
        "--max-parallel-test-modules", str(parallel_modules),
        "--report-trx", "--results-directory", TEST_RESULTS_DIRECTORY,
        "--results-directory-layout", "per-module"))


def full_solution_test_command() -> Command:
    """Run test projects with enough isolation for Docker and package tests.

    A solution test run otherwise starts every test executable at once. The
    concurrent Docker containers, Playwright browser, functional hosts, and
    package fixture can starve each other and turn healthy short deadlines into
    timeouts. Two projects at a time is the measured limit (TEST_MAX_CPU_COUNT):
    three starved each other, two ran green three times once the tests stopped
    sleeping fixed times.

    The closing run does not use this single command any more (see `staged_test_commands`);
    the quick inner loop does, when it cannot name the affected projects.
    """
    return _trx_test_command("--solution", "Tracon.slnx", TEST_MAX_CPU_COUNT)


# The closing test run, in the order it runs:
#   1. Core alone. Its 7 000 tests take about 40 s. MTP picks the module order inside one solution
#      run and does not let a caller choose it (Core started 641 s into a 996 s run once), so a red
#      Core test is only reliably early when Core is a run of its own.
#   2. The light modules, in a solution filter (`FAST_TEST_SOLUTION_FILTER`): about a minute at
#      two modules at a time.
#   3. The heavy modules, in `TEST_MAX_CPU_COUNT` lanes that run beside each other. A lane is a chain
#      of one-module runs, so at most that many heavy modules run at once, as before, and the order is
#      the same every run. The containers start last. An earlier trial that ran the heavy modules
#      right behind a light wave lost 121 SQL Server tests to a starved container (2026-09-04) and its
#      cause was never isolated: this order narrows the exposure and does not prove it away. The
#      acceptance runs of the closing gate are the evidence; if the red returns, a wait for container
#      health between stages 2 and 3 is a separate hypothesis to measure first.
# A red stage ends the run; later stages do not start.
CORE_TEST_PROJECT = "Tracon.Core.UnitTests"
FAST_TEST_SOLUTION_FILTER = "Tracon.fast.slnf"
HEAVY_TEST_GROUP = "heavy-tests"

# Wall seconds of the last full gate (two modules at a time): TwoNode 444, AspNetCore 372, SqlServer 303,
# Package 158, PostgreSql 111, Sqlite 70, E2E 33. Lane a adds up to 780, lane b to 711.
# - SqlServer and TwoNode share a lane: they never run together, by construction. They compete for the
#   container budget of one machine.
# - E2E ends lane a. It starts when lane b has finished, so the browser runs on a quiet machine
#   instead of beside the other heavy modules.
# The number of lanes is `TEST_MAX_CPU_COUNT`.
HEAVY_TEST_LANES: dict[str, tuple[str, ...]] = {
    "a": ("Tracon.TwoNode.IntegrationTests", "Tracon.SqlServer.IntegrationTests", "Tracon.Ui.E2ETests"),
    "b": (
        "Tracon.AspNetCore.FunctionalTests", "Tracon.PostgreSql.IntegrationTests",
        "Tracon.Package.Tests", "Tracon.Sqlite.IntegrationTests"),
}


def staged_test_commands() -> list[Command]:
    """The closing test run: Core alone, then the light modules, then the heavy lanes."""
    commands = [
        _trx_test_command("--project", f"tests/{CORE_TEST_PROJECT}/{CORE_TEST_PROJECT}.csproj", TEST_MAX_CPU_COUNT),
        _trx_test_command("--solution", FAST_TEST_SOLUTION_FILTER, TEST_MAX_CPU_COUNT),
    ]
    for lane, projects in HEAVY_TEST_LANES.items():
        commands.extend(
            dataclasses.replace(
                _trx_test_command("--project", f"tests/{project}/{project}.csproj", 1),
                group=HEAVY_TEST_GROUP, lane=lane)
            for project in projects)
    return commands
