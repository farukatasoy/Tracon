"""Seeding plan and deterministic sample resource seeder for OpenAPI fuzz runs."""
from __future__ import annotations

from .rules import *  # noqa: F401, F403
from .rules import _AGENT_BODY, _CURL_LINE, _ERROR_LINE, _FAILURE_LINE, _NOT_SET, _OPERATION_HEADER, _TEST_CASES  # noqa: F401



def pool_kinds_for(template: str) -> Mapping[str, str]:
    """The pool each path parameter of `template` draws from, or an empty mapping."""
    for pattern, kinds in PATH_POOL_RULES:
        if re.match(pattern, template):
            return kinds

    return {}


def stable_hash(value: Any) -> int:
    """A hash of `value` that is the same in every process, unlike `hash()` on strings."""
    return zlib.crc32(json.dumps(value, sort_keys=True, default=str).encode("utf-8"))


@dataclasses.dataclass
class SeedPlan:
    """What the seeded host holds, by kind of resource.

    `stable` values are read, updated and started again and again; `disposable` ones exist to be
    deleted. A DELETE draws only from `disposable`, so the first delete of a run cannot remove the
    resource every later request depends on.
    """

    stable: dict[str, list[str]] = dataclasses.field(default_factory=dict)
    disposable: dict[str, list[str]] = dataclasses.field(default_factory=dict)
    steps: list[dict[str, Any]] = dataclasses.field(default_factory=list)

    def add(self, kind: str, *values: str, disposable: bool = False) -> None:
        target = self.disposable if disposable else self.stable
        bucket = target.setdefault(kind, [])

        for value in values:
            if value and value not in bucket:
                bucket.append(value)

    def to_json(self) -> dict[str, Any]:
        return {
            "stable": self.stable,
            "disposable": self.disposable,
            "steps": self.steps,
            "injectPercent": INJECT_PERCENT,
            "bodyPercent": BODY_PERCENT,
        }


def save_seed(plan: SeedPlan, path: pathlib.Path) -> None:
    path.write_text(json.dumps(plan.to_json(), indent=1, sort_keys=True), encoding="utf-8")


def load_seed(path: pathlib.Path) -> SeedPlan:
    data = json.loads(path.read_text(encoding="utf-8"))

    return SeedPlan(stable=data.get("stable", {}), disposable=data.get("disposable", {}), steps=data.get("steps", []))


@dataclasses.dataclass(frozen=True)
class SeedChoice:
    """What the hooks put into a generated case. A `None` path means "leave it"."""

    path_parameters: dict[str, Any] | None
    has_body: bool
    body: Any = None


def choose_seed(
    plan: SeedPlan,
    *,
    method: str,
    template: str,
    path_parameters: Mapping[str, Any] | None,
    variation: Any = None,
) -> SeedChoice:
    """Decides, from the case alone, whether to swap in seeded values.

    The decision is a function of the generated case, never of a random source, so a failing
    case that Schemathesis shrinks or replays is rebuilt the same way. `variation` is whatever else
    the generator drew (the query and the body): an operation with no path parameter would
    otherwise hash to the same number for every case and be seeded always or never.
    """
    verb = method.upper()
    digest = stable_hash([verb, template, path_parameters or {}, variation])
    kinds = pool_kinds_for(template)
    merged: dict[str, Any] | None = None

    if kinds and path_parameters is not None and digest % 100 < INJECT_PERCENT:
        candidate = dict(path_parameters)
        changed = False

        for position, (parameter, kind) in enumerate(sorted(kinds.items())):
            pool = plan.disposable.get(kind, []) if verb == "DELETE" else plan.stable.get(kind, [])

            if pool and parameter in candidate:
                candidate[parameter] = pool[(digest >> (position * 4 + 3)) % len(pool)]
                changed = True

        merged = candidate if changed else None

    template_body = GOOD_BODIES.get((verb, template))

    if template_body is None or (digest >> 11) % 100 >= BODY_PERCENT:
        return SeedChoice(path_parameters=merged, has_body=False)

    values = merged if merged is not None else dict(path_parameters or {})

    return SeedChoice(path_parameters=merged, has_body=True, body=_render_body(template_body, values, digest))


