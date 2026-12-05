"""Leg execution, repro writing, summary formatting, and CLI for OpenAPI fuzz runs."""
from __future__ import annotations

from .rules import *  # noqa: F401, F403
from .rules import _AGENT_BODY, _CURL_LINE, _ERROR_LINE, _FAILURE_LINE, _NOT_SET, _OPERATION_HEADER, _TEST_CASES  # noqa: F401
from .seeder import _render_body  # noqa: F401
from .seeder import *  # noqa: F401, F403
from .host import *  # noqa: F401, F403



# --------------------------------------------------------------------------
# Legs against a running host
# --------------------------------------------------------------------------


@dataclasses.dataclass
class LegResult:
    leg: Leg
    passes: dict[str, int]
    failures: dict[str, int]
    exit_codes: dict[str, int]
    coverage: Coverage
    test_cases: int
    gate_failed: bool
    notes: list[str]
    violations: list[str] = dataclasses.field(default_factory=list)
    failure_statuses: dict[str, dict[str, int]] = dataclasses.field(default_factory=dict)
    accepted: dict[str, int] = dataclasses.field(default_factory=dict)


@dataclasses.dataclass(frozen=True)
class Settings:
    store: str
    examples: int
    report_examples: int
    seed: int
    workers: int
    phases: str | None
    only: str | None
    gating: tuple[str, ...]
    reporting: tuple[str, ...]
    seed_data: bool
    output: pathlib.Path
    schemathesis: pathlib.Path
    base_url: str


def create_scoped_key(base_url: str, scopes: Sequence[str]) -> str:
    """Creates an API key with exactly `scopes` and returns its plaintext. The admin role makes the request."""
    request = urllib.request.Request(
        f"{base_url}{API_PREFIX}/api-keys",
        data=json.dumps({"name": "fuzz-" + "+".join(scopes)[:80], "scopes": list(scopes)}).encode("utf-8"),
        method="POST",
        headers={"Content-Type": "application/json", ROLE_HEADER: "admin"},
    )

    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return json.loads(response.read())["plaintextKey"]
    except urllib.error.HTTPError as error:
        raise FuzzError(f"Creating a key with scopes {','.join(scopes)} answered {error.code}: {error.read()[:200]!r}") from error


def schemathesis_command(settings: Settings, leg: Leg, *, checks: Sequence[str], examples: int, directory: pathlib.Path, junit: str) -> list[str]:
    command = [
        str(settings.schemathesis),
        "run",
        f"{settings.base_url}/openapi/v1.json",
        "--checks",
        ",".join(checks),
        "--generation-database",
        "none",
        "--seed",
        str(settings.seed),
        "--max-examples",
        str(examples),
        "--workers",
        str(settings.workers),
        "--no-color",
        "--report",
        "junit",
        "--report-dir",
        str(directory),
        "--report-junit-path",
        str(directory / junit),
    ]

    if settings.phases:
        command += ["--phases", settings.phases]

    if settings.only:
        command += ["--include-path-regex", settings.only]

    for header in leg_headers(leg):
        command += ["-H", header]

    return command


