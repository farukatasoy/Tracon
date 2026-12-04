"""Shared loader, fixtures and helpers of the `scripts/gate.py` tests (the `gate_*_test.py` modules).

Not a test module itself: its name does not match `*_test.py`, so discovery imports it only through the test modules.
"""
from __future__ import annotations

import contextlib
import dataclasses
import datetime
import gzip
import importlib.util
import io
import json
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import threading
import time
import types
import unittest
import xml.etree.ElementTree as ElementTree
import zipfile
from unittest import mock

ROOT = pathlib.Path(__file__).resolve().parent.parent
# One `gate` module per process (the facade over `gate_lib`): reuse it when another test module
# loaded it first.
if str(ROOT / "scripts") not in sys.path:
    sys.path.insert(0, str(ROOT / "scripts"))
gate = importlib.import_module("gate")


# The licence text a fake package root and a fake package both carry; the gate compares the two byte for byte.
FAKE_LICENSE_TEXT = "MIT License\n\nCopyright (c) test\n"


def _write_src_build_props(root: pathlib.Path, frameworks: str = "net10.0") -> None:
    """Writes the default TFM list of the packages; `_target_frameworks` reads it from here.
    It also writes the root `LICENSE.md`, because every fake repository needs one the packages can match."""
    root.mkdir(parents=True, exist_ok=True)
    # Bytes, not text: a text-mode write turns "\n" into "\r\n" on Windows, and the gate compares this file with the
    # packed copy byte for byte.
    (root / "LICENSE.md").write_bytes(FAKE_LICENSE_TEXT.encode("utf-8"))
    props = root / "src" / "Directory.Build.props"
    props.parent.mkdir(parents=True, exist_ok=True)
    props.write_text(
        f"<Project><PropertyGroup><TargetFrameworks>{frameworks}</TargetFrameworks></PropertyGroup></Project>\n",
        encoding="utf-8")


def _ci_jobs(text: str) -> dict[str, dict]:
    """The jobs of `ci.yml`: {name: {"if": value | None, "needs": [jobs]}}. No YAML library is needed.

    A block-style `if: >-` value is gathered from the more deeply indented lines that follow.
    """
    jobs: dict[str, dict] = {}
    current = None
    inside = False
    block_if = False
    for line in text.splitlines():
        if re.match(r"^jobs:\s*$", line):
            inside = True
            continue
        if not inside:
            continue
        if block_if:
            if not line.strip() or re.match(r"^ {5,}", line):
                jobs[current]["if"] = f"{jobs[current]['if']} {line.strip()}".strip()
                continue
            block_if = False
        job_line = re.match(r"^  ([A-Za-z0-9_-]+):\s*$", line)
        if job_line:
            current = job_line.group(1)
            jobs[current] = {"if": None, "needs": []}
            continue
        if current is None:
            continue
        prop = re.match(r"^    (if|needs):\s*(.*?)\s*$", line)
        if not prop:
            continue
        if prop.group(1) == "if":
            block_if = re.fullmatch(r"[|>][+-]?", prop.group(2)) is not None
            jobs[current]["if"] = "" if block_if else prop.group(2)
        else:
            jobs[current]["needs"] = [name for name in re.findall(r"[A-Za-z0-9_-]+", prop.group(2))]
    return jobs


CANONICAL_REPO_CONDITION = "github.repository == 'farukatasoy/Tracon'"
# When one of these functions sits in a job-level `if:`, a skipped dependency does not skip the job.
STATUS_FUNCTION = re.compile(r"\b(?:always|failure|cancelled)\(\)")


def _unguarded_jobs(jobs: dict[str, dict]) -> list[str]:
    """Jobs that could run on forks or other repositories, with the reason.

    The condition sits ONLY in `build`; every other job depends on it (directly or through a chain)
    with `needs`, and a skipped dependency skips them too. A status function breaks that chain:
    such a job must carry the repository condition itself. So must a job that has no chain to `build`
    at all (the tag run skips `build`, and the job that writes the release page must still run there).
    """
    problems = []
    for name, job in jobs.items():
        if name == "build":
            continue
        pending, visited = [name], set()
        while pending:
            current = pending.pop()
            if current in visited:
                continue
            visited.add(current)
            pending.extend(jobs[current]["needs"])
        condition = job["if"] or ""
        if "build" not in visited and (CANONICAL_REPO_CONDITION not in condition or "||" in condition):
            problems.append(f"`{name}` job does not depend on `build` and does not carry the repository condition itself")
        # A condition joined with `||` bypasses the guard: `always() || <condition>` is true in every repository.
        if STATUS_FUNCTION.search(condition) and (CANONICAL_REPO_CONDITION not in condition or "||" in condition):
            problems.append(
                f"`{name}` job's `if:` carries a status function; the `needs` chain may not skip it, "
                "so it must carry the repository condition itself")
    return problems


