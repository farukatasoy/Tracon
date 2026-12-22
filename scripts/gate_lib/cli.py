"""The command line of `scripts/gate.py`: the argument parser and the stage dispatcher."""
from __future__ import annotations

import argparse
import pathlib
from typing import Any, TYPE_CHECKING

from .constants import (
    ARTIFACTS,
    PACKAGE_MANIFEST_NAME,
    PACKAGE_RELEASE_DIR,
    ROOT,
)
from .packages import (
    pack_command,
    verify_package_directory,
)
from .perf import (
    performance_gate,
    performance_gate_triggered,
)
from .projects import (
    contract_package_changed,
    contract_package_warning,
    multi_target_test_projects,
    require_test_runtimes,
    runs_multi_target_tests,
    test_target_frameworks,
)
from .release import (
    capacity_measurement,
    pack_for_ci,
    publish_guard,
    rehearse_package_directory,
    release_rehearsal,
    stamp_release_version,
    verify_published,
)
from .remote import (
    remote_state_check,
)
from .runner import (
    run_commands,
)
from .scan import (
    scan,
)
from .stability import (
    STABILITY_DEFAULT_REPEAT,
    STABILITY_MIN_REPEAT,
    STABILITY_REPORT_DIRECTORY,
    stability_from_arguments,
)
from .stages import (
    PREREQUISITE_MISSING_EXIT_CODE,
    clear_preflight_receipt,
    closing_commands,
    generation_commands,
    inner_loop_commands,
    load_matching_preflight_receipt,
    missing_package_documentation,
    preflight_commands,
    run_with_contract_sample,
    selects_package_documentation_tests,
    site_check_triggered,
    test_commands,
    write_preflight_receipt,
)
from .vcs import (
    changed_paths,
)

if TYPE_CHECKING:
    from .commands import (
        Extension,
    )


RENAMED_COMMANDS = {
    "tarama": "scan",
    "uret": "generate",
    "uzak-durum": "remote-state",
    "ic-dongu": "inner-loop",
    "kapanis": "close",
    "performans": "perf",
    "kararlilik": "stability",
    "yayin": "release",
    "paketle": "pack",
    "paket-dogrula": "verify-packages",
    "kapasite": "capacity",
}
"""Old sub-command name -> new name. An old name is not an alias: it fails and says the new name."""


DESCRIPTION = """Tracon validation gates.

The repository has several validation boundaries. This module is the single
executable source for their commands so CI, skills, and local development do
not grow subtly different copies of the same gate.
"""


class _CommandLineParser(argparse.ArgumentParser):
    """No flag abbreviations: an old flag name must not work as a short form of its new name."""

    def __init__(self, **options: Any) -> None:
        super().__init__(allow_abbrev=False, **options)