def run_leg(settings: Settings, leg: Leg, seed_file: pathlib.Path | None) -> LegResult:
    directory = settings.output / leg.name
    shutil.rmtree(directory, ignore_errors=True)
    directory.mkdir(parents=True)
    stats_path = directory / "stats.json"
    notes: list[str] = []
    environment = scrubbed_environment(
        {
            "SCHEMATHESIS_HOOKS": str(HOOKS),
            "TRACON_FUZZ_STATS": str(stats_path),
            "PYTHONUTF8": "1",
            "PYTHONPATH": str(SCRIPTS),
        }
    )

    if seed_file is not None:
        environment["TRACON_FUZZ_SEED_FILE"] = str(seed_file)

    if leg.scopes:
        environment["TRACON_FUZZ_API_KEY"] = create_scoped_key(settings.base_url, leg.scopes)

    passes: dict[str, int] = {}
    failures: dict[str, int] = {}
    exit_codes: dict[str, int] = {}
    test_cases = 0
    merged = RunStats()

    # One invocation per check family. Schemathesis stops generating for an operation at its first
    # failure, so a family that finds something early would hide what the others would have found
    # in the same operation.
    families = [("gate", settings.gating, settings.examples), ("report", settings.reporting, settings.report_examples)]

    for family, checks, examples in families:
        if not checks:
            continue

        print(f"  [{leg.name}] {family}: {', '.join(checks)} ({examples} examples per operation) ...", flush=True)
        started = time.monotonic()
        command = schemathesis_command(settings, leg, checks=checks, examples=examples, directory=directory, junit=f"{family}.xml")
        # Run from the output directory: Schemathesis keeps a cache folder next to its working directory.
        result = run_command(command, env=environment, cwd=directory, check=False, quiet=True)
        log = result.stdout + result.stderr
        (directory / f"{family}.log").write_text(log, encoding="utf-8")
        exit_codes[family] = result.returncode
        test_cases += parse_test_cases(log)
        groups = parse_failure_groups(log)

        for group, count in groups.items():
            failures[f"{family}: {group}"] = count

        elapsed = time.monotonic() - started
        print(f"  [{leg.name}] {family}: exit {result.returncode}, {sum(groups.values())} finding(s), {elapsed:.0f} s", flush=True)

        if result.returncode not in (0, 1):
            notes.append(f"{family} run ended with exit code {result.returncode}, which is neither a pass nor a finding; see {family}.log")

        # The hooks overwrite the stats file at exit, so fold it in after each invocation.
        if stats_path.exists():
            current = json.loads(stats_path.read_text(encoding="utf-8"))
            _merge(merged, current)
            stats_path.unlink()

    stats = merged.to_json()
    (directory / "stats.json").write_text(json.dumps(stats, indent=1, sort_keys=True), encoding="utf-8")
    coverage = summarize_coverage(stats)
    counted = check_failures(stats)

    for check, count in counted.items():
        passes[check] = count

    violations = scope_violations(leg.scopes, stats) if leg.scopes else role_violations(leg.role, stats)
    gate_failed = (
        exit_codes.get("gate", 0) != 0
        or any(code not in (0, 1) for code in exit_codes.values())
        or any(": error: " in key for key in failures)
        or bool(violations)
    )
    write_repro(directory, settings, leg, seed_file is not None)

    return LegResult(
        leg=leg,
        passes=passes,
        failures=failures,
        exit_codes=exit_codes,
        coverage=coverage,
        test_cases=test_cases,
        gate_failed=gate_failed,
        notes=notes,
        violations=violations,
        failure_statuses=dict(stats.get("failureStatuses", {})),
        accepted=accepted_answer_counts(stats),
    )


def _merge(target: RunStats, current: Mapping[str, Any]) -> None:
    for operation, counts in current.get("responses", {}).items():
        for status, count in counts.items():
            bucket = target.responses.setdefault(operation, {})
            bucket[status] = bucket.get(status, 0) + count

    for check, per_operation in current.get("checks", {}).items():
        for operation, outcomes in per_operation.items():
            for outcome, count in outcomes.items():
                bucket = target.checks.setdefault(check, {}).setdefault(operation, {})
                bucket[outcome] = bucket.get(outcome, 0) + count

    for check, by_status in current.get("failureStatuses", {}).items():
        for status, count in by_status.items():
            bucket = target.failure_statuses.setdefault(check, {})
            bucket[status] = bucket.get(status, 0) + count


def write_repro(directory: pathlib.Path, settings: Settings, leg: Leg, seeded: bool) -> None:
    """Writes the short replay file of a leg: the command and the `curl` line of every finding."""
    lines = [
        f"# Replay of leg '{leg.name}' (seed {settings.seed}, {settings.examples} examples, store {settings.store}).",
        "# Same host, same generators; a finding that depends on data the run created needs --seed-data too.",
        "python3 scripts/openapi_fuzz.py "
        + " ".join(
            [
                f"--store {settings.store}",
                f"--leg {leg.name.replace('role-', 'role:', 1).replace('scope-', 'scope:', 1)}",
                f"--seed {settings.seed}",
                f"--examples {settings.examples}",
            ]
            + (["--seed-data"] if seeded else [])
        ),
        "",
        "# Single requests. Start a host with `python3 scripts/openapi_fuzz.py --serve` and export HOST first.",
    ]

    for family in ("gate", "report"):
        log_path = directory / f"{family}.log"

        if log_path.exists():
            curls = extract_repro(log_path.read_text(encoding="utf-8"), settings.base_url)

            if curls:
                lines += ["", f"# {family} findings"] + curls

    (directory / "repro.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")


# --------------------------------------------------------------------------
# Summary
# --------------------------------------------------------------------------