# The jobs of `ci.yml` inherit the repository condition through `build` (`_unguarded_jobs`). Every job of a
# workflow file that is not chained to it -- the weekly fuzz, the SDK conformance job -- must carry the condition itself.
# A workflow whose jobs are all pinned to another repository (`_pinned_to_another_repository`) is not a workflow of this tree.
UNCHAINED_EXCLUDED_FILES = {"ci.yml"}

_REPOSITORY_PIN = re.compile(r"github\.repository\s*==\s*'([^']+)'")


def _pinned_to_another_repository(jobs: dict[str, dict]) -> bool:
    """True when every job names a repository in its `if:` and none of them is the canonical one.

    Such a workflow never runs in this repository and the published tree does not receive it, so the check that a job
    cannot run on a fork has nothing to say about it. The rule reads the pin the file carries; no test that ships
    writes the file name of a private workflow.
    """
    pins = [_REPOSITORY_PIN.findall(job["if"] or "") for job in jobs.values()]
    return bool(pins) and all(found and all(f"github.repository == '{name}'" != CANONICAL_REPO_CONDITION for name in found) for found in pins)


def _unchained_workflow_files(workflows: pathlib.Path) -> list[pathlib.Path]:
    """The workflow files of this tree whose jobs have to carry the canonical repository condition themselves."""
    return sorted(
        path for path in workflows.glob("*.yml")
        if path.name not in UNCHAINED_EXCLUDED_FILES
        and not _pinned_to_another_repository(_ci_jobs(path.read_text(encoding="utf-8"))))


def _unchained_unguarded_jobs(jobs: dict[str, dict]) -> list[str]:
    """Jobs that do not carry the repository condition themselves. `||` bypasses the guard: it is true in every repository."""
    problems = []
    for name, job in jobs.items():
        condition = job["if"] or ""
        if CANONICAL_REPO_CONDITION not in condition or "||" in condition:
            problems.append(f"`{name}` job does not carry the canonical repository condition itself")
    return problems



def _job_block(text: str, name: str) -> str:
    """The lines of job `ad`: from its two-space-indented job header up to the next job header."""
    lines = text.splitlines()
    start = next(i for i, line in enumerate(lines) if re.match(rf"^  {re.escape(name)}:\s*$", line))
    son = next(
        (i for i in range(start + 1, len(lines)) if re.match(r"^  [A-Za-z0-9_-]+:\s*$", lines[i])),
        len(lines))
    return "\n".join(lines[start:son])


def _matrix_entries(block: str) -> list[dict[str, str]]:
    """The `include:` entries of a job: [{key: value}]. Comment lines and quotes are dropped."""
    entries: list[dict[str, str]] = []
    inside = False
    for line in block.splitlines():
        if re.match(r"^\s+include:\s*$", line):
            inside = True
            continue
        if not inside or not line.strip() or line.lstrip().startswith("#"):
            continue
        if not re.match(r"^ {10,}", line):
            break
        entry = re.match(r"^\s*(-\s+)?([A-Za-z_][\w-]*):\s*(.*?)\s*$", line)
        if not entry:
            continue
        value = entry.group(3)
        value = value[1:-1] if len(value) >= 2 and value[0] == value[-1] and value[0] in "'\"" else value
        if entry.group(1):
            entries.append({})
        entries[-1][entry.group(2)] = value
    return entries


