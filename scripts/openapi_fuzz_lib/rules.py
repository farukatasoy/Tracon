#!/usr/bin/env python3
"""Fuzzes the OpenAPI document of the reference host with Schemathesis.

The one entry point for both the scheduled workflow and a developer's machine: the same command
runs in both places, so a finding from the scheduled run can be replayed locally without
translating anything.

What a run does
    1. Builds `samples/Tracon.Api` (skipped with `--no-build`).
    2. Installs the pinned Schemathesis into a virtual environment under `artifacts/`.
    3. Starts the host on a free loopback port in the `Staging` environment (no user secrets),
       with only the `echo` model provider, the demonstration roles on, and the chosen store.
    4. Optionally seeds the host through its own HTTP API (`--seed-data`), so requests can get
       past "no such resource".
    5. Runs every leg (`--leg`) against `/openapi/v1.json`, one Schemathesis invocation per
       check family, and prints a summary table.
    6. Stops the host and any database container it started.

The exit code is 1 when any gating check found something and 2 when the run could not be set up.
A finding is never silenced by a flag here: what the run accepts is written in
`ACCEPTED_ANSWERS` below, one status per operation, and the summary prints how often each accepted
answer was seen.

Standard library only. Schemathesis itself lives in the virtual environment and is never a
dependency of a shipped package.
"""

from __future__ import annotations

import argparse
import base64
import dataclasses
import hashlib
import json
import os
import pathlib
import re
import secrets
import shutil
import signal
import socket
import subprocess
import sys
import time
import urllib.error
import urllib.request
import uuid
import zlib
from collections.abc import Callable, Iterable, Mapping, Sequence
from typing import Any

ROOT = pathlib.Path(__file__).resolve().parents[2]
SCRIPTS = ROOT / "scripts"
REQUIREMENTS = SCRIPTS / "openapi-fuzz-requirements.txt"
HOOKS = SCRIPTS / "openapi_fuzz_hooks.py"
SAMPLE_PROJECT = ROOT / "samples" / "Tracon.Api" / "Tracon.Api.csproj"
SAMPLE_OUTPUT = ROOT / "artifacts" / "bin" / "Tracon.Api" / "release"
DEFAULT_OUTPUT = ROOT / "artifacts" / "openapi-fuzz"

SCHEMATHESIS_VERSION = "4.36.4"
"""Must equal the version pinned in the requirements file; a test compares the two."""

DEFAULT_SEED = 20261101
DEFAULT_EXAMPLES = 100

API_PREFIX = "/tracon/api"
ROLE_HEADER = "X-Tracon-Demo-Role"
ROLES = ("admin", "operator", "reader", "anonymous")

# The checks that fail a leg. Each one has been driven to zero findings on the in-memory store, as the admin
# role, before it was listed here. The published document is a shipped claim, so a response that departs from its
# schema is a defect: `response_schema_conformance` gates. So does `content_type_conformance`: the download of an
# attachment answers with the stored file's own media type and the document lists `*/*` for it, and a refused role
# answers with a problem document once the host asked for it, so no answer of the reference host has a media type the
# document does not list.
GATING_CHECKS = (
    "not_a_server_error",
    "unsupported_method",
    "response_schema_conformance",
    "content_type_conformance",
)
# Measured and printed with a count on every run, never failing a leg. Each stays here for a reason that is written
# in the code, not in a flag, and the reason is what has to change before it can gate:
#   * status_code_conformance: most operations list no 4xx at all (124 of 182 when this was written; the document
#     names the statuses of a handler's own answers, not the shared ones: 400, 401, 403, 404, 503; 415 is listed on
#     every operation that takes a body), so the
#     check cannot pass without documenting every shared answer on every operation. That is a decision about the
#     published document and about the generated clients (each listed status becomes a typed exception), and it is
#     not taken yet. The 401 and 403 of a refused role carry a problem document only for a host that calls
#     UseProblemDetailsOnDenial, so a listed 401/403 would be true for that host and not for another.
REPORT_CHECKS = (
    "status_code_conformance",
)

