---
title: Tools, skills, and MCP
description: The ways an agent gains a capability, and the guards on the ones that cross the code-only boundary.
sidebar:
  order: 5
---

An agent gains capability in a few ways. They differ in where the code lives and who
is allowed to add it.

| | What it is | Where the code runs |
|---|---|---|
| **Tools** | Methods in your codebase | Your process |
| **Client-side tools** | A declaration in your codebase, no server-side body | The caller's process (typically a browser) |
| **Skills** | Markdown instructions plus resources | Nowhere — they are text |
| **MCP tools** | Tools published by a remote MCP server | Someone else's process |

## Tools

A tool is a method you wrote, registered at startup. See
[adding a tool](/getting-started/tools/) for the mechanics.

The rule that governs the whole design: **tools are defined in code only**. The
console lets a user *select* from registered tools; it never defines one. If it could,
anyone who reached the console could execute code on your server.

Wrapping for approval happens in the **registry**, not at the call site. The registry
is the single place where "an agent may only point at a registered tool" is enforced,
so no other code path can skip the wrapper.

### Who owns what

Six concerns belong to the registry and its pipeline, never to a tool body:

| Concern | Owned by |
|---|---|
| Authorization (can this caller call this tool at all) | `IToolAuthorizationHandler` in the pipeline |
| Approval (does a person need to say yes this time) | The registry's approval wrapper |
| Timeout | The registry's timeout wrapper |
| Output truncation | The registry's truncation wrapper |
| Tenant scoping | `TraconRunContext.Current` |
| Audit (what ran, with what result) | Run recording, driven from the registry |

A tool body reads `TraconRunContext.Current` when it needs the tenant, run, or
session — it never re-implements any of the other five; they already ran before the
body was ever invoked.

### Lifecycle and concurrency

The registry is a **startup snapshot**. It is built once, from every `AddTool*` call
made during startup, and never mutates afterward — there is no runtime `AddTool`. MCP
tools are the one deliberate exception: they are discovered from a remote server and
can appear or disappear as that server's own catalog changes, which is why MCP has its
own, separate dynamic model instead of sharing the code registry's snapshot guarantee.

