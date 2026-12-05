"""Repository paths and the shared settings every gate stage reads."""
from __future__ import annotations

import pathlib
import re


ROOT = pathlib.Path(__file__).resolve().parents[2]
ARTIFACTS = ROOT / "artifacts"
MEASUREMENTS = ARTIFACTS / "gate-timings.jsonl"
PACKAGE_RELEASE_DIR = ARTIFACTS / "package" / "release"
# Output of `release --dry-run` (pack mode): one SEPARATE directory per version. `release/`
# is the feed of the development loop (`dotnet pack`, the close gate and the package tests
# write there); when the rehearsal promoted into it, every old version failed the rehearsal's
# sample gate, because no file is ever deleted. In a separate directory versions never mix.
PACKAGE_REHEARSAL_ROOT = ARTIFACTS / "package" / "rehearsal"
PACKABLE_SOLUTION_FILTER = ROOT / "Tracon.src.slnf"
PACKAGE_MANIFEST_NAME = "package-manifest.json"
PACKAGE_REPORT_DIR_NAME = "api-compat"
PACKAGE_FILE_SUFFIXES = (".nupkg", ".snupkg")
NPM_CLIENT_PACKAGE_DIR = ROOT / "packages" / "tracon-client"
RELEASE_VERSION_PATTERN = re.compile(r"^1\.0\.0-preview\.\d+$")
PRERELEASE_DEPENDENCY_PATTERN = re.compile(r'id="(?P<id>[^"]+)" version="(?P<range>[^"]*-[^"]*)"')
# `[v]` or `[v, v]` - the two ways NuGet spells an exact range.
EXACT_RANGE_PATTERN = re.compile(r"\[(?P<version>[^,\]\s]+)(?:\s*,\s*(?P=version))?\]")
REPOSITORY_COMMIT_PATTERN = re.compile(r'<repository[^>]+commit="(?P<commit>[0-9a-f]{7,})"[^>]*/>')
RELEASE_NOTES_PATTERN = re.compile(r"<releaseNotes>(?P<url>[^<]*)</releaseNotes>")
PRERELEASE_MAF_EXEMPT_PACKAGE = "Tracon.AspNetCore"
# The shipped contract package does not force xunit.v3 3.x on its consumers.
# The repository's own tests run on xunit.v3 4.x and every consumer in this repo (samples
# included) is on 4.x; no run measures a 3.x consumer. This gate pins the lower bound by
# reading the nuspec.
SHIPPED_DEPENDENCY_FLOORS = {
    "Tracon.Testing.Contracts.Xunit": {"xunit.v3.extensibility.core": "3.2.2", "xunit.v3.assert": "3.2.2"},
}
NUSPEC_DEPENDENCY_PATTERN = re.compile(r'<dependency id="(?P<id>[^"]+)" version="(?P<range>[^"]*)"')
# A package that carries third-party code INSIDE the package also carries that code's
# license notice. The value is the source file in the repo; the copy inside the package
# must be byte-for-byte equal to it (did packing take the file that was checked?).
THIRD_PARTY_NOTICE_NAME = "THIRD-PARTY-NOTICES.txt"
THIRD_PARTY_NOTICE_PACKAGES = {
    "Tracon.UI": pathlib.PurePath("src", "Tracon.UI", THIRD_PARTY_NOTICE_NAME),
    "Tracon.Cli": pathlib.PurePath("src", "Tracon.Cli", THIRD_PARTY_NOTICE_NAME),
}
# A package whose notice follows its dependency closure and not a build input: the notice
# must also be what `scripts/third_party_notices.py` derives from the packed package.
GENERATED_THIRD_PARTY_NOTICE_PACKAGES = frozenset({"Tracon.Cli"})
APPLIED_MIGRATION_DIRECTORIES = ("Migrations", "MigrationsKnowledge", "MigrationsViews")
# Two test projects at the same time. It used to be 1 (three workers produced fake
# timeouts for minutes). Once the fixed waits became condition waits it was measured on the
# same machine with the same code: 1 module took 863 and 879 s, 2 modules took
# 607 · 658 · 524 s, and all three runs had 0 red among 16,962 tests.
# ci.yml runs ONE module per test job with `--project` and the jobs run in parallel with each
# other; runner hardware was not measured. `--max-parallel-test-modules 1` is used only in the
# culture job's `--solution` run (the modules run in series). A close-gate red that passes in
# an isolated run is no reason to lower the number: that test either carries a resource or
# timing assumption or shows a product race, and that is what gets fixed.
#
# `dotnet test` runs in MTP mode (`test.runner` in global.json). In this mode the old
# `-maxcpucount:N` exits with code 5 WITHOUT RUNNING ANY TEST; the equivalent is
# `--max-parallel-test-modules N`. The number stays the same: a "module" is one test
# binary (in a multi-targeted project every TFM leg is a separate module).
#
# The closing test run keeps the same limit in two forms: a run of several light modules (the solution
# filter) gets it as `--max-parallel-test-modules`, and the heavy modules run in exactly this many
# lanes (`HEAVY_TEST_LANES`), one module per lane at a time. At most this many modules run at once.
TEST_MAX_CPU_COUNT = 2