# The one kind of server status the run accepts, per operation: an answer that says "this host cannot do that" and is
# documented as such, from a capability the reference host does not register. Anything else from these operations
# (500, a different 5xx) and the same status from any other operation still fails the run. The summary prints how
# often each entry answered, so an entry that stops being exercised shows up as a zero instead of staying forever.
#
# Adding an entry is a decision about the HTTP contract, not a way to quiet a run. It lives here, in code, and not in
# the Schemathesis configuration file: the configuration applies only the first of several per-operation entries.
ACCEPTED_ANSWERS: Mapping[tuple[str, str], int] = {
    # No vector store is registered: documented as 501 in the OpenAPI document.
    ("GET", "/tracon/api/knowledge"): 501,
    ("GET", "/tracon/api/knowledge/{collection}/documents"): 501,
    ("POST", "/tracon/api/knowledge/{collection}/documents"): 501,
    ("DELETE", "/tracon/api/knowledge/{collection}/documents/{sourceId}"): 501,
    ("POST", "/tracon/api/knowledge/{collection}/search"): 501,
    # No speech provider is registered: voices, speak and health all document the 501.
    ("GET", "/tracon/api/voice/voices"): 501,
    ("POST", "/tracon/api/voice/speak"): 501,
    ("GET", "/tracon/api/voice/health"): 501,
    # Branching copies rows, which only a SQL store can do: documented as 501.
    ("POST", "/tracon/api/sessions/{sessionId}/branch"): 501,
    # These four connect to the registered MCP server to answer, and the seed registers one at an address that never
    # resolves. "The upstream could not be reached" is the correct 502 (documented), and it does not echo the address.
    ("GET", "/tracon/api/mcp-servers/{name}/prompts"): 502,
    ("POST", "/tracon/api/mcp-servers/{name}/prompts/{prompt}"): 502,
    ("GET", "/tracon/api/mcp-servers/{name}/resources"): 502,
    ("GET", "/tracon/api/mcp-servers/{name}/resources/read"): 502,
}


def is_event_stream(headers: Mapping[str, Any]) -> bool:
    """Whether a response is a server-sent event stream, from its headers (names in any letter case)."""
    for name, value in headers.items():
        if name.lower() != "content-type":
            continue

        values = value if isinstance(value, (list, tuple)) else [value]

        return any(str(item).split(";", 1)[0].strip().lower() == "text/event-stream" for item in values)

    return False


def accepts_answer(method: str, template: str, status: int) -> bool:
    """Whether a server status from this operation is one the run accepts."""
    return ACCEPTED_ANSWERS.get((method.upper(), template)) == status


def accepted_answer_counts(stats: Mapping[str, Any]) -> dict[str, int]:
    """How often each listed operation gave its accepted answer, zero included.

    A zero is the point: the entry was not exercised in this run, either because the store or the seed makes the
    operation answer something else, or because the entry is stale.
    """
    responses: Mapping[str, Mapping[str, int]] = stats.get("responses", {})

    return {
        f"{method} {template} -> {status}": responses.get(f"{method} {template}", {}).get(str(status), 0)
        for (method, template), status in ACCEPTED_ANSWERS.items()
    }


# What a role may NOT do, read from the answers the leg collected. The roles are nested (reader inside operator inside
# admin), so a lower role answered with 2xx on something above it is an authorization gap that no 5xx would show.
# Only the two ends are checked here, where the expectation needs no list of which endpoint is admin-only:
#   * the reader reads: a 2xx on anything but GET is a gap, except the posts that only compute or search;
#   * the anonymous caller (no role header) is refused everywhere except the routes that are open on purpose.
READER_MAY_POST = (
    "POST /tracon/api/agents/{name}/estimate",  # prices a run without starting one
    "POST /tracon/api/knowledge/{collection}/search",  # reads and writes nothing
    "POST /tracon/a2a/",  # the external surface answers to its own scope and the loopback rule, not to a role
)
ANONYMOUS_MAY_REACH = (
    "GET /tracon/api/meta",  # the console learns the authentication method here, before it can ask for anything
    "GET /tracon/api/mcp-servers/{name}/oauth/callback",  # the provider's redirect carries no role
    "GET /tracon/a2a/",  # the agent card
    "POST /tracon/a2a/",  # see above: loopback is the local operator
)


def role_violations(role: str, stats: Mapping[str, Any]) -> list[str]:
    """Operations that answered 2xx to a role that must not get it, with the statuses seen."""
    responses: Mapping[str, Mapping[str, int]] = stats.get("responses", {})
    found: list[str] = []

    for operation, counts in sorted(responses.items()):
        if not any(code.startswith("2") for code in counts):
            continue

        method = operation.split(" ", 1)[0]
        allowed: tuple[str, ...]

        if role == "reader":
            if method == "GET":
                continue

            allowed = READER_MAY_POST
        elif role == "anonymous":
            allowed = ANONYMOUS_MAY_REACH
        else:
            continue

        if not any(operation.startswith(prefix) for prefix in allowed):
            succeeded = {code: count for code, count in counts.items() if code.startswith("2")}
            found.append(f"{operation} answered {succeeded} to the {role} leg")

    return found