def format_summary(settings: Settings, results: Sequence[LegResult], seed_steps: Sequence[Mapping[str, Any]]) -> str:
    """Markdown summary, also written to the job summary of a workflow run."""
    rows = [
        f"## OpenAPI fuzz: store `{settings.store}`, seed {settings.seed}, {settings.examples} examples per operation",
        "",
        f"Gating checks: {', '.join(settings.gating) or 'none'}. Reported, not gating: {', '.join(settings.reporting) or 'none'}.",
        "",
        "| Leg | Gate | Findings | Requests | Operations | Only 404 | Only 401/403 | No 2xx |",
        "|---|---|---|---|---|---|---|---|",
    ]

    for result in results:
        findings = sum(count for key, count in result.failures.items() if key.startswith("gate:"))
        reported = sum(count for key, count in result.failures.items() if key.startswith("report:"))
        verdict = "FAIL" if result.gate_failed else "pass"
        rows.append(
            f"| `{result.leg.name}` | {verdict} | {findings} gating, {reported} reported | {result.coverage.requests} | "
            f"{result.coverage.operations} | {len(result.coverage.only_not_found)} | {len(result.coverage.only_refused)} | "
            f"{len(result.coverage.never_succeeded)} |"
        )

    for result in results:
        if result.failures or result.violations or result.failure_statuses:
            rows += ["", f"### `{result.leg.name}` findings"]
            rows += [f"- {key}: {count}" for key, count in sorted(result.failures.items())]

        if result.failure_statuses:
            rows += [
                f"- {check} failures by received status: "
                + ", ".join(f"{status} x{count}" for status, count in sorted(by_status.items()))
                for check, by_status in sorted(result.failure_statuses.items())
            ]

        rows += [f"- role boundary: {violation}" for violation in result.violations]
        rows += [f"- note: {note}" for note in result.notes]

    accepted: dict[str, int] = {}

    for result in results:
        for entry, count in result.accepted.items():
            accepted[entry] = accepted.get(entry, 0) + count

    if accepted:
        rows += ["", "### Accepted answers (a capability the host does not register, or the unreachable MCP server the seed registers)"]
        rows += [f"- {entry}: {count}" for entry, count in sorted(accepted.items())]

    if seed_steps:
        failed = [step for step in seed_steps if not step["ok"]]
        rows += ["", f"### Seed: {len(seed_steps) - len(failed)} of {len(seed_steps)} steps succeeded"]
        rows += [f"- failed: {step['step']}: {step['detail']}" for step in failed]

    return "\n".join(rows) + "\n"


