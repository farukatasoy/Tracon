---
title: Start runs from your own code
description: Run a catalog agent with values, ask the run gates, queue a workflow run and check a definition from host code.
---

The HTTP endpoints are one way in. A host's own background worker, message handler or API can do the same work
in process: run a catalog agent with the values its instructions name, ask the gates an HTTP run would ask, queue
a recoverable workflow run, and check a definition before it saves it. The tenant and the attribution are the
ambient ones, so open them first, as [Embedding into a host application](/guides/embedding/#1--tenant-resolution)
shows.

```mermaid
flowchart LR
    accTitle: Starting work from host code
    accDescr: Host code opens the tenant and attribution scopes first. It asks RunAdmission whether the run may start. An agent run goes through IAgentCatalog.ResolveAsync and RunAsync. A recoverable workflow run goes through IWorkflowRunQueue, which writes the queued row and the job a worker runs. A definition written from code goes through IAgentDefinitionValidator before IAgentDefinitionStore.SaveAsync.
    HOST["Host code<br/>tenant + attribution scopes"] --> ADM{"RunAdmission<br/>CheckAsync"}
    ADM -->|"allowed"| AGENT["IAgentCatalog.ResolveAsync<br/>then RunAsync"]
    ADM -->|"allowed"| QUEUE["IWorkflowRunQueue<br/>queued row + job"]
    QUEUE --> WORKER["Job worker runs it"]
    HOST --> VAL["IAgentDefinitionValidator"] -->|"report.Valid"| SAVE[("IAgentDefinitionStore<br/>SaveAsync")]
```

## Start an agent run from your own code, with values

Your host's own background worker or API can run a catalog agent without an HTTP call. When the agent's
instructions name a value the run needs (`{{articleContent}}`), pass the value to the resolve:

```csharp
var catalog = provider.GetRequiredService<IAgentCatalog>();
var articleText = "Tides follow the moon.";

var summarizer = await catalog.ResolveAsync(
    "summarizer",
    new AgentResolveOptions
    {
        Parameters = new Dictionary<string, string> { ["articleContent"] = articleText },
    });

await summarizer!.RunAsync("Summarize it.");
```

The catalog checks the values against the agent's schema, compiles the agent for exactly those
values, and still applies every decorator, so the run is recorded, its tools are authorized and it is
replayable with the same text. The run authorization handler, session ownership and the tenant quota are
not part of this call: [ask them first](#check-the-run-gates-before-you-run-an-agent). Open your own tenant and attribution scope around the call, in the worker's own body,
as above. [Give a value from .NET code](/concepts/agents/#give-a-value-from-net-code) lists what
`TraconParameterException` carries. To check what an agent declares before you run it, call
`catalog.DescribeAsync(name)`: [Ask what an agent declares](/concepts/agents/#ask-what-an-agent-declares).
`samples/Tracon.Embedded` runs this from its job worker.

## Check the run gates before you run an agent

Three checks stand in front of Tracon's HTTP endpoints: the
[run authorization handler](/guides/embedding/#6--run-and-session-authorization), session ownership and the tenant's quota.
A run you start from your own code does not pass them. `catalog.ResolveAsync(...)` followed by `RunAsync`
records the run and authorizes its tools, and that is all: queued runs, approval resumes and scheduled
triggers start with no caller to check, so the checks sit at the doors that have one.

A host that runs agents on behalf of a user asks `RunAdmission` itself, first:

```csharp
var admission = provider.GetRequiredService<RunAdmission>();

var decision = await admission.CheckAsync("summarizer");

if (decision.IsAllowed)
{
    await agent.RunAsync("Summarize it.");
}
else
{
    // decision.Denial says which check refused; decision.Reason is the text the HTTP endpoints give.
    Console.WriteLine($"{decision.Denial}: {decision.Reason}");
}
```

The answer is the one the HTTP run endpoints give. The registered `IRunAuthorizationHandler` decides first
(a handler that throws denies the run), then session ownership, then the quota. The tenant comes from your
`ITenantContext`. The user comes from an open `AmbientRunAttributionScope`, and otherwise from
`IRunAttributionContext`; that is the identity the session manager records as the owner of a session it
opens, so the user who passes the check is the user who owns the session. A refusal is a value, not an
exception. For a spent quota it carries the metric, the period, the limit, the amount used and when the
counter resets.

| Check | `RunAdmission` | A plain `RunAsync` |
|---|---|---|
| Run authorization handler | asked | not asked |
| Session ownership | compared with the session's owner | the owner is recorded for a new session, never compared |
| Tenant quota | read at the door | not read; the run's consumption is still counted when it ends |
| Tool authorization | not its job | applied |

`CheckAsync` runs no model, opens no session and spends no quota; you start the run. The quota is read at
the door and counts runs that already ended, so simultaneous callers can pass it together.

## Queue a workflow run from your own code

A workflow run that a restart must not lose is a queued run: the row and the job the HTTP endpoint writes
for `Prefer: respond-async`. `IWorkflowRunQueue` writes both from host code, so a domain event handler or a
background service starts, resumes and answers a recoverable workflow without a loopback request and without
a job handler of its own (a hand-written job around `IJobStore.EnqueueAsync` has no queued row, no
recovery chain and no checkpoint to resume from).

```csharp
var queue = provider.GetRequiredService<IWorkflowRunQueue>();
var admission = provider.GetRequiredService<RunAdmission>();
var tenantId = "acme";
var userId = "user-42";
var sessionId = "episode-12";
var assetId = Guid.NewGuid();

// In the handler's own body: the ambient scopes belong to the method that opens them.
using (AmbientTenantScope.Begin(tenantId))
using (AmbientRunAttributionScope.Begin(userId, labels: null))
{
    var decision = await admission.CheckAsync("render-episode", sessionId);

    if (decision.IsAllowed)
    {
        var queued = await queue.EnqueueRunAsync(
            new WorkflowEnqueueRunRequest
            {
                WorkflowName = "render-episode",
                RunId = assetId,
                SessionId = sessionId,
                Labels = new Dictionary<string, string> { ["asset"] = assetId.ToString() },
                RejectIfSessionActive = true,
            });
    }
}
```

The tenant is the ambient one, the gates are [yours to ask first](#check-the-run-gates-before-you-run-an-agent),
and the call is idempotent when you name the `RunId`. The queue is scoped: a singleton background service
creates a scope for each call. What it decides and what it refuses is in
[Queue a run from your own code](/concepts/workflows/#queue-a-run-from-your-own-code).

To resume or answer a run, ask `admission.CheckContinuationAsync(sourceRunId)` instead of `CheckAsync`: it
puts the run you continue in the question your `IRunAuthorizationHandler` is asked, as the resume and
respond endpoints do. `CheckAsync` carries no run id, so a rule such as "a user continues only their own
runs" would let the call through.

## Check a definition before you save it

A host that writes definitions from its own code (a seed, a migration, an import tool) calls
`IAgentDefinitionStore.SaveAsync`. The store keeps what it is given. It does not compile the
definition, so one that cannot be compiled (an Anthropic model with a `Temperature`, a tool nobody
registered) is saved, and the first call that resolves the agent fails. The HTTP writers and the
import check a definition before they save it. `IAgentDefinitionValidator` is the same check, for
your own code:

```csharp
var validator = provider.GetRequiredService<IAgentDefinitionValidator>();
var store = provider.GetRequiredService<IAgentDefinitionStore>();

var definition = new AgentDefinition
{
    Name = "support",
    Instructions = "Answer questions about orders.",
    Model = new ModelBinding { Provider = "anthropic", Model = "claude-sonnet-5-5", Temperature = 0.2f },
};

var report = await validator.ValidateAsync(definition);

if (report.Valid)
{
    await store.SaveAsync(definition);
}
else
{
    foreach (var message in report.Messages)
    {
        if (message.Severity == ValidationSeverity.Error)
        {
            Console.Error.WriteLine($"{message.Code} at {message.Path}: {message.Message}");
        }
    }
}
```

The report lists every finding, not the first. A finding with `Warning` severity leaves `Valid` true;
read it too, for example `single_brace_placeholder` when the instructions write `{customer}` and the
agent declares a parameter `customer` (the placeholder is `{{customer}}`). The warning fires only for a
name the agent declares, so a JSON example in the instructions stays quiet; the
[parameters section](/concepts/agents/#parameters) lists what the validator does not report. The report never calls a
model and writes nothing. It reads the model credential and the egress policy of the ambient tenant, so
call it inside the tenant the definition belongs to. The codes are the ones `POST /api/agents/validate`
returns and never change inside a major version.

## Read next

- [Embedding into a host application](/guides/embedding/) — the tenant, attribution and authorization these calls read
- [Starting runs and attribution](/concepts/starting-runs/) — every way a run starts, and what each one records
- [Jobs, schedules, and queues](/guides/background-work/) — the worker that runs a queued workflow