def scope_violations(scopes: Sequence[str], stats: Mapping[str, Any]) -> list[str]:
    """Writes that answered 2xx to a key whose only scopes are read scopes.

    A key narrows the admin role, so a key with `RunsRead` alone must read and nothing else. The names of the read
    scopes end in `Read`; the same few posts that only compute or search are allowed as for the reader role.
    """
    if not scopes or not all(scope.endswith("Read") for scope in scopes):
        return []

    return [
        violation.replace("the reader leg", f"a key with only {'+'.join(scopes)}")
        for violation in role_violations("reader", stats)
    ]


STORES = ("memory", "sqlite", "postgres", "sqlserver")
POSTGRES_IMAGE = "pgvector/pgvector:pg18"
SQLSERVER_IMAGE = "mcr.microsoft.com/mssql/server:2022-latest"
CONTAINER_PREFIX = "tracon-fuzz-"
DATABASE_READY_SECONDS = 240
HOST_READY_SECONDS = 180
BUILD_PARALLELISM = 3

# Environment variables that would change what the host does. They are removed from the child's
# environment so a developer's own configuration cannot leak into a run.
SCRUBBED_PREFIXES = ("TRACON", "ASPNETCORE_", "DOTNET_ENVIRONMENT", "OTEL_")

DISPOSABLE_COUNT = 12
"""How many throwaway copies of each deletable resource the seed makes; DELETE draws only from them."""

INJECT_PERCENT = 60
BODY_PERCENT = 50

UNREACHABLE_BASE = "https://fuzz-target.invalid"
"""Where the seeded webhooks and MCP servers point. The `.invalid` top-level domain never resolves, so a webhook that
fires or an MCP server the host connects to sends nothing anywhere, and the host answers with its "upstream could not be
reached" error instead of talking to a real site."""

_NOT_SET = object()


class FuzzError(Exception):
    """The run could not be set up or could not continue."""


# --------------------------------------------------------------------------
# Legs
# --------------------------------------------------------------------------


@dataclasses.dataclass(frozen=True)
class Leg:
    """One identity the run presents to the host.

    `role` is the demonstration role header (`anonymous` sends none). `scopes` is empty for a leg
    without an API key; otherwise the leg carries a key with exactly those scopes next to the
    `admin` role, because a key narrows a role and never widens it.
    """

    role: str
    scopes: tuple[str, ...] = ()

    @property
    def name(self) -> str:
        if self.scopes:
            return "scope-" + "+".join(self.scopes)

        return "role-" + self.role


def parse_leg(text: str) -> Leg:
    """Parses `role:<name>` or `scope:<Name>[+<Name>...]`."""
    kind, _, value = text.partition(":")

    if kind == "role" and value in ROLES:
        return Leg(role=value)

    if kind == "scope" and value:
        names = tuple(part for part in value.split("+") if part)

        if names and all(re.fullmatch(r"[A-Za-z]+", name) for name in names):
            return Leg(role="admin", scopes=names)

    raise FuzzError(f"'{text}' is not a leg. Use role:{{{'|'.join(ROLES)}}}, scope:<Scope>[+<Scope>], roles:all or scopes:each.")


def expand_legs(specs: Sequence[str], scope_names: Sequence[str]) -> list[Leg]:
    """Expands `roles:all` and `scopes:each`; keeps order and drops duplicates."""
    legs: list[Leg] = []

    for spec in specs:
        if spec == "roles:all":
            expanded = [Leg(role=role) for role in ROLES]
        elif spec == "scopes:each":
            if not scope_names:
                raise FuzzError("'scopes:each' needs the ApiKeyScope values from the OpenAPI document, and it lists none.")

            expanded = [Leg(role="admin", scopes=(name,)) for name in scope_names]
        else:
            expanded = [parse_leg(spec)]

        for leg in expanded:
            if leg not in legs:
                legs.append(leg)

    return legs


def leg_headers(leg: Leg) -> list[str]:
    """The `-H` values of a leg. The API key is not among them; the hooks add it."""
    return [] if leg.role == "anonymous" else [f"{ROLE_HEADER}: {leg.role}"]


# --------------------------------------------------------------------------
# What the run saw
# --------------------------------------------------------------------------