def _matrix_link_problems(text: str, default_image: dict[str, str]) -> list[str]:
    """Whether the name, environment variable and image of the platform legs are tied to each other.

    A leg is only a set of environment variables. When the tie breaks (a typo, a deleted key, a wrong image)
    the leg runs with the default image and stays green without testing the version its name claims.
    """
    problems = []
    for job_name in ("postgres-matrix", "sqlserver-matrix", "sqlite-floor", "culture-matrix"):
        block = _job_block(text, job_name)
        entries = _matrix_entries(block)
        if not entries:
            problems.append(f"the matrix of job `{job_name}` could not be read")
            continue
        for key in sorted(set(re.findall(r"\$\{\{\s*matrix\.([A-Za-z_][\w-]*)\s*\}\}", block))):
            for entry in entries:
                if key not in entry:
                    problems.append(
                        f"`{job_name}`: `matrix.{key}` is used but entry {entry} has no `{key}`")
        for entry in entries:
            name = entry.get("name", "")
            image = entry.get("image", "")
            if job_name == "postgres-matrix":
                expected = int(re.match(r"\d+", name).group())
                effective = image or default_image["postgres"]
                matched = re.search(r"[:-]pg(\d+)(?:-|$)", effective)
                if not matched or int(matched.group(1)) != expected:
                    problems.append(f"`{job_name}` cell `{name}`: image `{effective}` does not name version {expected}")
            elif job_name == "sqlserver-matrix":
                expected = int(name[:4])
                effective = image or default_image["sqlserver"]
                matched = re.search(r":(\d{4})(?:-|$)", effective)
                if not matched or int(matched.group(1)) != expected:
                    problems.append(f"`{job_name}` cell `{name}`: image `{effective}` does not name version {expected}")
            elif job_name == "sqlite-floor" and not entry.get("sqlite"):
                problems.append(f"`{job_name}`: the `sqlite` version is empty; the version test is skipped on an empty variable")
    return problems


def _ci_steps(block: str) -> list[str]:
    """The steps of a job block: texts split at the six-space-indented lines that start with `- `."""
    return re.split(r"(?m)^(?=      - )", block)[1:]


def _ci_silent_green_problems(text: str) -> list[str]:
    """The three places where a red run, or a run that executed no tests, could look green.

    1. A job that uses `steps.restore` defines the `id: restore` step BEFORE the first use. If it is not
       defined, `steps.restore.outcome` stays empty, every test step is silently skipped and the job ends green.
    2. The TRX upload carries `if-no-files-found: error` (the job turns red if the test steps are skipped) and
       `overwrite: true` (so an infrastructure retry does not get a 409 on the second upload).
    3. The `nuget-packages` and `bin-*` uploads do NOT carry `overwrite`: re-running the job must fail with a
       409 on the second upload; otherwise the bytes the earlier jobs tested would change silently.
    """
    problems = []
    for name in _ci_jobs(text):
        steps = _ci_steps(_job_block(text, name))
        first_use = next(
            (i for i, step in enumerate(steps) if re.search(r"(?m)^\s+if:.*steps\.restore", step)), None)
        if first_use is not None:
            definition = next(
                (i for i, step in enumerate(steps) if re.search(r"(?m)^\s+id:\s*restore\s*$", step)), None)
            if definition is None or definition > first_use:
                problems.append(f"`{name}`: `steps.restore` is used but no `id: restore` step precedes it")
        for step in steps:
            if "actions/upload-artifact@" not in step:
                continue
            artifact = re.search(r"(?m)^\s+name:\s*(.+?)\s*$", step)
            path = re.search(r"(?m)^\s+path:\s*(\S+)\s*$", step)
            if path and path.group(1).endswith(".trx"):
                if not re.search(r"(?m)^\s+if-no-files-found:\s*error\s*$", step):
                    problems.append(f"`{name}`: the TRX upload does not carry `if-no-files-found: error`")
                if not re.search(r"(?m)^\s+overwrite:\s*true\s*$", step):
                    problems.append(f"`{name}`: the TRX upload does not carry `overwrite: true`")
            if artifact and (artifact.group(1) == "nuget-packages" or artifact.group(1).startswith("bin-")):
                if re.search(r"(?m)^\s+overwrite:", step):
                    problems.append(f"`{name}`: the `{artifact.group(1)}` upload carries `overwrite`")
    return problems