# --------------------------------------------------------------------------
# Entry point
# --------------------------------------------------------------------------


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n", 1)[0], formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--store", choices=STORES, default="memory", help="persistence of the host (default: memory)")
    parser.add_argument("--database-env", metavar="VARIABLE", help="read the connection string for --store postgres|sqlserver from this environment variable instead of starting a container")
    parser.add_argument("--leg", action="append", metavar="LEG", help="role:<admin|operator|reader|anonymous>, scope:<Scope>[+<Scope>], roles:all or scopes:each (repeatable; default role:admin)")
    parser.add_argument("--examples", type=int, default=DEFAULT_EXAMPLES, help=f"examples per operation for the gating checks (default {DEFAULT_EXAMPLES})")
    parser.add_argument("--report-examples", type=int, default=None, help="examples per operation for the reported checks (default: --examples)")
    parser.add_argument("--seed", type=int, default=DEFAULT_SEED, help=f"Schemathesis seed (default {DEFAULT_SEED})")
    parser.add_argument("--workers", type=int, default=1, help="Schemathesis workers (default 1: deterministic order)")
    parser.add_argument("--phases", help="Schemathesis phases, comma-separated (default: all)")
    parser.add_argument("--only", metavar="REGEX", help="fuzz only the operations whose path matches this regular expression")
    parser.add_argument("--checks", help="override the gating checks, comma-separated")
    parser.add_argument("--report-checks", help="override the reported checks, comma-separated ('' for none)")
    parser.add_argument("--gate-only", action="store_true", help="skip the reported checks; the leg runs the gating checks only")
    parser.add_argument("--seed-data", action="store_true", help="seed the host through its HTTP API and draw path parameters and bodies from it")
    parser.add_argument("--allow-seed-failures", action="store_true", help="run the legs even when a seed step failed")
    parser.add_argument("--no-build", action="store_true", help="use the host already built under artifacts/")
    parser.add_argument("--host-dir", type=pathlib.Path, metavar="DIR", help="run the host built into this directory (the folder holding Tracon.Api.dll) and build nothing")
    parser.add_argument("--with-ui", action="store_true", help="build the console too (needs Node.js); the default leaves it out")
    parser.add_argument("--serve", action="store_true", help="start the host, print its address, and wait for Ctrl+C instead of running legs")
    parser.add_argument("--output", type=pathlib.Path, default=DEFAULT_OUTPUT, help="directory for the environment, logs and reports")
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    output: pathlib.Path = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    host: Host | None = None
    store = Store(args.store, output, args.database_env)

    def terminate(_signal: int, _frame: Any) -> None:
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, terminate)

    try:
        schemathesis = ensure_venv(output / "venv")

        if not args.no_build and args.host_dir is None:
            build_host(args.with_ui)

        environment = store.start()
        host = Host(environment, output / "host.log", args.host_dir.resolve() if args.host_dir else SAMPLE_OUTPUT)
        host.start()
        print(f"Host ready at {host.base_url} (store {args.store}, image {store.image or 'none'}).")

        seed_file: pathlib.Path | None = None
        seed_steps: list[dict[str, Any]] = []

        if args.seed_data:
            print("Seeding the host through its API ...")
            plan = Seeder(host.base_url, {ROLE_HEADER: "admin"}).run()
            seed_file = output / "seed.json"
            save_seed(plan, seed_file)
            seed_steps = plan.steps

            for step in plan.steps:
                print(f"  seed {'ok  ' if step['ok'] else 'FAIL'} {step['step']}: {step['detail']}")

            broken = [step["step"] for step in plan.steps if not step["ok"]]

            if broken and not args.allow_seed_failures:
                raise FuzzError(
                    f"The seed failed at: {', '.join(broken)}. A leg on a half-filled host measures the missing data, "
                    "not the host; fix the cause or pass --allow-seed-failures to run anyway."
                )

        if args.serve:
            print(f"export HOST={host.base_url}   # then: curl -H '{ROLE_HEADER}: admin' $HOST{API_PREFIX}/agents")

            if seed_file is not None:
                print(f"The seed pools are in {seed_file}; the hooks read them through TRACON_FUZZ_SEED_FILE.")

            print("Ctrl+C stops the host.")

            while True:
                time.sleep(3600)

        document = fetch_json(f"{host.base_url}/openapi/v1.json")
        scope_names = document.get("components", {}).get("schemas", {}).get("ApiKeyScope", {}).get("enum", [])
        legs = expand_legs(args.leg or ["role:admin"], scope_names)

        for leg in legs:
            unknown = [scope for scope in leg.scopes if scope_names and scope not in scope_names]

            if unknown:
                raise FuzzError(f"{', '.join(unknown)} is not an ApiKeyScope. The document lists: {', '.join(scope_names)}.")

        gating = tuple(args.checks.split(",")) if args.checks else GATING_CHECKS
        reporting = () if args.gate_only else tuple(part for part in (args.report_checks if args.report_checks is not None else ",".join(REPORT_CHECKS)).split(",") if part)
        settings = Settings(
            store=args.store,
            examples=args.examples,
            report_examples=args.report_examples or args.examples,
            seed=args.seed,
            workers=args.workers,
            phases=args.phases,
            only=args.only,
            gating=gating,
            reporting=reporting,
            seed_data=args.seed_data,
            output=output,
            schemathesis=schemathesis,
            base_url=host.base_url,
        )
        results = [run_leg(settings, leg, seed_file) for leg in legs]
    except FuzzError as error:
        print(f"openapi-fuzz: {error}", file=sys.stderr)

        return 2
    except KeyboardInterrupt:
        print("openapi-fuzz: interrupted", file=sys.stderr)

        return 130
    finally:
        if host is not None:
            host.stop()

        store.stop()

    summary = format_summary(settings, results, seed_steps)
    (output / "summary.md").write_text(summary, encoding="utf-8")
    print()
    print(summary)
    step_summary = os.environ.get("GITHUB_STEP_SUMMARY")

    if step_summary:
        with open(step_summary, "a", encoding="utf-8") as handle:
            handle.write(summary)

    failed = [result.leg.name for result in results if result.gate_failed]

    if failed:
        print(f"openapi-fuzz: gate failed on {len(failed)} leg(s): {', '.join(failed)}. Replay files: {output}/<leg>/repro.txt", file=sys.stderr)

        return 1

    return 0