class RunStats:
    """Per-operation response and check counts, written by the hooks and read by the summary."""

    def __init__(self) -> None:
        self.responses: dict[str, dict[str, int]] = {}
        self.checks: dict[str, dict[str, dict[str, int]]] = {}
        self.failure_statuses: dict[str, dict[str, int]] = {}

    def record_response(self, operation: str, status: int) -> None:
        counts = self.responses.setdefault(operation, {})
        key = str(status)
        counts[key] = counts.get(key, 0) + 1

    def record_check(self, check: str, operation: str, outcome: str, status: int | None = None) -> None:
        per_operation = self.checks.setdefault(check, {}).setdefault(operation, {})
        per_operation[outcome] = per_operation.get(outcome, 0) + 1

        if outcome == "failure" and status is not None:
            by_status = self.failure_statuses.setdefault(check, {})
            by_status[str(status)] = by_status.get(str(status), 0) + 1

    def to_json(self) -> dict[str, Any]:
        return {"responses": self.responses, "checks": self.checks, "failureStatuses": self.failure_statuses}


@dataclasses.dataclass(frozen=True)
class Coverage:
    """How far into the host the requests of a leg got."""

    operations: int
    requests: int
    only_not_found: tuple[str, ...]
    only_refused: tuple[str, ...]
    never_succeeded: tuple[str, ...]
    statuses: Mapping[str, int]
    status_501: Mapping[str, int]


def summarize_coverage(stats: Mapping[str, Any]) -> Coverage:
    """Folds the response counts of a leg into the numbers the summary prints.

    `only_not_found` holds operations that saw 404 and nothing else: a request that never found
    its resource tells nothing about the code behind it. `only_refused` holds operations that saw
    only 401 or 403 (the identity of the leg is not allowed there). `never_succeeded` holds those
    that never saw a 2xx.

    A 405 does not count against either list: Schemathesis sends every operation the HTTP methods
    it does not define, and those probes answer 405 whatever the operation does with a real request.
    """
    responses: Mapping[str, Mapping[str, int]] = stats.get("responses", {})
    totals: dict[str, int] = {}
    not_found: list[str] = []
    refused: list[str] = []
    never: list[str] = []
    in_501: dict[str, int] = {}
    requests = 0

    for operation, counts in sorted(responses.items()):
        codes = set(counts)
        requests += sum(counts.values())

        for code, count in counts.items():
            totals[code] = totals.get(code, 0) + count

        real = codes - {"405"}

        if real == {"404"}:
            not_found.append(operation)

        if real and real <= {"401", "403"}:
            refused.append(operation)

        if not any(code.startswith("2") for code in codes):
            never.append(operation)

        if "501" in counts:
            in_501[operation] = counts["501"]

    return Coverage(
        operations=len(responses),
        requests=requests,
        only_not_found=tuple(not_found),
        only_refused=tuple(refused),
        never_succeeded=tuple(never),
        statuses=dict(sorted(totals.items())),
        status_501=in_501,
    )


def check_failures(stats: Mapping[str, Any]) -> dict[str, int]:
    """Number of failed check evaluations per check name."""
    failed: dict[str, int] = {}

    for check, per_operation in stats.get("checks", {}).items():
        count = sum(outcomes.get("failure", 0) for outcomes in per_operation.values())

        if count:
            failed[check] = count

    return failed


_TEST_CASES = re.compile(r"(\d+) generated, (?:(\d+) found (\d+) unique failures?|(\d+) passed)")
_FAILURE_LINE = re.compile(r"^\s*❌\s+(ST\d+)\s+(.+?):\s+(\d+)\s*$", re.MULTILINE)
_ERROR_LINE = re.compile(r"^\s*🚫\s+(.+?):\s+(\d+)\s*$", re.MULTILINE)
_CURL_LINE = re.compile(r"^\s{4}(curl .+)$", re.MULTILINE)
_OPERATION_HEADER = re.compile(r"^_{3,} (.+?) _{3,}$", re.MULTILINE)


def parse_failure_groups(log: str) -> dict[str, int]:
    """Failure groups of the Schemathesis summary, for example `{"ST101 Server error": 3}`.

    Operations that could not be tested at all ("Runtime Error: 181") are listed too, under their own title: a run in
    which nothing was tested is a failed run, never a quiet one.
    """
    groups = {f"{code} {title}": int(count) for code, title, count in _FAILURE_LINE.findall(log)}

    for title, count in _ERROR_LINE.findall(log):
        if not title.startswith("Stateful"):
            groups[f"error: {title}"] = int(count)

    return groups