def build_parser() -> tuple[argparse.ArgumentParser, Any]:
    """The command line: the parser and its sub-command action (its `choices` hold the command names)."""
    parser = _CommandLineParser(description=DESCRIPTION)
    parser.add_argument("--print-commands", action="store_true", help="list the commands without running them")
    subparsers = parser.add_subparsers(dest="stage")

    subparsers.add_parser(
        "scan",
        help="scan for sync copies, secrets, migrations, stale doc references, public types without evidence "
             "and the Context7 version tag")
    subparsers.add_parser("generate", help="regenerate the generated files: the agent map and the document indexes")
    subparsers.add_parser(
        "remote-state",
        help="are the packages of the last release tag on nuget.org, and what did the last CI run say (read only)")
    inner_loop = subparsers.add_parser("inner-loop", help="build and the affected test projects")
    inner_loop.add_argument(
        "--base", default="HEAD",
        help="base of the change range; to also see committed work, pass the commit before your work")
    inner_loop.add_argument(
        "--fast", action="store_true",
        help="run only the test classes named after the changed files (Foo.cs -> Foo*Tests); a path that names "
             "no class runs its projects whole")
    preflight = subparsers.add_parser(
        "preflight",
        help="the cheap part of `close` in a few minutes: generation, the read-only checks, the build, Core and "
             "the light test modules; keeps going after a red and lists every red. Run it green before `close`")
    preflight.add_argument(
        "--base", required=True,
        help="the commit before your work (SHA); after merging a parallel branch, the merge base of the two lines "
             "(`git merge-base HEAD <other>`), so the site, Core and the example compile see the whole merge")
    preflight.add_argument(
        "--site", action="store_true",
        help="always run the docs-site gate (~45 s); enabled automatically when site or source docs change")
    preflight.add_argument(
        "--skip-site", action="store_true",
        help="skip the docs-site gate even when site or source docs changed")
    preflight.add_argument(
        "--all-scripts", action="store_true",
        help="run every script test suite regardless of which paths changed")
    preflight.add_argument(
        "--closing-phase", type=int, nargs="+", default=None,
        help="phase numbers allowed to remain marked completed in root docs while the gates run; "
             "several when one gate run closes merged phases")
    closing = subparsers.add_parser("close", help="the full validation gates")
    closing.add_argument("--base", required=True, help="the commit before your work (SHA)")
    closing.add_argument("--skip-site", action="store_true", help="skip the docs-site gate")
    closing.add_argument(
        "--no-cache", action="store_true",
        help="ignore any matching green preflight receipt and run every step from scratch")
    closing.add_argument(
        "--all-scripts", action="store_true",
        help="run every script test suite regardless of which paths changed")
    closing.add_argument(
        "--full-format", action="store_true",
        help="run full-solution `dotnet format` instead of scoping whitespace checks to changed C# files")
    closing.add_argument(
        "--closing-phase", type=int, nargs="+", default=None,
        help="phase numbers allowed to remain marked completed in root docs while the gates run; "
             "several when one gate run closes merged phases")
    perf = subparsers.add_parser("perf", help="allocation gate - measures the four hot paths")
    perf.add_argument(
        "--update", action="store_true",
        help="replace bench/baseline.json with the result of this run (no comparison)")
    test = subparsers.add_parser("test", help="one test subset by MTP filter")
    # extend: `--class A B` and `--class A --class B` are the same. The default behavior
    # would silently overwrite the first flag with the second (measured in one close run).
    test.add_argument("--class", dest="classes", nargs="+", action="extend", required=True, help="class patterns")
    test.add_argument("--project", default="Tracon.Core.UnitTests", help="test project name")
    test.add_argument(
        "--tfm",
        help="one leg of a multi-TFM project (for example net10.0); without it every leg runs")
    stability = subparsers.add_parser(
        "stability",
        help="run the same built test binaries N times; measure the spread in results and time (does not build)")
    stability.add_argument(
        "--repeat", type=int, default=STABILITY_DEFAULT_REPEAT,
        help=f"number of runs (default {STABILITY_DEFAULT_REPEAT}, at least {STABILITY_MIN_REPEAT})")
    stability.add_argument(
        "--project", nargs="+", action="extend", help="only these test modules (default: all)")
    stability.add_argument("--exclude", nargs="+", action="extend", help="do not run these test modules")
    stability.add_argument(
        "--shuffle", action="store_true",
        help="give every run a different xunit `--seed`; the seeds are reported")
    stability.add_argument(
        "--pressure", action="store_true",
        help="keep half of the CPUs busy with load processes during some runs (default: the last two runs)")
    stability.add_argument(
        "--pressure-runs", nargs="+", type=int, metavar="N", help="numbers of the runs that get pressure (1-based)")
    stability.add_argument("--seed", type=int, help="seed of the first run (default: derived from the clock)")
    stability.add_argument(
        "--output", help=f"report directory (default {STABILITY_REPORT_DIRECTORY.relative_to(ROOT).as_posix()})")
    release = subparsers.add_parser("release", help="release rehearsal - writes nothing to the network")
    release.add_argument(
        "--dry-run", action="store_true", required=True,
        help="required: this command supports only a dry run, there is no live release path",
    )
    release.add_argument(
        "--package-version",
        help="version to force (MinVerVersionOverride); with --package-directory, the expected version; "
             "without it the current MinVer value is used")
    release.add_argument(
        "--package-directory",
        help="rehearse without packing: the output of 'gate.py pack'; the directory does not change")
    release_version = subparsers.add_parser(
        "release-version",
        help="validate the version input of a manual run and stamp the job's environment with it (MinVerVersionOverride)")
    release_version.add_argument("version", help="the version input; empty means an ordinary run")
    release_version.add_argument(
        "--publish", default="false", help="'true' when the run was asked to publish: then an empty version is refused")
    release_version.add_argument(
        "--ref", default=None,
        help="the ref the run starts from (github.ref); a run that publishes must start from main. Without it nothing is checked")
    release_version.add_argument(
        "--env-file", help="append the environment line here ($GITHUB_ENV); without it the version is only validated")
    guard = subparsers.add_parser(
        "publish-guard", help="may these verified packages go to nuget.org, given what their version has there already")
    guard.add_argument("--package-directory", required=True, help="the verified set: the directory with the manifest")
    published = subparsers.add_parser(
        "verify-published", help="is every package of a version on nuget.org, built from the given commit")
    published.add_argument("--version", required=True)
    published.add_argument("--commit", required=True, help="the commit the packages must name (a tag run: github.sha)")
    # CI's single pack. There is NO bypass option.
    pack = subparsers.add_parser("pack", help="pack the tested build with --no-build, and write a manifest")
    pack.add_argument(
        "--output", required=True,
        help="an empty or missing output directory; a directory with files is refused (nothing is deleted)")
    verify_packages = subparsers.add_parser(
        "verify-packages", help="check that the files in a directory match the SHA-256 values in the manifest")
    verify_packages.add_argument("directory", help="directory that holds package-manifest.json")
    # The capacity measurement is NOT A GATE (a load measurement is a report).
    # `close` never runs it; it is here only to keep the command surface in
    # one place. The heavy profiles run by explicit command, started on purpose.
    capacity = subparsers.add_parser(
        "capacity",
        help="HTTP capacity measurement - opt-in, not a gate (scripts/capacity.py)")
    capacity.add_argument("--profile", required=True,
                          help="smoke | sweep | arrival | workers | soak | nodes")
    capacity.add_argument("--package-version", required=True,
                          help="exact package version to measure; a floating version is refused")
    capacity.add_argument("--output", default=str(ARTIFACTS / "capacity"),
                          help="artifact root (default artifacts/capacity)")
    return parser, subparsers