def _render_body(template: Any, values: Mapping[str, Any], digest: int) -> Any:
    """Replaces `{name}` and `{n}` markers in the strings of a body template."""
    if isinstance(template, str):
        text = template.replace("{n}", f"{digest:08x}")

        for key, value in values.items():
            text = text.replace("{" + key + "}", str(value))

        return text

    if isinstance(template, list):
        return [_render_body(item, values, digest) for item in template]

    if isinstance(template, dict):
        return {key: _render_body(item, values, digest) for key, item in template.items()}

    return template


class Seeder:
    """Fills the host through its own HTTP API. A step that fails is recorded and skipped."""

    def __init__(self, base_url: str, headers: Mapping[str, str]) -> None:
        self.base = base_url.rstrip("/")
        self.headers = dict(headers)
        self.plan = SeedPlan()
        self.token = uuid.uuid4().hex[:8]

    def call(
        self,
        method: str,
        path: str,
        body: Any = _NOT_SET,
        *,
        headers: Mapping[str, str] | None = None,
        content: bytes | None = None,
        content_type: str | None = None,
        timeout: float = 60,
    ) -> tuple[int, Any]:
        data = content
        merged = dict(self.headers)

        if body is not _NOT_SET:
            data = json.dumps(body).encode("utf-8")
            merged["Content-Type"] = "application/json"

        if content_type:
            merged["Content-Type"] = content_type

        merged.update(headers or {})
        request = urllib.request.Request(self.base + path, data=data, method=method, headers=merged)

        try:
            with urllib.request.urlopen(request, timeout=timeout) as response:
                raw = response.read()
                status = response.status
        except urllib.error.HTTPError as error:
            raw = error.read()
            status = error.code

        try:
            return status, json.loads(raw) if raw else None
        except ValueError:
            return status, raw.decode("utf-8", "replace")

    def step(self, name: str, action: Callable[[], str]) -> bool:
        try:
            detail = action()
            self.plan.steps.append({"step": name, "ok": True, "detail": detail})

            return True
        except Exception as error:  # noqa: BLE001 - a seed step must never end the run
            self.plan.steps.append({"step": name, "ok": False, "detail": f"{type(error).__name__}: {error}"})

            return False

    def _expect(self, label: str, result: tuple[int, Any], ok: Iterable[int] = (200, 201, 202, 204)) -> Any:
        status, payload = result

        if status not in tuple(ok):
            snippet = json.dumps(payload)[:160] if not isinstance(payload, str) else payload[:160]
            raise FuzzError(f"{label} answered {status}: {snippet}")

        return payload

    def named(self, prefix: str, index: int | None = None) -> str:
        return f"{prefix}-{self.token}" if index is None else f"{prefix}-{self.token}-{index}"

    def _put_each(self, kind: str, route: str, builder: Callable[[str], Any], prefix: str) -> None:
        """Creates one stable and `DISPOSABLE_COUNT` disposable resources with PUT."""
        stable = self.named(prefix)
        self._expect(kind, self.call("PUT", f"{API_PREFIX}/{route}/{stable}", builder(stable)))
        self.plan.add(kind, stable)

        for index in range(DISPOSABLE_COUNT):
            name = self.named(prefix, index)
            self._expect(kind, self.call("PUT", f"{API_PREFIX}/{route}/{name}", builder(name)))
            self.plan.add(kind, name, disposable=True)

    def run(self) -> SeedPlan:
        agent = "fuzz-agent"
        echo = {"provider": "echo", "model": "echo-1"}

        def definition(name: str, instructions: str = "Answer briefly.") -> dict[str, Any]:
            return {"name": name, "instructions": instructions, "model": echo}

        def agents() -> str:
            status, payload = self.call("GET", f"{API_PREFIX}/agents")
            code = [item["name"] for item in payload if item.get("origin") == "Code"] if status == 200 else []

            self.call("DELETE", f"{API_PREFIX}/agents/{agent}")
            self._expect("agent", self.call("POST", f"{API_PREFIX}/agents", definition(agent)))
            self._expect("agent", self.call("PUT", f"{API_PREFIX}/agents/{agent}", definition(agent, "Answer very briefly.")))
            self.plan.add("agent", agent, *[name for name in ("support", "summarizer", "router") if name in code])
            self.plan.add("version", "1", "2")

            for index in range(DISPOSABLE_COUNT):
                name = self.named("fuzz-del-agent", index)
                self._expect("agent", self.call("POST", f"{API_PREFIX}/agents", definition(name)))
                self.plan.add("agent", name, disposable=True)

            return f"{agent} v2 + {DISPOSABLE_COUNT} disposable, {len(code)} code-defined agents seen"

        self.step("agents", agents)

        def runs() -> str:
            made = []

            for index in range(2):
                session = self.named("fuzz-session", index)
                payload = self._expect(
                    "agent run",
                    self.call(
                        "POST",
                        f"{API_PREFIX}/agents/{agent}/run",
                        {"message": f"hello {index}", "sessionId": session},
                        headers={"Idempotency-Key": f"{self.token}-run-{index}"},
                    ),
                )
                made.append(payload["runId"])
                self.plan.add("run", payload["runId"])
                self.plan.add("session", session)

            for index in range(DISPOSABLE_COUNT):
                session = self.named("fuzz-del-session", index)
                payload = self._expect(
                    "agent run",
                    self.call(
                        "POST",
                        f"{API_PREFIX}/agents/{agent}/run",
                        {"message": "bye", "sessionId": session},
                        headers={"Idempotency-Key": f"{self.token}-del-{index}"},
                    ),
                )
                self.plan.add("session", session, disposable=True)
                self.plan.add("run", payload["runId"], disposable=True)

            return f"{len(made)} runs, {1 + DISPOSABLE_COUNT} sessions"

        self.step("runs", runs)

        def feedback() -> str:
            run_id = self.plan.stable["run"][0]
            payload = self._expect("feedback", self.call("POST", f"{API_PREFIX}/runs/{run_id}/feedback", {"kind": "Stars", "value": 4}))
            identifier = payload.get("id") if isinstance(payload, dict) else None
            self.plan.add("score", str(identifier))

            return f"score {identifier}"

        self.step("feedback", feedback)

        def api_keys() -> str:
            for index in range(DISPOSABLE_COUNT + 1):
                payload = self._expect("api key", self.call("POST", f"{API_PREFIX}/api-keys", {"name": self.named("fuzz-key", index), "scopes": ["RunsRead"]}))
                self.plan.add("api-key", payload["record"]["id"], disposable=index > 0)

            return f"{DISPOSABLE_COUNT + 1} keys"

        self.step("api keys", api_keys)

        def workflow_definitions() -> str:
            # A workflow defined in code has no editable definition (GET, DELETE, versions answer 404 for it), so the
            # routes that read or change a definition draw from definitions saved here.
            body = {"kind": "Sequential", "agentNames": [agent, "support"], "responseMode": "SingleAnswer"}
            reversed_body = {**body, "agentNames": ["support", agent]}
            stable = self.named("fuzz-wf")
            self._expect("workflow", self.call("PUT", f"{API_PREFIX}/workflows/{stable}", body))
            self._expect("workflow", self.call("PUT", f"{API_PREFIX}/workflows/{stable}", reversed_body))
            self.plan.add("workflow-def", stable)

            for index in range(DISPOSABLE_COUNT):
                name = self.named("fuzz-del-wf", index)
                self._expect("workflow", self.call("PUT", f"{API_PREFIX}/workflows/{name}", body))
                self.plan.add("workflow-def", name, disposable=True)

            return f"{stable} v2 + {DISPOSABLE_COUNT} disposable"

        self.step("workflow definitions", workflow_definitions)
        self.step("webhooks", lambda: self._put_each("webhook", "webhooks", lambda _: {"url": UNREACHABLE_BASE + "/hook", "events": ["run.completed"], "enabled": True}, "fuzz-hook") or "webhooks")
        self.step(
            "triggers",
            lambda: self._put_each(
                "trigger",
                "triggers",
                lambda _: {"targetKind": "Agent", "targetName": agent, "signingSecretConfigurationName": "Tracon:TriggerSecrets:fuzz", "payloadMode": "WholeBody", "enabled": True},
                "fuzz-trigger",
            )
            or "triggers",
        )
        self.step("mcp servers", lambda: self._put_each("mcp-server", "mcp-servers", lambda _: {"endpoint": UNREACHABLE_BASE + "/mcp", "transport": "StreamableHttp", "enabled": True}, "fuzz-mcp") or "mcp servers")
        self.step("skills", lambda: self._put_each("skill", "skills", lambda name: {"name": name, "description": "A skill.", "instructions": "Do the thing."}, "fuzz-skill") or "skills")
        self.step(
            "experiments",
            lambda: self._put_each(
                "experiment",
                "experiments",
                lambda _: {"agentName": agent, "variants": [{"name": "a", "version": 1, "weight": 50}, {"name": "b", "version": 2, "weight": 50}]},
                "fuzz-exp",
            )
            or "experiments",
        )

        def evals() -> str:
            self._put_each("eval-suite", "evals", lambda _: {"agentName": agent, "checks": []}, "fuzz-suite")
            suite = self.plan.stable["eval-suite"][0]
            self._expect("eval cases", self.call("PUT", f"{API_PREFIX}/evals/{suite}/cases", [{"query": "hello", "expectedOutput": "hello"}]))
            payload = self._expect("eval run", self.call("POST", f"{API_PREFIX}/evals/{suite}/run", {}))
            self.plan.add("eval-run", payload["id"])
            self.plan.add("job", payload.get("jobId", ""))

            return f"suite {suite}, run {payload['id']}"

        self.step("evals", evals)

        def retention() -> str:
            status, payload = self.call("GET", f"{API_PREFIX}/retention/preview?target=jobs")
            targets = ["jobs", "traces", "run_events", "tool_invocations", "webhook_deliveries", "idempotency_keys"]

            for index, target in enumerate(targets):
                self._expect("retention", self.call("PUT", f"{API_PREFIX}/retention/{target}", {"maxAgeDays": 30, "archive": False, "enabled": False}))
                self.plan.add("retention-target", target, disposable=index > 0)

            return f"{len(targets)} targets (preview answered {status})"

        self.step("retention", retention)

        def tenants() -> str:
            self.plan.add("tenant-id", "default")

            for index in range(DISPOSABLE_COUNT):
                slug = self.named("fuzz-tenant", index)
                self._expect("tenant", self.call("PUT", f"{API_PREFIX}/tenants/{slug}", {"displayName": "Fuzz tenant"}))
                self.plan.add("tenant", slug, disposable=True)

            self._expect("tenant", self.call("PUT", f"{API_PREFIX}/tenants/{self.named('fuzz-tenant')}", {"displayName": "Fuzz tenant"}))
            self.plan.add("tenant", self.named("fuzz-tenant"))

            for index, provider in enumerate(["openai", "anthropic", "google", "azure-openai", "openrouter"]):
                self._expect(
                    "tenant provider",
                    self.call("PUT", f"{API_PREFIX}/tenants/default/providers/{provider}", {"apiKeyConfigurationName": "Tracon:ProviderKeys:fuzz"}),
                )
                self.plan.add("tenant-provider", provider, disposable=index > 0)

            return "tenants and providers"

        self.step("tenants", tenants)

        def quotas() -> str:
            payload = self._expect("quota", self.call("PUT", f"{API_PREFIX}/quotas", {"period": "Daily", "maxRuns": 100000, "enabled": True}))
            self.plan.add("quota", payload["id"])

            return f"quota {payload['id']}"

        self.step("quotas", quotas)

        def approval_rules() -> str:
            payload = self._expect("approval rule", self.call("POST", f"{API_PREFIX}/approvals/rules", {"toolName": "cancel_order"}))
            self.plan.add("approval-rule", payload["id"])

            return f"rule {payload['id']}"

        self.step("approval rules", approval_rules)

        def workflows() -> str:
            status, payload = self.call("GET", f"{API_PREFIX}/workflows")
            listed = payload if status == 200 else []
            names = [item["name"] for item in listed]
            self.plan.add("workflow", *names)
            started = 0

            # Runs are started on the workflows defined in code, with the one parameter the sample declares.
            for item in [item for item in listed if item.get("origin") == "Code"][:3]:
                name = item["name"]
                parameters = {"productionId": "fuzz"} if any(parameter["name"] == "productionId" for parameter in item.get("parameters", [])) else {}
                run_id = self._first_run_id(f"{API_PREFIX}/workflows/{name}/run", {"message": "go", "parameters": parameters})

                if run_id:
                    self.plan.add("workflow-run", run_id)
                    self.plan.add("run", run_id)
                    started += 1

            # A queued run of the human-review workflow stops at its review step and waits there: a pending request for
            # the routes that list, answer and resume it, and a run that is still alive for the ones that cancel it.
            if any(item["name"] == "review-and-revise" for item in listed):
                status, payload = self.call(
                    "POST",
                    f"{API_PREFIX}/workflows/review-and-revise/run",
                    {"message": "write the episode", "parameters": {"productionId": "fuzz"}},
                    headers={"Prefer": "respond-async"},
                )

                if status == 202 and isinstance(payload, dict) and payload.get("runId"):
                    self.plan.add("workflow-run", payload["runId"])
                    self.plan.add("run", payload["runId"])
                    started += 1

            return f"{len(names)} workflows, {started} runs started"

        self.step("workflows", workflows)

        def attachments() -> str:
            boundary = uuid.uuid4().hex
            png = bytes([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            content = (
                f"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"seed.png\"\r\nContent-Type: image/png\r\n\r\n".encode()
                + png
                + f"\r\n--{boundary}--\r\n".encode()
            )
            payload = self._expect(
                "attachment",
                self.call("POST", f"{API_PREFIX}/attachments", content=content, content_type=f"multipart/form-data; boundary={boundary}"),
            )
            self.plan.add("attachment", payload["id"])

            return f"attachment {payload['id']}"

        self.step("attachments", attachments)

        def conversations() -> str:
            payload = self._expect("conversation", self.call("POST", "/tracon/v1/conversations", {}))
            self.plan.add("conversation", payload["id"])

            return f"conversation {payload['id']}"

        self.step("conversations", conversations)

        self.plan.add("provider", "echo")
        self.plan.add("data-subject", "fuzz-user")
        self.plan.add("collection", "fuzz-docs")
        self.plan.add("audit-entity", "agent")

        return self.plan

    def _first_run_id(self, path: str, body: Any) -> str | None:
        """Starts a streaming run, reads its first frame for the run id and hangs up."""
        data = json.dumps(body).encode("utf-8")
        headers = {**self.headers, "Content-Type": "application/json", "Accept": "text/event-stream"}
        request = urllib.request.Request(self.base + path, data=data, method="POST", headers=headers)

        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                text = ""
                deadline = time.monotonic() + 15

                while time.monotonic() < deadline and "runId" not in text:
                    chunk = response.read(256)

                    if not chunk:
                        break

                    text += chunk.decode("utf-8", "replace")
        except (urllib.error.URLError, OSError):
            return None

        match = re.search(r'"runId"\s*:\s*"([0-9a-fA-F-]{36})"', text)

        return match.group(1) if match else None