def _default_images() -> dict[str, str]:
    """The image the fixtures use when the variable is empty: an empty `image:` value of a leg means this image."""
    read_images = {}
    for name, path in (
        ("postgres", ROOT / "tests" / "Tracon.PostgreSql.IntegrationTests" / "Infrastructure" / "PostgresFixture.cs"),
        ("sqlserver", ROOT / "tests" / "Tracon.SqlServer.IntegrationTests" / "Infrastructure" / "SqlServerFixture.cs"),
    ):
        hit = re.search(r'const string DefaultImage = "([^"]+)";', path.read_text(encoding="utf-8"))
        read_images[name] = hit.group(1) if hit else ""
    return read_images


# One lock folder per test module: every `gate_*_test.py` imports these two fixtures, and a
# module's teardown must not remove the folder the next module locks in.
_LOCK_ISOLATION: list[tuple[tempfile.TemporaryDirectory, object]] = []


def setUpModule():
    """A test that drives `main` must not meet the lock of the gate that is running these tests."""
    folder = tempfile.TemporaryDirectory()
    patch = mock.patch.object(gate, "GATE_LOCK", pathlib.Path(folder.name) / "gate.lock")
    patch.start()
    _LOCK_ISOLATION.append((folder, patch))


def tearDownModule():
    folder, patch = _LOCK_ISOLATION.pop()
    patch.stop()
    folder.cleanup()


def _slnx_test_modules(root: pathlib.Path = ROOT) -> list[str]:
    """The project names of the test modules that Tracon.slnx holds.

    Rule: every project under `tests/` is a test module, except those that reject the xunit/MTP
    binding of `tests/Directory.Build.props` with `IsTestHarnessProject=true` (`Tracon.WorkerHarness`: the
    subject of a two-process proof; it is not a test host and `dotnet test` cannot run it)."""
    modules = []
    for project in ElementTree.parse(root / "Tracon.slnx").getroot().iter("Project"):
        path = pathlib.PurePosixPath(project.get("Path", ""))
        if path.parts[:1] != ("tests",):
            continue
        csproj = (root / path).read_text(encoding="utf-8")
        if re.search(r"<IsTestHarnessProject>\s*true\s*</IsTestHarnessProject>", csproj):
            continue
        modules.append(path.stem)
    return sorted(modules)


def _slnf_projects(path: pathlib.Path) -> list[str]:
    return list(json.loads(path.read_text(encoding="utf-8"))["solution"]["projects"])


def _section_problems(
    modules: list[str], core: str, light: list[str], heavy: dict[str, tuple[str, ...]],
) -> list[str]:
    """Is every test module in EXACTLY ONE place among Core, the light filter and the heavy lanes? A list of problems; empty means fine."""
    places: dict[str, list[str]] = {core: ["core"]}
    for name in light:
        places.setdefault(name, []).append("light filter")
    for lane, names in heavy.items():
        for name in names:
            places.setdefault(name, []).append(f"heavy lane {lane}")
    problems = [f"{name}: not in any stage" for name in modules if name not in places]
    problems += [f"{name}: in more than one place ({', '.join(y)})" for name, y in sorted(places.items()) if len(y) > 1]
    problems += [f"{name}: not a test module in Tracon.slnx" for name in sorted(places) if name not in modules]
    return problems


# These two constants are written in PIECES: if the full text appeared in the source, it would break
# the scan's own gate. The same technique is used in test_secret_scan_finds_a_value_line.
SECRET_LINE = 'var x = "Pass' + 'word=made-up-credential-value";'
MARKER = "SYNTHETIC" + "-CREDENTIAL"


def _nuspec_answer(commit: str | None) -> tuple[int, str]:
    attribute = f' commit="{commit}"' if commit else ""
    return 200, (
        '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>x</id>'
        f'<repository type="git" url="https://example.invalid/r"{attribute} /></metadata></package>')


def _clock_stamp(seconds: float) -> str:
    """`seconds` after `2026-11-09T11:00:00Z`, as a TRX timestamp."""
    instant = datetime.datetime(2026, 11, 9, 11, 0, 0, tzinfo=datetime.timezone.utc) + datetime.timedelta(seconds=seconds)
    return instant.strftime("%Y-%m-%dT%H:%M:%S.%f") + "Z"


def _trx_duration_text(milliseconds: int) -> str:
    return f"{milliseconds // 3600000:02d}:{milliseconds // 60000 % 60:02d}:{(milliseconds % 60000) / 1000:010.7f}"