def _run_stage(args: Any, parser: Any, subparsers: Any, extension: Extension) -> int:
    if args.stage == "scan":
        return scan(extension=extension)
    if args.stage == "preflight":
        paths = changed_paths(args.base)
        run_site = bool(args.site) or (
            not args.skip_site and (paths is None or site_check_triggered(paths, base=args.base)))
        commands = preflight_commands(
            args.base, site=run_site, extension=extension, paths=paths,
            all_scripts=args.all_scripts, closing_phase=args.closing_phase)
        if not args.print_commands and runs_multi_target_tests(commands) \
                and not require_test_runtimes(test_target_frameworks()):
            return 1
        result = run_commands("preflight", commands, dry_run=args.print_commands, keep_going=True)
        if not args.print_commands:
            if result == 0:
                written = write_preflight_receipt(
                    args.base, site_verified=run_site, all_scripts=args.all_scripts,
                    closing_phase=args.closing_phase, extension=extension)
                if written is not None:
                    print(f"🧾 Preflight receipt written: {written.relative_to(ROOT).as_posix()}")
            else:
                clear_preflight_receipt()
        return result
    if args.stage == "generate":
        return run_commands("generate", generation_commands(extension), dry_run=args.print_commands)
    if args.stage == "capacity":
        return capacity_measurement(args.profile, args.package_version, pathlib.Path(args.output))
    if args.stage == "inner-loop":
        paths = changed_paths(args.base)
        if paths is None:
            print("❌ The git call failed; the affected projects could not be selected.")
            return 1
        if not paths:
            # After a commit, HEAD..working tree is empty and only the
            # build runs - a "green" that tested nothing.
            print(f"⚠️ No change against {args.base}; only the build runs. "
                  "To test committed work, pass `--base <the commit before your work>`.")
        warning = contract_package_warning(paths)
        if warning:
            print(warning)
        commands = inner_loop_commands(paths, fast=args.fast)
        if not args.print_commands and runs_multi_target_tests(commands) \
                and not require_test_runtimes(test_target_frameworks()):
            return 1
        if contract_package_changed(paths):
            return run_with_contract_sample("inner-loop", commands, dry_run=args.print_commands)
        return run_commands("inner-loop", commands, dry_run=args.print_commands)
    if args.stage == "close":
        # The performance gate is path-triggered against the WHOLE change set's
        # changes (--base..working tree), not just what is uncommitted right
        # now. A failed git call runs it anyway rather than silently skipping.
        if args.print_commands:
            paths = changed_paths(args.base)
            warning = contract_package_warning(paths or [])
            if warning:
                print(warning)
            performance = paths is None or performance_gate_triggered(paths)
            contract_sample = paths is None or contract_package_changed(paths)
            commands = closing_commands(
                args.base, site=not args.skip_site, performance=performance, extension=extension,
                contract_sample=contract_sample, paths=paths, all_scripts=args.all_scripts,
                closing_phase=args.closing_phase, full_format=args.full_format)
            return run_commands("close", commands, dry_run=True)

        # Run generation first so the working-tree fingerprint always sees fresh generated files.
        gen_result = run_commands("close", generation_commands(extension), dry_run=False)
        if gen_result:
            clear_preflight_receipt()
            return gen_result

        paths = changed_paths(args.base)
        warning = contract_package_warning(paths or [])
        if warning:
            print(warning)
        performance = paths is None or performance_gate_triggered(paths)
        contract_sample = paths is None or contract_package_changed(paths)

        receipt = None if args.no_cache else load_matching_preflight_receipt(
            args.base, all_scripts=args.all_scripts, closing_phase=args.closing_phase, extension=extension)
        reuse_preflight = receipt is not None
        if reuse_preflight:
            short_hash = str(receipt["tree_hash"])[:12]
            print(
                f"♻️ Matching green preflight receipt ({short_hash}) — reusing verified read-only, build, "
                "Core, and fast test results (pass --no-cache for a full run)."
            )
            run_site = (
                not args.skip_site
                and not bool(receipt.get("site_verified"))
                and (paths is None or site_check_triggered(paths, base=args.base))
            )
        else:
            clear_preflight_receipt()
            run_site = not args.skip_site and (paths is None or site_check_triggered(paths, base=args.base))

        commands = closing_commands(
            args.base, site=run_site, performance=performance, extension=extension,
            contract_sample=contract_sample, paths=paths, all_scripts=args.all_scripts,
            closing_phase=args.closing_phase, full_format=args.full_format,
            reuse_preflight=reuse_preflight, include_generation=False)
        if runs_multi_target_tests(commands) and not require_test_runtimes(test_target_frameworks()):
            return 1
        if contract_sample:
            return run_with_contract_sample("close", commands, dry_run=False)
        return run_commands("close", commands, dry_run=False)
    if args.stage == "remote-state":
        if args.print_commands:
            print("(network) api.nuget.org flat container + `gh run list` -> the last release tag and the last CI run")
            return 0
        return remote_state_check(ci_remote=extension.ci_remote, tag_hint=extension.tag_hint)
    if args.stage == "perf":
        if args.print_commands:
            print("$ dotnet run -c Release --project bench/Tracon.Benchmarks -- --filter * --exporters json")
            return 0
        return performance_gate(update=args.update)
    if args.stage == "test":
        try:
            commands = test_commands(args.project, args.classes, args.tfm)
        except ValueError as error:
            print(f"❌ {error}")
            return 2
        if not args.print_commands and args.project in multi_target_test_projects():
            frameworks = (args.tfm,) if args.tfm else test_target_frameworks()
            if not require_test_runtimes(frameworks):
                return 1
        if not args.print_commands and selects_package_documentation_tests(args.project, args.classes):
            unbuilt = missing_package_documentation()
            if unbuilt:
                print(
                    "❌ A prerequisite of these tests is missing, which is not a failed test: the XML documentation "
                    f"of {', '.join(unbuilt)} is not built. Build the packable projects first: "
                    "dotnet build Tracon.src.slnf -c Release")
                return PREREQUISITE_MISSING_EXIT_CODE
        return run_commands("test", commands, dry_run=args.print_commands)
    if args.stage == "stability":
        return stability_from_arguments(args)
    if args.stage == "verify-packages":
        if args.print_commands:
            print(f"(no dotnet call) {args.directory}/{PACKAGE_MANIFEST_NAME} -> the raw SHA-256 of every file")
            return 0
        return verify_package_directory(pathlib.Path(args.directory).resolve())
    if args.stage == "release-version":
        if args.print_commands:
            print("(no dotnet call) validate the version input -> MinVerVersionOverride=<version> into the environment file")
            return 0
        return stamp_release_version(
            args.version, args.publish, pathlib.Path(args.env_file) if args.env_file else None, args.ref)
    if args.stage == "publish-guard":
        if args.print_commands:
            print("(network) api.nuget.org flat container: the nuspec commit of every package of the manifest's version")
            return 0
        return publish_guard(pathlib.Path(args.package_directory).resolve())
    if args.stage == "verify-published":
        if args.print_commands:
            print("(network) api.nuget.org flat container: every packable package of the version names the commit")
            return 0
        return verify_published(args.version, args.commit)
    if args.stage == "pack":
        if args.print_commands:
            print(f"$ {pack_command(args.output, ('<baseline properties>',), no_build=True).display}")
            return 0
        # resolve(): `dotnet pack` runs relative to the root, while Python would resolve against the cwd.
        return pack_for_ci(pathlib.Path(args.output).resolve())
    if args.stage == "release":
        if args.print_commands:
            if args.package_directory:
                print(f"(no dotnet pack) verify-packages {args.package_directory} -> shared path -> "
                      f"copy to {PACKAGE_RELEASE_DIR.relative_to(ROOT)} -> verify-packages")
            else:
                print(f"$ {pack_command('<staging>', ('<baseline properties>',), no_build=False).display}")
            return 0
        if args.package_directory:
            return rehearse_package_directory(pathlib.Path(args.package_directory).resolve(), args.package_version)
        return release_rehearsal(args.package_version)

    if args.print_commands:
        return run_commands("close", closing_commands("<base>", extension=extension), dry_run=True)
    parser.error(f"name a stage: {', '.join(subparsers.choices)}")
    return 2