def parse_test_cases(log: str) -> int:
    """How many test cases Schemathesis says it generated, or 0."""
    match = _TEST_CASES.search(log)

    return int(match.group(1)) if match else 0


def extract_repro(log: str, base_url: str) -> list[str]:
    """The `curl` lines of the failures, with the ephemeral host replaced by `$HOST`.

    The port of a run is chosen per run, so a line that names it cannot be pasted a day later.
    `--serve` starts a host and prints the value to put in `HOST`.
    """
    lines: list[str] = []
    operation = ""

    for raw in log.splitlines():
        header = _OPERATION_HEADER.match(raw)

        if header:
            operation = header.group(1).strip()
            continue

        match = _CURL_LINE.match(raw)

        if match:
            line = match.group(1).replace(base_url.rstrip("/"), "$HOST")
            lines.append(f"# {operation}\n{line}" if operation else line)

    return lines


# --------------------------------------------------------------------------
# Seed data
# --------------------------------------------------------------------------

# Which pool each path parameter of a route draws from. The first rule that matches a route wins.
# A pool name is a kind of resource; the seed fills the pools and the hooks draw from them.
PATH_POOL_RULES: tuple[tuple[str, Mapping[str, str]], ...] = (
    (r"^/tracon/agui/\{agentName\}$", {"agentName": "agent"}),
    (r"^/tracon/api/agents/\{name\}/versions/\{a\}/diff/\{b\}$", {"name": "agent", "a": "version", "b": "version"}),
    (r"^/tracon/api/agents/\{name\}", {"name": "agent"}),
    (r"^/tracon/api/api-keys/\{id\}$", {"id": "api-key"}),
    (r"^/tracon/api/approvals/rules/\{ruleId\}$", {"ruleId": "approval-rule"}),
    (r"^/tracon/api/approvals/\{id\}", {"id": "approval"}),
    (r"^/tracon/api/attachments/\{id\}$", {"id": "attachment"}),
    (r"^/tracon/api/audit/\{entity\}$", {"entity": "audit-entity"}),
    (r"^/tracon/api/data-subjects/\{id\}", {"id": "data-subject"}),
    (r"^/tracon/api/evals/runs/\{id\}", {"id": "eval-run"}),
    (r"^/tracon/api/evals/\{name\}/cases/from-run/\{runId\}$", {"name": "eval-suite", "runId": "run"}),
    (r"^/tracon/api/evals/\{name\}", {"name": "eval-suite"}),
    (r"^/tracon/api/experiments/\{name\}", {"name": "experiment"}),
    (r"^/tracon/api/jobs/\{id\}", {"id": "job"}),
    (r"^/tracon/api/knowledge/\{collection\}", {"collection": "collection", "sourceId": "collection"}),
    (r"^/tracon/api/mcp-servers/\{name\}", {"name": "mcp-server", "prompt": "mcp-prompt"}),
    (r"^/tracon/api/models/health/\{provider\}$", {"provider": "provider"}),
    (r"^/tracon/api/quotas/\{id\}$", {"id": "quota"}),
    (r"^/tracon/api/retention/\{target\}$", {"target": "retention-target"}),
    (r"^/tracon/api/runs/\{a\}/compare/\{b\}$", {"a": "run", "b": "run"}),
    (r"^/tracon/api/runs/\{runId\}/feedback/\{scoreId\}$", {"runId": "run", "scoreId": "score"}),
    (r"^/tracon/api/runs/\{runId\}", {"runId": "run"}),
    (r"^/tracon/api/schedules/\{name\}", {"name": "schedule"}),
    (r"^/tracon/api/sessions/\{sessionId\}", {"sessionId": "session"}),
    (r"^/tracon/api/skill-script-grants/\{skillName\}$", {"skillName": "skill"}),
    (r"^/tracon/api/skills/\{name\}", {"name": "skill"}),
    (r"^/tracon/api/tenants/\{slug\}$", {"slug": "tenant"}),
    (r"^/tracon/api/tenants/\{tenantId\}/providers/\{provider\}$", {"tenantId": "tenant-id", "provider": "tenant-provider"}),
    (r"^/tracon/api/tenants/\{tenantId\}", {"tenantId": "tenant-id"}),
    (r"^/tracon/api/triggers/\{tenantId\}/\{name\}$", {"tenantId": "tenant-id", "name": "trigger"}),
    (r"^/tracon/api/triggers/\{name\}$", {"name": "trigger"}),
    (r"^/tracon/api/webhooks/\{name\}", {"name": "webhook"}),
    (r"^/tracon/api/workflows/runs/\{runId\}", {"runId": "workflow-run"}),
    (r"^/tracon/api/workflows/\{name\}/(run|graph)$", {"name": "workflow"}),
    (r"^/tracon/api/workflows/\{name\}/versions/\{a\}/diff/\{b\}$", {"name": "workflow-def", "a": "version", "b": "version"}),
    (r"^/tracon/api/workflows/\{name\}", {"name": "workflow-def"}),
    (r"^/tracon/v1/conversations/\{conversationId\}", {"conversationId": "conversation"}),
)