# MTP 2 writes the TRX to `--results-directory`, not next to the test binary; the
# `per-module` layout gives `<project>/<tfm>_<arch>/*.trx`. The test steps of ci.yml and
# its upload-results step carry the SAME path (`gate_trx_test.py` checks both together).
TEST_RESULTS_DIRECTORY = "artifacts/test-results"
TEST_DURATIONS_DIRECTORY = "artifacts/test-durations"
TEST_DURATIONS_KEEP = 20
# A failed test's message and stack trace are kept here, one file per red test run. The TRX does not keep them: the
# next run of the same module writes the same file name (`<project>_<tfm>_<arch>.trx`) and overwrites it (measured
# with a test that failed on purpose and a second run). The ring is as long as the duration record's.
TEST_FAILURES_DIRECTORY = "artifacts/test-failures"
TEST_FAILURES_KEEP = 20

# Absolute wall-time budget per module, in seconds: the span between `Times start` and `finish`
# in the TRX, container startup included. A budget is a yardstick, not a verdict: wall time measures the
# machine as much as the code (the same tests took 282 s on a quiet machine and 412 s on one that was
# swapping). A module over its budget is printed and recorded in the measurement file; the exit code
# stays with the tests. Every test module may carry a budget; the table lives in one place and it is
# this file. The time of a module without a budget is reported on every run too. The budget is the
# yardstick of the local gate (two modules at the same time, a developer machine); CI does not
# run this command and runner hardware was not measured.
#
# An entry is added by THIS rule: at the same code size (test count +-5%) there are at least
# THREE green full-module runs with a TRX wall time; budget = slowest run + 10%, rounded up to
# 10 s. A budget is never set from an estimate or from one run. No budget is set for a module
# whose slowest measurement is under 10 s: rounding up to 10 s would give a multiple of the
# measured time, which is no limit. The evidence for each entry stays here:
#   SqlServer 400: in the full gate with two modules at the same time and other modules
#     beside them (not an empty machine); slowest run 361 s. Target 240 s; the budget comes
#     down to the target.
#   TwoNode 540: same measurement; slowest run 489 s. Target 500 s.
#   Ui.E2ETests 40: five `stability` runs, 117 tests, slowest 32.3 s x 1.10 = 35.5 s -> 40 s
#     (the earlier 60 s came from the 47.9 s measurement of the CI matrix: not from this machine).
#   The next seven come from the same five `stability` runs (same test count; slowest run, TWO
#   runs under CPU pressure INCLUDED, so the budget is more generous than a normal run of the
#   gate): AspNetCore 359.7 s (4296 tests) -> 400 · PostgreSql 149.4 s (1805) -> 170 ·
#   Package 275.9 s (139) -> 310 · Core 42.1 s (7373; one run was red, slowest of the green
#   runs) -> 50 · Workflows 31.2 s (703) -> 40 · Generators 23.8 s (414) -> 30 ·
#   Sqlite 75.1 s (1880) -> 90. Not re-derived from these runs: SqlServer and TwoNode keep
#   their entries above (the slowest measurements from the pressured runs, 387.7 and 643.4 s,
#   would raise them and the table only goes down); Cli has no budget (10.2 s: rounding up to
#   20 s would be no limit) and neither do the modules under 10 s.
#
# 🚨 The number only goes DOWN. A budget is not raised because a module exceeded it: first the cause
# is measured (`artifacts/test-durations/` keeps a record per test). A run on a machine that was slow
# that day (format and build took at least 4 times as long as usual) is read as such, not budgeted for.
# Time VARIANCE is not checked here: the `stability` command reports it.
TEST_MODULE_TIME_LIMITS_SECONDS: dict[str, int] = {
    "Tracon.SqlServer.IntegrationTests": 400,
    "Tracon.TwoNode.IntegrationTests": 540,
    "Tracon.Ui.E2ETests": 40,
    "Tracon.AspNetCore.FunctionalTests": 400,
    "Tracon.PostgreSql.IntegrationTests": 170,
    "Tracon.Package.Tests": 310,
    "Tracon.Core.UnitTests": 50,
    "Tracon.Workflows.UnitTests": 40,
    "Tracon.Generators.UnitTests": 30,
    "Tracon.Sqlite.IntegrationTests": 90,
}