def _write_run_trx(
    folder: pathlib.Path, tests: dict[str, tuple[int, str]], wall_seconds: float = 10.0, name: str = "result.trx",
) -> pathlib.Path:
    """Synthetic TRX: the order of `tests` is the start order, each test starts 10 ms after the previous one."""
    folder.mkdir(parents=True, exist_ok=True)
    base_time = datetime.datetime(2026, 11, 9, 11, 0, 0, tzinfo=datetime.timezone.utc)
    lines = []
    for order, (test, (milliseconds, outcome)) in enumerate(tests.items()):
        started_names = (base_time + datetime.timedelta(milliseconds=10 * order)).isoformat()
        lines.append(
            f'<UnitTestResult testName="{test}" duration="{_trx_duration_text(milliseconds)}" startTime="{started_names}"'
            f' outcome="{outcome}" />')
    path = folder / name
    path.write_text(
        '<?xml version="1.0"?><TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
        f'<Times start="{_clock_stamp(0)}" finish="{_clock_stamp(wall_seconds)}" />'
        f"<Results>{''.join(lines)}</Results></TestRun>",
        encoding="utf-8")
    return path


def _module_run(
    label: str = "M", order: int = 1, *, pressure: bool = False, exit_code: int = 0, wall: float | None = 10.0,
    tests: dict[str, tuple[int, str]] | None = None, start_order: list[str] | None = None, problem: str = "",
    seed: int | None = None,
) -> "gate.ModuleRun":
    tests = {"N.A": (100, "Passed"), "N.B": (50, "Passed")} if tests is None else tests
    return gate.ModuleRun(
        label, order, pressure, seed, exit_code, (wall or 0) + 1, wall,
        {name: duration for name, (duration, _) in tests.items()},
        {name: (outcome,) for name, (_, outcome) in tests.items()},
        tuple(tests if start_order is None else start_order), problem)


class _FakeBurner:
    """Replaces `CpuBurner`: writes the start/stop events to a shared event list."""

    def __init__(self, count: int, events: list[str]) -> None:
        self.count = count
        self.events = events
        self.running = False

    def start(self) -> None:
        self.running = True
        self.events.append("pressure started")

    def stop(self) -> None:
        if self.running:
            self.events.append("pressure stopped")
        self.running = False

    def alive(self) -> int:
        return self.count if self.running else 0