# A request body the host accepts, per route. `{name}` stands for the route's own `name` value, so a
# body that must repeat the name in the path does. Half of the requests to these routes carry the
# generated body, half this one: the generated half finds the crashes, this half reaches the code
# behind the validation.
_AGENT_BODY = {"name": "{name}", "instructions": "Answer briefly.", "model": {"provider": "echo", "model": "echo-1"}}
GOOD_BODIES: Mapping[tuple[str, str], Any] = {
    ("POST", "/tracon/api/agents"): {**_AGENT_BODY, "name": "fuzz-created-{n}"},
    ("PUT", "/tracon/api/agents/{name}"): _AGENT_BODY,
    ("POST", "/tracon/api/agents/validate"): {**_AGENT_BODY, "name": "fuzz-validated"},
    ("POST", "/tracon/agui/{agentName}"): {
        "threadId": "fuzz-thread",
        "runId": "fuzz-run",
        "messages": [{"id": "fuzz-message", "role": "user", "content": "hello"}],
        "tools": [],
        "context": [],
        "state": {},
        "forwardedProps": {},
    },
    ("POST", "/tracon/api/agents/{name}/run"): {"message": "hello"},
    ("POST", "/tracon/api/agents/{name}/estimate"): {"message": "hello"},
    ("POST", "/tracon/api/api-keys"): {"name": "fuzz-created-{n}", "scopes": ["RunsRead"]},
    ("PUT", "/tracon/api/evals/{name}"): {"agentName": "fuzz-agent", "checks": []},
    ("PUT", "/tracon/api/evals/{name}/cases"): [{"query": "hello", "expectedOutput": "hello"}],
    ("POST", "/tracon/api/evals/{name}/run"): {},
    ("PUT", "/tracon/api/experiments/{name}"): {
        "agentName": "fuzz-agent",
        "variants": [{"name": "a", "version": 1, "weight": 50}, {"name": "b", "version": 2, "weight": 50}],
    },
    ("PUT", "/tracon/api/mcp-servers/{name}"): {"endpoint": UNREACHABLE_BASE + "/mcp", "transport": "StreamableHttp", "enabled": True},
    ("PUT", "/tracon/api/quotas"): {"period": "Daily", "maxRuns": 1000, "enabled": True},
    ("PUT", "/tracon/api/retention/{target}"): {"maxAgeDays": 30, "archive": False, "enabled": False},
    ("POST", "/tracon/api/runs/{runId}/feedback"): {"kind": "Stars", "value": 4},
    ("PUT", "/tracon/api/skills/{name}"): {"name": "{name}", "description": "A skill.", "instructions": "Do the thing."},
    ("PUT", "/tracon/api/tenants/{slug}"): {"displayName": "Fuzz tenant"},
    ("PUT", "/tracon/api/workflows/{name}"): {"kind": "Sequential", "agentNames": ["fuzz-agent", "support"], "responseMode": "SingleAnswer"},
    ("PUT", "/tracon/api/tenants/{tenantId}/providers/{provider}"): {"apiKeyConfigurationName": "Tracon:ProviderKeys:fuzz"},
    ("PUT", "/tracon/api/triggers/{name}"): {
        "targetKind": "Agent",
        "targetName": "fuzz-agent",
        "signingSecretConfigurationName": "Tracon:TriggerSecrets:fuzz",
        "payloadMode": "WholeBody",
        "enabled": True,
    },
    ("PUT", "/tracon/api/webhooks/{name}"): {"url": UNREACHABLE_BASE + "/hook", "events": ["run.completed"], "enabled": True},
    ("POST", "/tracon/api/approvals/rules"): {"toolName": "cancel_order"},
    ("POST", "/tracon/v1/chat/completions"): {"model": "fuzz-agent", "messages": [{"role": "user", "content": "hello"}]},
    ("POST", "/tracon/v1/responses"): {"model": "fuzz-agent", "input": "hello"},
}