Every tool instance is a **singleton**, shared by every tenant, every run, and every
thread that happens to call it. Keep no per-call state in an instance field — read
[the empty service provider rule](/getting-started/tools/#the-rule-that-trips-people-up)
for the related mistake of resolving a scoped dependency the same way. When a
dependency genuinely has to be fresh per call, take it in the constructor of a class
whose `[TraconTool]` method is an instance method (the shared singleton is the function
Tracon generates; your class is built anew for every call, so its fields are per call
too), or register the tool with `AddScopedTool` instead of `AddTool` — see
[instance methods](/guides/write-your-own-tool/#instance-methods) and
[scoped dependencies](/guides/write-your-own-tool/#scoped-dependencies).

Because a tool is shared, the same tool can already run **concurrently across
different runs** today, whether or not `ToolLoop.AllowConcurrentToolCalls` is set —
that setting only governs whether one run's own turn calls its several tools
one after another or at the same time. A tool body that keeps no mutable
instance state handles both cases for free.

### Authorization, validation, and timeout

Three more wrappers apply next to approval, in a fixed order: **authorization**
(outermost), **validation**, **timeout**, then **approval** (innermost), then the real
method. The same order applies whether the tool is code-defined or MCP-sourced — one
composition point builds both. For a call that waits for approval, authorization and
validation also run [before the request is opened](#a-tool-that-waits-for-approval-is-checked-before-anyone-is-asked).

Authorization asks a different question than approval. Approval asks "is this call okay
this time" and stops to wait for a person. Authorization asks "can this caller call this
tool at all" and answers instantly from your own policy — implement
`IToolAuthorizationHandler` and register it; the default allows every call, so an
application that registers nothing keeps today's behavior exactly.

```csharp
public sealed class MyAuthorizationHandler : IToolAuthorizationHandler
{
    public ValueTask<ToolAuthorizationResult> AuthorizeAsync(
        ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
        => request.RequiredPermission is "orders.cancel" && !CallerHasPermission(request)
            ? ValueTask.FromResult(ToolAuthorizationResult.Deny("You cannot cancel orders."))
            : ValueTask.FromResult(ToolAuthorizationResult.Allow());
}

services.AddSingleton<IToolAuthorizationHandler, MyAuthorizationHandler>();
```

A denied call does not fail the run: the model receives the reason text as an ordinary
tool result and continues its turn — the same way a search that finds nothing is not an
error. If your handler throws, the call is denied (fail-closed), never allowed.

The authorization layer asks two gates, in this order, and a call needs both. First the
tenant's [tool policy](/concepts/tools/#per-tenant-tool-policy), which an administrator
writes as data (which tool names and permissions the tenant holds); then your handler, which is
your code. A call the policy refuses never reaches your handler. A tenant with no policy passes
the first gate, so a host that saves none behaves as before.

The chain does not stop at tools you register. The `file_access_*` tools of a session workspace
and the search tools Tracon adds itself, `search_knowledge` and the on-demand
`search_conversation_memory` and `search_files`, run through it too, so the handler, the validator,
the timeout and the budget check apply to them. The first two searches have the effect `External`,
because the text of the query leaves the process; `search_files` reads the agent's own files and is
`Read`. [Which tools reach the handler](/guides/embedding/#which-tools-reach-the-tool-authorization-handler)
lists what is covered and what is not.

Validation asks a narrower question, right after authorization: "are these specific
arguments acceptable". Binding already rejects a type mismatch or a missing `required`
field — including a required member of a generated tool's **object** parameter
(a public record or class with a single public constructor, see [Write your own
tool](/guides/write-your-own-tool/)) — and register `IToolArgumentsValidator` for
anything binding does not catch: an extra field the schema does not declare, for
example, or a generated `minimum`/`maximum`/length/`pattern` constraint, which the
schema carries but binding never enforces on its own; a validator that wants to
enforce one reads `tool.JsonSchema`.
Unlike a denial, a **rejected** call is recorded as `ToolFailed`, not as an ordinary
result — see [argument validation](/guides/write-your-own-tool/#argument-validation)
for the full mechanism, including the fail-closed behavior on a throwing validator.

#### A tool that waits for approval is checked before anyone is asked

A call to a tool that waits for approval goes through the tenant's tool policy, your
`IToolAuthorizationHandler` and your `IToolArgumentsValidator` **before** the approval request
is opened, not after a person has answered it. A call one of them refuses opens no request: no
approval card, no AG-UI interrupt, no row in the approval inbox of a queued run, no request in a
workflow. The model reads the same text it reads for a tool with no approval (the reason of your
handler, the sentence of the tenant policy, or the reason of your validator), and the run goes
on in the same turn.

A call that passes opens the request as it always did. The same checks run **again** after the
approval, right before the body, because a permission can be taken away while a request waits;
the body does not run for a call that is refused then. Two things follow for your code:

- **A handler and a validator see an approved call twice**, once before the request and once
  before the body. Make the decision idempotent: a handler that writes an audit row on every call
  writes two rows for a call that was approved.
- **A refusal is final for its call, and only the gate that refused is spared the second
  question.** A call your handler (or the tenant policy) refused is asked once, and your
  validator is not asked about it at all. A call your validator rejected reaches your handler
  **twice**, because the handler allowed it before the request and the chain asks it again on
  the way to the validator; the validator is asked once, and the chain does not ask it again for
  that call, whatever it would answer a moment later.

A call that is refused still goes through the approval step on the server, because the
framework's approval agent has one way to let a tool call go on without a person: it approves.
The tool chain then refuses the call with its own text, so the run record shows a denied call
(or a rejected one) and never an approval; the approval inbox and the audit log never say
"approved" for it. The session's message history does carry the framework's own
"auto-approved" entry for such a call, next to the refusal the model read, and a screen that
draws its approval cards from that history (the console's transcript does) draws that card as
approved.

A run continued after a crash is the other case where a call goes on without a person. When the
interrupted run recorded the same call (same tool, same arguments), the call is answered from that
record and its body does not run, so no one is asked to approve it again; its one approval is the
interrupted run's, and the continuation writes no request and no decision for it. A call the record
does not hold asks for approval as usual. See
[Continue a run after a crash](/guides/context-and-memory/#continue-a-run-after-a-crash).

When the refused call came in the same answer as a call that waits, the history keeps the refused
call's request without an answer until the next run of the session: the framework hands the refused
call's answer to the tool-call loop at the start of that run, whether or not the other request was
answered, and the call is refused there. Until then that request is not waiting:
`pendingRequestIds` of `GET /api/sessions/{id}` does not list it, and a decision on it is refused
with `409 Tool approval already answered` before anything is written, so it never records an
approval or saves a standing rule. The refusal belongs to its call (its id and its tool's name) and
ends when that call reaches the tool chain, whichever check refuses it there. A later call that
reuses the id for another tool is decided on its own. So is a later call of the same tool that every
check allows: a refusal an earlier call left under the id and never used does not answer its
request. The refused call itself still never runs.

Two limits remain. An approval request's id is made from the call's id, so when a model gives a later
call of a plain agent the id of an earlier call, the history already holds an answer under the
request's id and the later request is treated as answered: it is not listed and a decision on it
answers `409`. And with a harness agent, the requests of a batch the person left unanswered can be
listed again after the next run, the refused one included; a decision on the refused one is accepted
and recorded, but its call does not run, because the pre-check is asked before any standing rule.

`[TraconTool]` also carries an effect class and a per-tool timeout:

```csharp
[TraconTool(
    "cancel_order",
    "Cancels an order.",
    RequiresApproval = true,
    Effect = ToolEffect.Destructive,
    RequiredPermission = "orders.cancel",
    TimeoutSeconds = 30)]
public static string CancelOrder(string orderId) => ...;
```

`Effect` (`Read`/`Write`/`Destructive`/`External`) is information, not a gate — the
console shows it as a badge, and the audit trail records it. By default the approval
card an operator sees carries only this raw call; register
[`IToolApprovalPresenter`](/concepts/governance/#approvals) to show a resolved entity
name instead. A call that outlives its
timeout does not fail the run either: the model sees a tool error and continues, the same
as a denial.

When the timeout elapses the body is handed a **cancelled token** — a token linked to the
caller's own, which this layer cancels. Cancellation is cooperative, so what happens next
depends on the body:

- **A body that reads its token** stops there and spends nothing more. Accept a
  `CancellationToken` parameter and pass it down to every call you make.
- **A body that never reads it** is not forcibly stopped and keeps running to completion,
  possibly with a real side effect, after the model has already moved on.

A call in that second group is still accounted for. When it finally settles successfully,
its result, its real duration and anything it reported through `TraconToolUsage.Report`
are written onto **that same call's record**. A body that reported an amount and then
failed, or reported and then stopped on the cancelled token, has spent it all the same:
the amount and the duration are written the same way, with no result — `lateCompletedAt` on the
`ToolInvocationRecord` says when, `timedOut` and `error` stay as they were because they
record what the *model* was told. This matters for a tool that spends money: image
generation that needs 35 seconds against a 30 second limit has produced and been billed
for a real image, and without this the charge would appear in no cost report at all. The
amount also reaches the tenant's quota counter, once, in `Tracon:Pricing:Currency` (the
run's own recorded total is not changed). No second record is written, so per-tool totals
still count one call.

The timeout applies to execution only, never to a pending approval, which can wait
indefinitely.

A pending approval is stored under the id of the request, which is `ficc_` and the call id the model
provider chose; the decision goes back to Microsoft Agent Framework under that id, so no store shortens it.
SQL Server holds 400 characters and refuses a longer id: the queued run then fails with its approval code
instead of waiting ([Compatibility](/reference/compatibility/)).

A tool body can also run **more than once for the same logical call**, on two different
timelines that are easy to conflate:

- **Within one turn:** Microsoft Agent Framework retries a throwing tool call up to
  `MaximumConsecutiveErrorsPerRequest` (3 by default) times before giving up and
  re-throwing to the caller. A tool that is not safe to call twice in a row needs its
  own idempotency guard, regardless of any Tracon setting.
- **Across an interrupted run:** `SafeToRepeat` (only read for `Destructive`/`External`
  tools) tells Tracon whether resuming a run that was cut off mid-call may repeat
  that call. It says nothing about the in-turn retries above.

The one case that does **not** repeat a completed call is a provider fallback: if a call
already finished before the primary provider failed, the fallback model asking the same
question again is answered from that result instead of running the tool's body a second
time — see [Fall back to a secondary provider](/guides/reliability/#fall-back-to-a-secondary-provider).
A tool that a `Turn` ring of an agent extension adds is the exception: it can run again on the
fallback model.

### Per-tenant tool policy

`IToolAuthorizationHandler` is your code: one rule for every tenant, changed by a
deployment. When each tenant should run a different set of tools, and an administrator
should change that without a deployment, save a **tool policy** for the tenant. The
policy is two closed lists:

- `allowedTools`: the tool names the tenant may run;
- `grantedPermissions`: the permissions the tenant holds. A tool that declares a
  `RequiredPermission` passes when that permission is listed.

A call passes when its tool name is in `allowedTools` **or** its permission is in
`grantedPermissions`. A tool that declares no permission and is not named is refused,
and two empty lists refuse every tool: an empty policy is not the same as having none.
Names and permissions are compared exactly, with letter case.

The policy is a gate **in front of** your handler, not a replacement for it. A call needs both
to allow it, and a call the policy refuses never reaches your handler. A refusal is not
a failure: the model reads `This tool is not enabled for this tenant.` as the tool's
result and the run goes on, and the call is recorded with `authorizationDenied`. The
policy covers exactly the tools your handler is
[asked about](/guides/embedding/#which-tools-reach-the-tool-authorization-handler): tools
registered in code, MCP tools, the `file_access_*` tools of a session workspace,
`search_knowledge`, `search_conversation_memory`, `search_files`, and the tools an agent extension brings. Hosted tools, agents called as tools,
skill tools, the file memory, todo and harness tools are not covered. An MCP tool declares no
permission, so only its name can allow it: list it as `{server}_{tool}`, the name `GET /api/tools`
does not show. A name the server renames drops out of the list and the tool is refused, never
allowed by accident.

A tenant with no saved policy is unrestricted by the policy, so a host that never saves one
behaves as before. A multi-tenant deployment can close that gap with
`Tracon:Tools:RequireTenantPolicy` (default `false`): turned on, a tenant with no policy runs
**no** tool, and the default tenant needs a policy row like any other. Saving a policy is never
blocked by the switch. The switch is read when the host starts. It is one of the two answers to
the `UncheckedToolCalls` decision of
[`RequireProductionProfile()`](/guides/embedding/#make-a-production-decision-required); the
other is a handler of your own.

The policy is read from the store on every tool call and kept in no cache, so a saved
policy applies to the next call, even of an agent that is already running. The cost is one
store read per call; a store that cannot be read refuses the call and logs an error, because
a gate that read a failure as "no policy" would open exactly when the store is down.

The policy is managed under `/api/tenants/{tenantId}/tools` (`GET`, `PUT`, `DELETE`), guarded
by the `SecurityAdmin` API key scope; a tenant other than the caller's own also requires
platform authority, as for [egress](/concepts/governance/#per-tenant-provider-credentials-and-egress). Every save and
delete lands in the audit trail as `tenant_tool_policy.save` and `tenant_tool_policy.delete`
with both lists. The console shows the policy under the egress policy in the tenant panel of
the settings screen.

### Result representation and persistence

Whatever a tool returns, Tracon turns it into one **canonical text form** before
anything else — a content guard, the output limit — inspects it. `null`, `string`, and
`JsonElement` each have one stable text form; a `JsonElement` keeps its raw text, so the
escapes your serializer wrote reach the model as they are. Even a relaxed encoder escapes
a non-breaking space (`\u00A0`) and an emoji (`\uD83C\uDFA7`); return a `string` when the
model should read the characters themselves; a primitive, `Guid`, or date value is
serialized the same, culture-independent way every time. A collection, record, or class
result is only canonicalized when the tool's generated declaration carries a consumer
`JsonSerializerContext` for it — code-defined tools using the `[TraconTool]`
attribute (see [Write your own tool](/guides/write-your-own-tool/)) require one for
any result type beyond a plain string or primitive. That context, not reflection, is
what turns it into JSON, which is also what keeps the guard AOT-safe. A raw CLR object
returned directly from a hand-written `AIFunction` with no such context attached is
**not** serialized by guessing: it is
treated as an unsupported result and replaced with a generic, secret-free failure text
rather than passed through unguarded or serialized with reflection. This closes a real
gap: inspecting a type name or a placeholder instead of the actual data would let a
guard approve content it never really looked at, and silently trusting an unknown
object would let it bypass the guard and the output limit entirely.

That same canonical text is what gets **persisted**: a tool's arguments and result are
written into the run's permanent record and streamed to the console over SSE. Neither
one is written into a telemetry span. A tool that would otherwise return a secret —
a connection string, an access token — must redact it before returning, because both
of those surfaces keep it in full. A tool exception is treated more carefully: only
Tracon's own exception types keep their message; everything else is replaced with
a generic `Tool failed with <ExceptionType>.` before it reaches the record or the
stream, and the original message goes only to your log.

### Output size limit

A tool's result is unbounded by default and goes straight into the model's context. Set
a byte limit — per tool, or once for every tool that does not set its own — and a
result over it is trimmed before the model ever sees it. The limit is measured against
the same canonical text form described above, for every result type it applies to —
a large complex object is bounded exactly like a large string, not skipped because it
is not one. A tool that answers with `AIContent` blocks rather than text — every MCP
tool does — is measured the same way, by the text its provider adapter sends. A result
that fits reaches the model with its blocks intact; one that does not is replaced by
the same envelope any other oversized result gets.

```csharp
services.AddSingleton(new TraconToolRegistration(
    AIFunctionFactory.Create(GetReport, "get_report", "Fetches a report."))
{
    MaxOutputBytes = 4096,
});

services.Configure<TraconOptions>(o => o.Tools.DefaultMaxOutputBytes = 4096);
```

The default is 1 MiB (1048576 bytes), so a tool that never sets a limit is bounded too: a
result reaches the model request, the run's tool-call record and the session state whole,
and a 20 MB result from an MCP server cost about 1.6 GB of memory. A tool that must
return more sets its own `MaxOutputBytes` or raises the default. `DefaultMaxOutputBytes = null`
removes the limit in code; a configuration key cannot be `null`, so write a large number
there. An MCP client still reads the server's whole answer before the limit trims it.

Bounding a tool's output inside its own body is always better — the tool knows its
data, this only counts bytes. Treat the limit as the last line of defense for the day
that bound is forgotten, not a substitute for it: a single runaway tool can otherwise
spend a tenant's whole token budget on one call.

A result over the limit is trimmed and wrapped in an envelope, so the trimmed text can
never break the JSON the model reads:

```json
{"truncated": true, "omittedBytes": 1830, "content": "..."}
```

`truncated` and `omittedBytes` are always present on a trimmed result — a silently
shortened answer would lead the model to a confident, wrong conclusion. A result that
already fits is returned exactly as the tool produced it, never wrapped.

### How many tools an agent may carry

Every tool's definition goes into every model request: 5 000 tools put about 690 KB of definitions
into each one, and OpenAI refuses a request with more than 128. An agent carries at most
`Tools.MaxToolsPerAgent` tools (128 by default); one over the limit does not compile, and the error names
the count and the option. The count is what the model would be sent: the tools the definition selects,
the vector search tool and the sub-agent tools of the `Tool` call mode. Raise the option for a provider
that accepts more, or give the agent fewer tools and let it call other agents.

### Concurrent tool calls

By default, when a model turn calls several independent tools at once, Tracon
runs them one after another. Set `ModelBinding.ToolLoop.AllowConcurrentToolCalls` to run them
at the same time instead — each call still gets its own authorization decision, its
own recorded result, and its own entry in the tool-usage metrics; none of that mixes
up between calls that happen to overlap.

Off by default: with no change, tool calls run one at a time exactly as they do
today. Turn it on only for tools whose bodies are safe to run concurrently with
themselves — a tool that shares mutable state across calls without its own
synchronization should not opt in. See
[Model providers](/guides/model-providers/#tool-call-loop) for where this
setting lives on `ModelBinding`, and for the other settings of the loop.

### Built-in image generation

When `Tracon:Images:Enabled` is true and a supported image provider is
registered, Tracon adds `generate_image` as an `External` tool. It accepts a
prompt and returns attachment ids, never base64 image data. Generation can spend money
and sends a prompt to an external provider, so the normal authorization, timeout, run
recording, and continuation rules apply. In particular, an interrupted run does not
automatically repeat an image-generation call.

See [Multimodal input and generated images](/guides/multimodal/) for registration,
storage, and price configuration.

### Report what a tool spent beyond tokens

A tool billed by something other than a token — speech by the character, a transcript by
the second, an image by the piece — reports that from its own body:

```csharp
_ = TraconToolUsage.Report(new ToolCallUsage
{
    Unit = ToolUsageUnits.Characters,
    Quantity = characters,
    Cost = price,
    Currency = "USD",
    Provider = "elevenlabs",
    Model = "eleven_multilingual_v2",
});
```

- **The measurement belongs to the call.** It is written onto the call's record
  (`GET /api/runs/{runId}/tools`) with its unit, quantity, amount, currency, whether the
  quantity was estimated, and the provider and model that did the work. A tool that
  reports twice in one call replaces its first report, so report the total at the end. The
  call returns `false` and does not throw when recording is off or the code is not inside a
  tool call; a call that reported and then never settled keeps what it reported. It also
  returns `false`, and attaches nothing, for a measurement the record cannot hold: an empty
  unit or one longer than 64 characters, a currency longer than 16, a provider longer than
  100, a model longer than 200, a quantity outside 0 to 9,999,999,999 or an amount outside
  0 to 1,000,000,000. These are the limits a function node's items have.
- **It also joins the run's non-token total, the moment the tool reports it.** The same
  rule as a [workflow function node's items](/concepts/workflow-function-nodes/#report-what-a-node-spent-beyond-tokens)
  applies: amounts in `Tracon:Pricing:Currency` add, a quantity is never added across units,
  and a call with no amount is listed and counted as not added — unknown, not free. The
  call-tree budget, the tenant's cost quota and the `run.completed` webhook therefore count a
  `speak` call the way they count a function node that spoke. A measurement that arrives
  after the run closed, from a call that outlived its timeout, stays on the call's record
  and does not change the run's total, but it is added to the tenant's quota counter once,
  because that money was spent.
- **It stops the next tool call.** Once the call tree's budget is spent, a tool call that has not
  started does not start: its result says why, and a streaming run records the call as failed. The call that
  crosses the ceiling runs to its end, so report the amount as soon as you know it. See [A spent
  budget stops a tool call from starting](/guides/reliability/#a-spent-budget-stops-a-tool-call-from-starting).
- **The built-in tools report it already.** `speak`, `transcribe` and `generate_image`
  fill `Provider` and `Model` as well as the measurement. Prices come from
  `Tracon:Pricing`; with none configured the amount stays unknown. `search_knowledge` reports
  the input tokens of its query embedding in the unit `tokens` with no amount: an embedding has
  no price in Tracon yet, so the call is listed and counted as not added.

## Hosted tools

`AddHostedTool(name, kind, factory)` registers a tool that the model provider runs inside the model call:
a web search, a code interpreter, or a file search. The registration is code, like every tool, and a
definition selects it by name in `ToolNames`. Tracon calls nothing, so no approval, permission, timeout, or
output limit applies; the data goes to the provider the model call already uses. The provider's API surface
decides which kinds run, each call is priced from configuration, and each call is a tool event under the
registered name. See [Hosted tools](/guides/hosted-tools/) for the registration rules, the provider table, and
the limits.

## Client-side tools

`AddClientTool(name, description, jsonSchema)` registers a tool the SAME way — the
declaration lives in code — but with no body at all. The model can still call it; the
server returns the pending call to the caller instead of running anything, and the
caller answers it on the next request. See
[Client-side tools and the embeddable widget](/guides/client-side-tools/)
for the full mechanism and the chat widget built on it.

## Skills

A skill is markdown with frontmatter, optionally carrying resources — reference text
the agent can pull in. Skills are tenant-scoped and editable from the console, because
they are *instructions*, not code.

A skill can also be registered in code with `AddSkill`. The code skill wins its name,
as a code-defined agent does: the console opens it read only, and the API refuses to
save a stored skill under that name (`409`), because such a copy would never run.

A skill can also live on disk, as a `SKILL.md` directory under a skill root
(`UseSkillScripts`, `SkillRoots`). An agent names it like any other skill. A name is
looked up in code first, then in the tenant's store, then under the skill roots, so a
disk skill is installation-wide like a code skill: whoever deploys the application
writes it, and every tenant may name it; a tenant's stored skill under the same name
shadows it for that tenant, and so does a stored skill that is switched off: it takes
the name away from the agents of that tenant, and the disk skill is not offered in its
place. An edit to its `SKILL.md`, or a script or resource added
or removed, reaches the next run of an agent that names it.

The skill list (`GET /api/skills`) and the console's skill pickers show the catalog a
run resolves: one entry per name, the one that wins it, with `origin` set to `Code`,
`Database` or `Disk` (`AgentSkillOrigin`). A stored skill under a name registered in
code is left out, because it never runs. A disk skill belongs to no tenant, so its
entry has an empty `tenantId` and no version, and its scripts and resources reach every
tenant that can read skills, as a code skill's do. A script grant pins none of a disk
skill's hashes: the files ship with the deployment. A file the script runner would
refuse — missing, empty, not a regular file such as a FIFO, or over
`MaxScriptContentLength` — is listed with the reason and no content. A disk skill
cannot be deleted through the API (`409`); remove it from the skill root, or store a
skill with its name to take its place for one tenant.

An agent lists skills by name. Deleting a skill an agent still names is a real break:
compiling that agent then fails with "the skill was not found" until the reference is
removed or the skill is recreated. Check which agents use a skill before deleting it.

### Approval of the skill tools

An agent that names skills gets three tools from Microsoft Agent Framework: `load_skill`,
`read_skill_resource` and `run_skill_script`. All three ask for approval by default. That is
a problem where nobody can answer: an agent exposed over A2A or MCP, a run with no `sessionId`,
a scheduled run. Its first `load_skill` call closes the run `Failed` with the error type
`approval_unanswerable`.

A definition can turn the approval off for the two tools that only read text:

```csharp
new AgentDefinition
{
    Name = "support",
    Model = new ModelBinding { Provider = "openai", Model = "gpt-5.4-mini" },
    SkillNames = ["house-style"],
    Skills = new SkillSettings { DisableReadApproval = true },
}
```

The same setting in the HTTP body of `POST /api/agents` and `PUT /api/agents/{name}`, and
in the console's skills section, is `"skills": { "disableReadApproval": true }`. A request is
the whole definition: a `PUT` that leaves `skills` out turns the approval on again.

| Tool | Default | With `DisableReadApproval` |
|---|---|---|
| `load_skill` | Asks | Runs |
| `read_skill_resource` | Asks | Runs |
| `run_skill_script` | Asks | **Asks** |

`run_skill_script` keeps its approval. It runs code, so the definition has no setting for it. A
standing approval rule that an administrator writes for `run_skill_script` can still approve the
call; a definition cannot. Where nobody can answer and no such rule exists, a model that calls it
ends the run at the call.

Skill text reaches the model as instructions. When the approval is off, no person reads that
text before the model does. Turn it off only for skills that a tenant administrator writes.
A workflow step treats a skill tool like any other tool: with the approval on, the step stops
and waits for a person to answer ([a tool that asks for
approval](/concepts/workflows/#a-tool-that-asks-for-approval)).

### The instruction that lists the skills

The framework writes an instruction that lists the skills by name and says how to load them.
`Skills.InstructionPrompt` replaces it with your own text:

```json
"skills": {
  "instructionPrompt": "Load a skill before you answer a question about our house style:\n{skills}"
}
```

The text must contain `{skills}`, where the list goes; without it the definition is refused
with `invalid_skill_instruction_prompt`. The instruction does not change which tools ask for
approval: `run_skill_script` still asks.

### Skills from an MCP server

An agent can also load a skill that a registered MCP server publishes through the MCP Skills
extension. Name it by server and skill name in `McpSkills` (the request field `mcpSkills`, or
the "MCP skills" rows of the console). It needs `UseMcp()`; without it the agent does not build.

```csharp
var support = new AgentDefinition
{
    Name = "support",
    Model = new ModelBinding { Provider = "openai", Model = "gpt-5.4-mini" },
    McpSkills = [new McpSkillReference { Server = "company-skills", Name = "refund-policy" }],
};
```

The server is the tenant's own registration, so two tenants with a server of the same name each
read their own. Only the named skills are offered; a skill in your own catalog with the same
name is not, unless the agent also names it, and then the definition is refused: a skill is
loaded by its name, so one name appears once in `SkillNames` and `McpSkills` together. Both
lists count toward the same limit per agent.

**Treat the skill text as third-party input.**

- The name and the description reach the model's instructions on every run, without an
  approval, as the descriptions of an MCP server's tools do. A content guard does not see
  them there, because it reads messages, not instructions; it does see the text `load_skill`
  returns. Register only servers you trust that far.
- `load_skill` and `read_skill_resource` of a remote skill always ask a person.
  `DisableReadApproval` cannot be combined with `McpSkills` (`400`), so such an agent cannot
  be exposed over A2A or MCP, and a run without a session ends at the first read. No
  [standing rule](/concepts/governance/#approvals) and no approval policy in code approves such
  a read, and "do not ask again" writes no rule for it. A rule holds for a tool name, and the
  text behind a remote skill's name is the other server's to change.
- No script runs. A `scripts/` file is a text resource; `run_skill_script` finds nothing in a
  remote skill, and the frontmatter's `allowed-tools` is ignored.
- Each file is read only when the server's manifest declares it, and reaches the model only
  when its size and SHA-256 digest match. A skill that declares no digest (a dynamic skill) is
  never loaded. Files over `Tracon:Mcp:MaxResourceBytesPerResource` (64 KiB) are refused, not
  cut.

A digest proves the server sent what it declared, not that the content is what you reviewed.
For that, pin it: `ContentSha256` is the SHA-256 of the `SKILL.md` you reviewed. When the server
changes the file, the skill is no longer offered or loaded. A pinned skill's advertised
description must also be the one in that file. The pin covers `SKILL.md` only: a resource file
is checked against the digest the server declares when it is read, so the server can change it
and the agent reads the new text. Each read still asks. `GET /api/mcp-servers/{name}/skills` lists a
server's skills with their current digest. Every refusal of a named skill is in the audit trail
as `mcp.skill.rejected`, with the reason.

The list of a server's skills, at most `Tracon:Mcp:MaxSkillsPerServer` (100) of them, is kept
until the next tool refresh of the connection (`Tracon:Mcp:RefreshInterval`, or
`POST /api/mcp-servers/refresh`); the files are read when the model asks. A skill that declares
more than 256 files is refused. A server that is unreachable, or does not declare the extension,
offers nothing and the run goes on. The servers of a run are listed side by side, and a list that
fails is not asked for again for `Tracon:Mcp:ConnectionTimeout` (30 seconds).

Tracon publishes its own skills the same way; see
[external agents](/guides/external-agents/) for `ExposedSkills`.

### Skill scripts — the strict exception

A skill may also carry **scripts**, and this is the second deliberate exception to the
code-only rule. Unlike MCP, the process runs **on this machine** by default; a host
that registers an `ISkillScriptExecutor` runs it where that executor runs it — see
[Write your own script executor](/guides/write-your-own-script-executor/).

It is off by default and can only be turned on in code, with a mandatory
acknowledgement flag, an interpreter allowlist that starts empty, and skill roots
given in code.

Every execution passes five gates in order, and if any is closed the executor is
never called. After the fifth gate the call waits for a free slot under the
concurrency quota; the quota delays a script, it never refuses one. The slot is held
until the executor returns, or until the timeout plus five seconds has passed:

```mermaid
flowchart LR
    accTitle: Skill script security gates
    accDescr: A skill script runs only after the enabled flag, a tenant grant pinned to its content, the interpreter allowlist, the argument, name and size checks, and the audit write all pass in order; it then waits for a free slot under the concurrency quota and goes to the registered executor.
    G1["1. enabled"] --> G2["2. valid grant<br/>pinned to this content"]
    G2 --> G3["3. extension on the<br/>interpreter allowlist"]
    G3 --> G4["4. argument size and schema ·<br/>plain stored name ·<br/>file within the size limit"]
    G4 --> G5["5. written to<br/>the audit trail"]
    G5 --> Q["waits for a slot<br/>(concurrency quota)"]
    Q --> RUN["executor — built-in: separate process<br/>allow-listed environment · same OS user<br/>stdin args · timeout · output limit"]
```

A script file under a skill root passes the same `MaxScriptContentLength` as a
stored script. An empty file, a file larger than the limit, and anything that is not
a regular file — a FIFO, a link to a device — is refused from its metadata, before it
is opened.

:::danger[Gate five is an exception to an exception]
Everywhere else in Tracon an audit-trail write failure is swallowed, because
observability must not break function. Here it is not: a script execution that cannot
be written to the audit trail would be remote code execution with no record of it, so
the run is refused.
:::

Grants are visible and revocable at `GET /api/skill-script-grants`. A grant without a
script name covers every script in a skill; one with a name covers only that script.
Grants can expire.

A grant for a stored or code-defined skill **pins the content** it was given for. Read
`scripts[].contentHash` (one script) or `scriptSetHash` (every script) from
`GET /api/skills/{name}`, review what will run, and send the value as
`expectedContentHash`. A skill-wide grant pins the whole script set: adding, removing,
or changing any script stops every script in the skill until it is granted again. A
hash that no longer matches returns `409` — read the skill again. In a multi-tenant
host, granting a stored script also needs platform authority: a key with
`PlatformAdmin`, the static token, or the `Tracon.PlatformAdmin` policy. A script read
from disk is not pinned, so keep its directory read-only.

:::caution[Tracon does not sandbox]
It provides **no** filesystem jail, network restriction, memory or CPU quota, or
privilege dropping. With the built-in executor the process runs under the same
operating-system user as Tracon and can read what that user can read — on Linux, the
environment Tracon started with too, through `/proc`. In a multi-tenant host a granted
script can therefore reach every tenant's data; the [threat model](/reference/threat-model/)
lists this as an accepted risk. Isolation belongs to the hosting environment — a
container, cgroups, and an unprivileged user — or to an executor that runs scripts
somewhere else; Tracon cannot verify either. The acknowledgement flag exists so the
feature cannot be enabled without seeing this: with execution on and the flag off,
the application fails at **startup**, whichever executor is registered.
:::

## MCP servers

Registering a remote MCP server means accepting tool definitions from outside, which
is the first deliberate exception to the code-only rule. The process runs elsewhere;
Tracon is only a client. Five guards:

1. **`http` and `https` only — there is no stdio transport.** Starting a local process
   would break the rule outright.
2. **`RequiresApproval` defaults to true** for tools discovered this way. Switching it
   off waives approval for every tool of the server, which is the decision a standing
   approval rule makes for one tool. Called with an API key, the save then needs the
   `SecurityAdmin` scope as well as `AgentsAdmin`: for a new server, for a server that
   required approval, and for a server whose endpoint changes while approval stays off.
   A standing rule for one of these tools is bound to the server's endpoint the same way
   ([approval rules](/concepts/governance/)).
3. **A remote tool whose name collides with a code-registered tool is ignored.** Your
   code always wins; a remote server cannot shadow a local tool.
4. **The registration stores no credential.** It stores the *name* of the
   configuration key the value is read from at call time — for the `Authorization`
   header and for any other credential header alike, in `headerConfigurationKeys`.
5. **Every call is recorded** with the source server's name.

Prompts fetched from an MCP server are a **snapshot** an administrator copies into the
console — an agent never pulls one live. Resource access is limited to the URI set the
server itself advertises; accepting arbitrary URIs would be an SSRF tool.

A tool that runs longer than a proxy between you and its server allows can run as an MCP
task instead: with `Tracon:Mcp:EnableTasks`, Tracon takes a task id and polls for the
result inside the run. See
[Call long tools as tasks](/guides/external-agents/#call-long-tools-as-tasks).

OAuth tokens are **never written to the database**. By default they are held in memory,
per tenant and server, in the process that obtained them. With more than one instance, set
`Tracon:Mcp:OAuthTokenStore` to `DistributedCache`: the tokens are then kept, encrypted, in
your `IDistributedCache`. See [MCP tools and OAuth across instances](/guides/mcp-across-instances/).

### OAuth without a client registered by hand

An OAuth server needs to know which client asks for the token. Register a client with the provider and save its id
in `oauthClientId` (the default, `oauthClientRegistration: "PreRegistered"`). When the provider has no page to register
one, and it reads client ID metadata documents, let Tracon publish the document instead:

```json
{
  "endpoint": "https://mcp.example.com/mcp",
  "oauthEnabled": true,
  "oauthClientRegistration": "ClientMetadataDocument"
}
```

```csharp
app.MapTracon("/tracon", options => options.MapMcpOAuthClientMetadata = true);
```

The client id is then the address of the document,
`{Tracon:Mcp:OAuthCallbackBaseUri}api/mcp-servers/{name}/oauth/client-metadata`. The provider reads that address
during the authorization and finds the client name, the one callback address, and that the client is public:
it has no client secret, and `oauthClientId` and `oauthClientSecretConfigurationKey` must be empty. Four things
have to hold:

1. `OAuthCallbackBaseUri` is an **HTTPS** address the authorization server can reach. A provider on the public
   internet cannot read an address inside your network.
2. `MapMcpOAuthClientMetadata` is `true`. The route is anonymous, because the provider carries no credential of
   yours; see [the client ID metadata document is anonymous](/getting-started/security/#the-client-id-metadata-document-is-anonymous).
3. The provider supports these documents (`client_id_metadata_document_supported` in its metadata). Tracon does
   not check it first: a provider that does not support them refuses the unknown client id on its own page.
4. The provider lists `none` first in `token_endpoint_auth_methods_supported`. The MCP SDK takes the first entry
   and offers no way to choose. With `client_secret_basic` first, the token request carries the client id in a
   `Basic` header with an empty password, which a provider can refuse with `invalid_client`.

Tracon **never registers a client dynamically** (RFC 7591), with either kind. A dynamic registration can return a
client secret, and Tracon creates and stores none. Changing the kind, or the callback base of a document client,
makes another client: the token of the previous one is not used, and you authorize the server again.

### A server asks the user for input

An MCP server can stop a tool call to ask the user for something: a value the tool
lacks, or a confirmation. The protocol calls it *elicitation*. Tracon tells every
server it connects to that it can answer, with form fields only: it never opens an
address for a server. What the server gets depends on who can answer:

| The call runs in | What the server gets |
|---|---|
| A run you start with `POST /api/agents/{name}/run` and a `sessionId`, or over the [AG-UI endpoint](/guides/ag-ui/#approvals-and-requests-for-input) | The run stops and asks you. Your answer is the input of the next request |
| A run without a `sessionId` | `decline`: an answer has nowhere to go |
| An OpenAI-compatible call, an A2A task, an MCP tool call, a queued run | `decline`: these surfaces have no way to carry the answer |
| An agent called by another agent | `decline`: a sub-agent cannot wait in the middle of its parent's tree, the same rule as for [approvals](/concepts/governance/#approvals) |
| A request to open an address (`url` mode) | `decline` |

`decline` is a complete answer. The server decides what the tool does next, and
nothing is dropped without a word: a decline inside a run writes a
`tracon.tool.input.declined` run event that names the server, the tool and the reason.
A request that reaches the connection outside any run (an older server sends one that
way) has no run to hold an event; the application log records it instead.

```mermaid
sequenceDiagram
    accTitle: A tool call suspended for user input
    accDescr: The caller starts a run, the MCP server asks for input and the run stops. The caller sends the answer as the next request of the session, and the tool call runs again from its start with the answer.
    participant Caller
    participant Tracon
    participant Server as MCP server

    Caller->>Tracon: POST /run (sessionId)
    Tracon->>Server: tools/call
    Server-->>Tracon: input required: "What is your name?"
    Tracon-->>Caller: inputs frame · run is AwaitingInput
    Caller->>Tracon: POST /run (sessionId, inputResponses)
    Tracon->>Server: tools/call, from its start
    Server-->>Tracon: input required: "What is your name?"
    Tracon->>Server: tools/call with the answer
    Server-->>Tracon: result
    Tracon-->>Caller: the model goes on with the result
```

The streaming response sends an `inputs` event right before `done`; a response with
`Idempotency-Key` carries the same list as `inputs` in its body. One entry per request:

```json
[{
  "requestId": "01a16896-7da7-74c9-93a1-3b404320e32c",
  "toolName": "crm_ask_name",
  "serverName": "crm",
  "message": "What is your name?",
  "requestedSchema": {
    "type": "object",
    "properties": { "name": { "type": "string", "minLength": 1 } },
    "required": ["name"]
  }
}]
```

`requestedSchema` is flat on purpose: text, numbers, integers, booleans, and single or
multiple choices. The run closes `AwaitingInput`. Answer in the next request of the
same session, by `requestId`:

```bash
curl -X POST https://your-host/tracon/api/agents/support/run \
  -H "Authorization: Bearer $API_KEY" \
  -H "Content-Type: application/json" \
  -d '{
    "sessionId": "s-123",
    "inputResponses": [
      { "requestId": "01a16896-7da7-74c9-93a1-3b404320e32c", "action": "Accept", "content": { "name": "Ada" } }
    ]
  }'
```

`action` is `Accept`, `Decline` or `Cancel`. Only `Accept` carries `content`. The
playground in the console shows the form and sends the answer for you.

Rules that follow from the mechanism:

- **The tool call runs again from its start.** Tracon cannot keep a call open while a
  person thinks, so the answer comes with a second call of the same tool and the
  same arguments. A server that asks first and acts after is safe. A server that acts
  before it asks repeats that action.
- **The replay asks no second approval.** The call was approved, or exempt, when it
  first ran.
- **An answer belongs to its question.** If the server asks something else the second
  time, it gets `decline`, not your old answer. A tool call stops for input at most
  once: a server that needs a second answer gets `decline` for it.
- **A wrong answer is refused before the run starts.** An unknown or repeated
  `requestId`, a field the server did not ask for, a required field left out, or a
  value of the wrong type answers `400`. A request that was already answered answers
  `409`. A request without a `sessionId` answers `400`. A run in a session that
  belongs to another user answers `403`, as every run does.
- **The values go to the server and nowhere else.** Tracon does not keep them in the
  session. The audit entry `tool_input.answer` names the request, the server, the
  tool, the action and the *names* of the fields, never a value. It is written before
  the call runs again; if it cannot be written, the answer is not applied
  ([what is guaranteed to be written](/concepts/governance/#what-is-guaranteed-to-be-written)).
- **An older server asks the older way.** A server that speaks only the earlier
  protocol sends a request of its own while the call runs. It cannot be suspended, so
  it gets `decline`.

## Knowledge

Separate from tools: documents are chunked, embedded, and searched by vector distance.
This needs PostgreSQL — the other providers answer `501` on those endpoints.

`POST /api/knowledge/{collection}/search` runs the same retrieval an agent performs,
which makes it the way to separate a retrieval problem from a prompt problem. If the
right chunk does not come back there, the agent was never going to see it.

## Read next

- [Governance](/concepts/governance/) — approvals, audit, and limits
- [Workflows](/concepts/workflows/) — coordinate multiple agents with checkpoints and human input.