class GateTestHelpers:
    """The helpers the Gate test classes share."""

    # The Context7 versioned identity is derived from the first tag of `previousVersions`. If the tag falls
    # behind the latest release, agents read the text of an old version instead of the installed package's.

    def _context7_root(self, directory: str, config: object, changelog_text: str | None) -> pathlib.Path:
        root = pathlib.Path(directory)
        text = config if isinstance(config, str) else json.dumps(config)
        (root / "context7.json").write_text(text, encoding="utf-8")
        if changelog_text is not None:
            (root / "CHANGELOG.md").write_text(changelog_text, encoding="utf-8")
        return root

    _CHANGELOG = "## [Unreleased]\n\n### Added\n- in progress\n\n## [1.0.0-preview.6] - 2026-10-27\n"

    # The upgrade gate's baseline must be the latest release: the gate moves the latest release's database to today's migrations.

    def _baseline_root(self, directory: str, manifest: object, changelog_text: str | None) -> pathlib.Path:
        root = pathlib.Path(directory)
        target = root / gate.UPGRADE_BASELINE_MANIFEST
        target.parent.mkdir(parents=True)
        target.write_text(manifest if isinstance(manifest, str) else json.dumps(manifest), encoding="utf-8")
        if changelog_text is not None:
            (root / "CHANGELOG.md").write_text(changelog_text, encoding="utf-8")
        return root

    # The Aspire app host's `Sdk=` version is written in its project file and the hosting packages in the central
    # package file; a dependency update that moves only one of them leaves a sample that does not build or start.

    def _aspire_root(self, directory: str, sdk: str | None, packages: dict[str, str] | None) -> pathlib.Path:
        root = pathlib.Path(directory)
        if sdk is not None:
            project = root / "samples" / "Host" / "Host.csproj"
            project.parent.mkdir(parents=True)
            project.write_text(f'<Project Sdk="Aspire.AppHost.Sdk/{sdk}">\n</Project>\n', encoding="utf-8")
        if packages is not None:
            items = "".join(f'<PackageVersion Include="{name}" Version="{version}" />' for name, version in packages.items())
            (root / "Directory.Packages.props").write_text(
                f"<Project><ItemGroup>{items}</ItemGroup></Project>", encoding="utf-8")
        return root

    def _empty_scan(self, stack: contextlib.ExitStack, directory: str) -> pathlib.Path:
        """Empties the public finding classes of `scan`; only the extension's check then decides the result."""
        for name, value in {
            "find_sync_copies": [], "find_secrets": ([], 0), "find_stale_doc_references": [],
            "public_surface_violations": [], "context7_version_drift": [], "upgrade_baseline_drift": [],
        }.items():
            stack.enter_context(mock.patch.object(gate, name, return_value=value))
        return pathlib.Path(directory)

    @staticmethod
    def _selftest_condition_problems(text: str) -> list[str]:
        """The self-test steps whose `if:` is not the one that runs them after a red test step."""
        expected = "        if: ${{ !cancelled() && steps.restore.outcome == 'success' }}\n"
        uses = "        uses: ./.github/actions/evidence-selftest\n"
        problems = []
        position = text.find(uses)
        while position != -1:
            if not text[:position].endswith(expected):
                problems.append(f"line {text.count(chr(10), 0, position) + 1}")
            position = text.find(uses, position + 1)
        return problems

    def _trx(self, root: pathlib.Path, project: str, results: list[tuple[str, str]], output_dir: str = "release") -> None:
        # MTP 2 `--results-directory-layout per-module`: <project>/<tfm>_<architecture>/*.trx.
        # `codeBase` carries the path of the binary the test ran from; on Windows it comes with backslashes.
        tfm = "net10.0" if output_dir == "release" else output_dir.removeprefix("release_")
        folder = root / gate.TEST_RESULTS_DIRECTORY / project / f"{tfm}_arm64"
        folder.mkdir(parents=True, exist_ok=True)
        lines = "".join(
            f'<UnitTestResult testName="{name}" outcome="{outcome}" />' for name, outcome in results)
        (folder / "r.trx").write_text(
            '<?xml version="1.0"?><TestRun xmlns='
            '"http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f"<Results>{lines}</Results>"
            f'<TestDefinitions><UnitTest><TestMethod codeBase="C:\\r\\artifacts\\bin\\{project}\\{output_dir}\\{project}.dll"'
            ' className="C" name="M" /></UnitTest></TestDefinitions></TestRun>',
            encoding="utf-8")

    def _trx_with_durations(self, root: pathlib.Path, project: str, results: list[tuple[str, str]]) -> None:
        folder = root / gate.TEST_RESULTS_DIRECTORY / project / "net10.0_arm64"
        folder.mkdir(parents=True)
        lines = "".join(
            f'<UnitTestResult testName="{name}" duration="{duration}" outcome="Passed" />' for name, duration in results)
        (folder / "result.trx").write_text(
            '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f"<Results>{lines}</Results></TestRun>",
            encoding="utf-8")

    def _trx_with_times(self, root: pathlib.Path, project: str, start: str, finish: str) -> None:
        folder = root / gate.TEST_RESULTS_DIRECTORY / project / "net10.0_arm64"
        folder.mkdir(parents=True)
        (folder / "result.trx").write_text(
            '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f'<Times creation="{start}" queuing="{start}" start="{start}" finish="{finish}" />'
            '<Results><UnitTestResult testName="N.S.A" duration="00:00:01" outcome="Passed" /></Results></TestRun>',
            encoding="utf-8")

    def _time_limited_run(self, command, *, exit_code):
        with mock.patch.object(gate, "require_executed_tests", return_value=0), \
                mock.patch.object(gate, "report_module_times", return_value=["P/net10.0_arm64 526 s > 500 s"]) as limit, \
                mock.patch.object(gate, "record_test_durations"), \
                mock.patch.object(gate, "isolate_failed_tests", return_value=[]), \
                mock.patch.object(gate, "failed_tests_from_trx", return_value=[]), \
                mock.patch.object(gate, "_record_measurement"), \
                contextlib.redirect_stdout(io.StringIO()):
            code = gate.run_commands("test", [command], runner=mock.Mock(return_value=mock.Mock(returncode=exit_code)))
        return code, limit


__all__ = [name for name in dict(globals()) if not name.startswith("__")]
