---
title: Runs and recording
description: Understand default-on run recording, ordered events, streaming, errors, replay, comparison, and traces.
sidebar:
  order: 3
---

A **run** is one execution of an agent. Recording is on by default for agents resolved
through the Tracon catalog, whether the call came from HTTP, the console, a
workflow, an eval, or your code. You can disable it. A failed store write also leaves
the agent running, so recording is best-effort rather than an availability dependency —
and after the first store failure, recording stops for the rest of that run. Which
records carry a stronger guarantee than this one is set out in
[What is guaranteed to be written](/concepts/governance/#what-is-guaranteed-to-be-written).

Four kinds of work record a run, named by its `kind`:

| `kind` | What the run records |
|---|---|
| `Agent` | One execution of an agent |
| `Workflow` | One execution of a [workflow](/concepts/workflows/) |
| `Eval` | A call an [evaluation](/concepts/evaluation/) makes |
| `Step` | A [step your own code runs](/guides/step-runs/) without a model of its own |

## How recording happens

`IAgentCatalog.ResolveAsync` applies the registered decorators. The four built-in
decorators have this outer-to-inner order:

```mermaid
flowchart LR
    accTitle: Agent execution decorator order
    accDescr: Run recording wraps telemetry, tool approvals, structured response validation, and the compiled agent. Custom decorators can participate through their configured order.
    REC["RunRecordingAgent<br/>order 0 — outermost"] --> OTEL["OpenTelemetryAgent<br/>order 10"]
    OTEL --> APR["ToolApprovalAgent<br/>order 20"]
    APR --> VALIDATE["StructuredResponseValidatingAgent<br/>order 30"]
    VALIDATE --> AGENT["the compiled AIAgent"]
```

Recording is outermost among the built-in decorators, so its duration includes the
inner layers. Structured response validation is innermost and checks the final
agent response. Tool approval sits between validation and telemetry. A custom
`IAgentDecorator` can change the surrounding chain through its `Order`.

Decorators are plain `DelegatingAIAgent` wrappers rather than MAF middleware, because
middleware is per-agent and a harness agent adds its own inner decorators. An outer
wrapper behaves identically for every agent type.

:::note[Recording never breaks a run]
If the run store fails, the run continues and the error is logged. Observability does
not get to break function. The same rule holds for the audit trail — with one
deliberate exception, described in [governance](/concepts/governance/).
:::

## What a run carries

The summary — `GET /api/runs/{runId}` — has status, timings, token counts, error
class, and cost when pricing is configured. It does not carry the conversation.

`Queued` means the run has not started its work. A queued run (`Prefer: respond-async`)
waits for a worker, and a workflow run waits for a concurrency slot when
`MaxConcurrentRuns` or `MaxConcurrentRunsPerTenant` workflows are already going (see
[How many runs go at once](/guides/background-work/#limit-workflow-runs-per-tenant)). The record
reads `Running` once the run has what it waited for.

`modelProvider` names the provider that actually answered — the same provider
`modelId`'s model came from. `cost` is a **price snapshot**: it also carries the
unit price (per million tokens) that was applied for input, output, and any
prompt-cache read or write, computed once when the run ends. A later change to your
pricing catalog or configuration never rewrites a run's already-known cost —
`POST /api/stats/recalculate-costs` only fills in runs whose price was unknown
at the time, it never re-prices a run that already has one.
`cost.includesOtherModels` is `true` when the run's usage includes tokens another model
spent (a context summarizer, a loop judge or a `search_knowledge` embedding), each share
priced at the model that spent it; such a run has no single unit price, and the
recalculation never re-prices it. `false` means only the run's own model spent; `null` means
it is not known: a run recorded before the marker existed, or a cost priced for one model
alone (a run judge's call, for example).

Prompt-cache tokens are counted **inside** `usage.inputTokens`, never beside it:
`cachedInputTokens` were served from the cache, and `cacheWriteInputTokens` and
`cacheWriteLongInputTokens` were written into it with the short and the long time to
live (Anthropic: five minutes and one hour, which it bills apart). The cost has a term
for each: `cachedInputCost` and `cacheWriteCost` are taken out of `inputCost` and billed
at their own rates, so a run's total is the sum of all four terms and never only the
first two. A counter the provider did not report is `null`, not `0`. A model with no
write rate keeps its written tokens in `inputCost`, as before the rate existed.

A run that ends `Failed` or `Canceled` keeps the tokens the provider reported before it
ended. Every model call counts once, however the run ended: the calls of a tool loop whose
third call failed, an answer a content filter or the output limit cut off, a stream that
dropped after it reported its usage, a run a budget stopped, a run its caller canceled. The
run's `usage`, its `cost` and the tokens the tenant's quota counts carry that total, the same
as for a run that completed. A call that failed reports nothing and adds nothing; when a
fallback model answered instead, only its answer counts, and the cost is priced at that
model. When no usage was reported before the run ended (it failed on its first call, the
provider reports no counts, or a stream was canceled before its usage arrived), `usage` is
`null`, not `0`, `cost` is unknown, and the quota counts the run with no tokens. A child
agent run writes its own usage on its own row, and the run above it never adds it a second
time: `treeUsage` is where the two are added.

A run can spend tokens on more than one model: the context compaction
summarizer and the judge of an `aiJudge` loop criterion can run on models of
their own. Their tokens are in the run's `usage`, and the tenant's quota
consumes the same total. Each model's share is priced at that model's own price,
and `cost` is the sum of the shares. When the summarizer's or the judge's binding
falls back, its share is priced at the fallback model that answered, and
`modelId` still names the agent's model. Such a cost carries no unit price — the
three per-million fields are `null`, because one rate cannot describe a total
that several rates produced. A model with no price adds nothing to `cost`; its
tokens are not priced at the agent's rate. When no model of the run has a price,
`cost` is unknown, and a later recalculation prices all of the run's tokens at
the agent's model.

`cost` is the **token** cost. What a run spent that is not tokens — speech characters, render
seconds, minutes of audio that a workflow function node or a tool reported — is a total of
its own: `nonTokenCost` on the run summary, and `treeNonTokenCost` for the run and every
run below it, the run's own share already included, so the two are never added. Only an
amount in `Tracon:Pricing:Currency` adds; Tracon never converts one currency into another
and never adds a quantity across units. `nonTokenCost` is `null` when the run reported
nothing, which is not zero, and an `amount` of `null` beside a non-zero `unsummedItemCount`
means items were reported but none could be priced: unknown, not free. The
[budget, the tenant's quota and the `run.completed` webhook](/concepts/workflow-function-nodes/#report-what-a-node-spent-beyond-tokens)
count the reported amount beside the token cost. `GET /api/stats`, the dashboard and the
comparison of two runs show the token cost only.

A total over many runs never adds amounts in two currencies. When the runs behind it are
priced in more than one, the total keeps no amount and no currency, and `currencyCount` says
how many there are: `treeCost` and `treeNonTokenCost` on a run, the totals of
`GET /api/stats` (with every breakdown's cost, since a breakdown carries no currency of its
own), every point of `GET /api/stats/timeseries`, an experiment arm, and the judge cost of
the online evaluation window. Each run keeps its own `cost`. Letter case is not a second
currency. The tenant's quota and the root's `run.completed` webhook then count what a single
currency can say: the quota counts the root's own cost and the cost of every child run
priced in `Tracon:Pricing:Currency` (a child in another currency adds its tokens only),
and the webhook counts the root's own cost. The
built-in pricing prices every run in `Tracon:Pricing:Currency`, so more than one currency
comes from a custom `IRunPricingResolver` or from a currency setting changed over time. The
console shows *mixed currencies* where the number would be. `GET /api/runs/{runId}/usage` lists the items
a function node reported, and `GET /api/runs/{runId}/tools` carries a tool's measurement on its call.

`agentVersion` names the definition version a run used. The row of a workflow run records
the version of the workflow definition it was compiled from, and a resume or a response is
stamped with the version it ran, so a waiting run continues with the same definition (see
[Versions, rollback and pinning an agent step](/concepts/workflows/#versions-rollback-and-pinning-an-agent-step)).
An agent step pinned to a version records that version on its own row. The field is `null`
for a code-defined agent or workflow, and for a workflow row written before versions were
kept.

The conversation is the **event stream**, written with gapless sequence numbers by a
single writer:

```mermaid
stateDiagram-v2
    accTitle: Recorded run event lifecycle
    accDescr: A run starts, emits zero or more message and tool events, then ends exactly once as completed, failed, cancelled, or awaiting input.
    [*] --> RunStarted
    RunStarted --> MessageDelta
    RunStarted --> ToolInvoking
    MessageDelta --> MessageDelta
    MessageDelta --> ToolInvoking
    ToolInvoking --> ToolInvoked
    ToolInvoking --> ToolFailed
    ToolInvoked --> MessageDelta
    ToolFailed --> RunFailed
    MessageDelta --> MessageCompleted
    MessageCompleted --> RunCompleted
    RunCompleted --> [*]
    RunFailed --> [*]
```

One writer producing the numbers is what makes the live stream and a later replay
identical, and it is what lets a client resume with `Last-Event-ID` after a dropped
connection.

A run ends **once**, and which ending it gets is decided by what actually happened
rather than by the exception type that surfaced. `Canceled` means somebody asked
for the run to stop — the caller's request went away, or a cancel request reached
the run, on the process that owns it or from another instance (`RunRecord.CancelRequestedAt`
holds the time of a request that came through the run's row). A model call that simply never came back is
`Failed` with the `Timeout` error class, even though .NET reports an `HttpClient`
timeout as a `TaskCanceledException`. The distinction matters when you alert on
these: cancellations are user behaviour, timeouts are an outage.

`Completed` also means that nothing is left to answer. A response that waits for a tool approval closes
`AwaitingApproval`, and a tool that waits for the user's input closes `AwaitingInput`. A response that asks for
any other input fails the run with
[`InputRequestUnsupported`](/concepts/run-errors/#input-requests-tracon-cannot-answer): Tracon has no way to
carry the answer back, so it never reports the question as a finished answer.

A cancelled run is still a **recorded** run: the record and the events written
before the stop stay readable, and the ending is `Canceled` rather than a gap.
What cancellation does prevent is a half-written row after it. Every store
Tracon ships — and every store a contract suite passes — throws
`OperationCanceledException` from a call whose token was already cancelled and
writes nothing at all, so a cancelled run never leaves a partial record behind.
[Write your own store](/guides/write-your-own-store/#cancellation-the-one-promise-every-store-makes)
has the rule in full for a custom implementation.

```bash
curl -N http://localhost:5081/tracon/api/runs/{runId}/events
```

The stream opens with a `retry: 3000` block, with or without `Last-Event-ID`, and writes
a `: waiting` comment on every poll (every 250 ms by default) while the run is quiet.
Neither carries data, so a reader that follows the SSE rules drops both. `retry: 3000`
is the time in milliseconds a browser's `EventSource` waits before it reconnects, so every
client of an instance that restarted waits the same, known time instead of the default of its
own browser. The delay does not spread the clients out: they all come back together. The
streamed answer of `POST /api/agents/{name}/run` is not resumable and does not send it.

### Behind a reverse proxy

Every stream Tracon writes itself (the run event stream, the streamed answer of
`POST /api/agents/{name}/run`, AG-UI, and `stream: true` on Chat Completions and Responses)
carries `X-Accel-Buffering: no` and `Cache-Control: no-cache, no-store, no-transform`. The MCP
endpoint's stream is written by the MCP library and carries `X-Accel-Buffering: no`. The A2A
streaming answer (`SendStreamingMessage`) is written by the A2A library; Tracon adds
`X-Accel-Buffering: no` to it, but the library sends no keep-alive: measured against a silent model,
it sent no byte, headers included, until the agent answered, so give the A2A location an idle
timeout longer than your slowest agent. A proxy that honours the headers passes each frame on as it arrives. A proxy
that ignores the header and buffers the response holds the first events of a quiet run
until its buffer is full. Measured with nginx 1.27 in front of the sample host, on a run
that stayed silent:

| nginx configuration | First events reach the client |
|---|---|
| Default (honours the header) | At once |
| `proxy_ignore_headers X-Accel-Buffering;` with the default HTTP/1.0 upstream | After 74 seconds, 4 KB at once |
| The same, with `proxy_http_version 1.1;` | At once |

Do not ignore the header. If your configuration has to, turn buffering off for the
location and speak HTTP/1.1 to the application:

```nginx
location /tracon/ {
    proxy_pass http://app;
    proxy_http_version 1.1;
    proxy_buffering off;
}
```

Another proxy or a CDN was not measured. Look for its equivalent of `proxy_buffering off`
and make sure it does not compress `text/event-stream`.

### Two SSE contracts, not one

This is a **different** stream from the one `POST /api/agents/{name}/run` returns, and
the two do not share a frame-name contract. Both report `Content-Type:
text/event-stream`, so the `event:` name is the only way to tell them apart:

| Stream | Frame names |
|---|---|
| `POST /api/agents/{name}/run` | `run` · `update` · `approvals` · `loop.iteration-completed` · `custom` · `done` · `error` — one per step of that single live call |
| `GET /api/runs/{runId}/events` | `run.started` · `message.delta` · `tool.invoking` · `tool.invoked` · `tool.failed` · `run.completed` · `run.failed` and one more per event type in the diagram above — the recorded, append-only log |

The workflow run stream has a third set (`run` · `event` · `done` · `error`), and the
OpenAI-compatible endpoints use the OpenAI wire format.

The live stream's `custom` frames are the one place the two contracts meet, and each
frame's data is the same recorded event `/events` serves, byte for byte. A
`tracon.citation`, `tracon.content`, `tracon.context` or `tracon.tool.progress` event is
sent the moment the run records it, between `update` frames. Right before `done`, the
stream sends the run's own recorded notices from a fixed list —
`tracon.output.truncated` and `tracon.output.filtered` always, `tracon.quota.threshold`
when it is published to the run stream. The [HTTP API](/http-api/#streaming) page lists the rules. The
`loop.iteration-completed` frame of an agent with a loop is the other: it has the name
and the data of the recorded `LoopIterationCompleted` event, and it arrives between two
iterations, not before `done`.

A client written against one contract will not decode the other; pick the endpoint
that matches what you are building — a live turn, or a run's full recorded history.

The `id:` of a live frame counts the frames of that one response (`0` is `run`, then
the `update` and `custom` frames, then `done`). It is not a sequence number of the recorded log, so do not send
it as `Last-Event-ID` to `GET /api/runs/{runId}/events`: that header takes a sequence
number from the `/events` stream itself. To pick up a run after a dropped live
connection, read `/events` from the beginning (or from the last sequence you read there).

Tool calls are also written individually — name, arguments, result, duration, error —
so "which tool failed and with what input" is a query, not a log search. A call is
[recorded where it happens](#tool-calls-are-recorded-where-they-happen), so the row is
there when the run fails or is cancelled too.

A reasoning model's thinking is a separate event type, `ReasoningDelta`, never merged
into `MessageDelta`. It is off by default — reasoning output can run far longer than
the answer, and it can restate user input in a form the final answer never shows:

```csharp
services.Configure<TraconOptions>(options =>
    options.RunRecording.RecordReasoningDeltas = true);
```

With it off, a reasoning model still streams its thinking to the caller in real time —
this setting only controls whether it is **recorded**.

### Streamed text is written behind the stream

A streamed reply is recorded as `MessageDelta` events, one for each chunk the model sends, and the run row carries
no copy of the text: these events are where the reply lives. Tracon does not make the stream wait for the store once
for each chunk. A chunk is numbered and handed to every sink at once, and its store write is queued; a task of the
run writes the chunks that queued while the previous write was on its way as one group, in one
[`IRunStore.AppendEventsAsync`](/guides/write-your-own-store/#write-events-in-a-group) call. There is no timer and no
batch size to tune: a slow store gets larger groups and a fast one smaller, and a store with a network in front of
it pays one round trip for a group and not one for each chunk. Reasoning chunks (`ReasoningDelta`) go the same way.

The order does not change. Every other event (a tool call, an approval, a custom event, the end of the run) waits
until the queue is empty and is then written before its own call returns, so the store holds the events in the
order of their sequence numbers. The end of the run writes the queue whether the run completes, fails or is
cancelled, and whether the caller read the stream to its end or walked away. That write takes no cancellation from
the caller, and it gives up on a store that does not answer within five seconds, as the closing write of the run does.
At most 1,024 chunks (or 256 K characters) are waiting for the store at a time, the group being written included; past that the stream waits for the store, as it waited for
every chunk before.

**What it costs.** A process that dies while chunks are queued loses them: the group on its way to the store and
what queued behind it, about one round trip of text. What the store holds afterwards is the start of the reply, with
no gap in the sequence numbers, and the run is left for [reconciliation](/guides/reliability/) to close. A group
the store refuses is lost whole and turns recording off for that run, as a refused write always did: it is counted
at the `event` stage of `tracon.run.recording_failures` once, and the log entry says how many chunks were lost.

Set `RunRecording:WriteDeltasBehind` to `false` to write each chunk before the stream continues, when the record of a
reply must be as complete as the reply the caller saw and one store call for each chunk is acceptable. The setting
changes nothing when `RecordMessageDeltas` is off.

### Tool calls are recorded where they happen

A tool call that goes through the tool chain is noted in memory when it starts and when it
ends, inside the run. The chain holds the layers every such tool passes: the budget check,
the authorization handler, argument validation, the timeout, the approval and the output
limit. Code tools, MCP tools, the session workspace, the knowledge search and the
conversation memory search go through it. The run writes the rows when it closes. Nothing
is stored before that, so a process that stops while a run is open leaves no row for these
calls.

That keeps the trail when a run does not end well. A queued run, a run that continues an
answer, an agent step of a workflow and the non-streaming form of the `/v1/*` endpoints do
not stream, so they have no messages to read their calls from until the model answers. When
a run of that kind fails or is cancelled before then, it still has the row and the events of
every call that went through the chain. The budget refuses its next model call, the
provider is down, somebody cancels the run: the calls are there.

| What happened to the call | What `GET /api/runs/{runId}/tools` and the events show |
|---|---|
| It ended | One row with the result and the duration; a `tool.invoking` and a `tool.invoked` event |
| The tool failed, or the chain refused it (budget, validation, timeout) | One row with the error; a `tool.failed` event |
| The run was cancelled while it ran | One row with the error *The run ended before the tool result arrived.*; a `tool.invoking` event |

A call is one row, and its duration is measured whether the run streams or not. A call
that the chain denied for lack of permission is an ordinary result, not an error: the row
has `authorizationDenied` set and no error. A run that does not stream and fails or is
cancelled has no messages, so it writes the calls the chain noted. A run that answered keeps
the rows its messages hold; when it does not stream, each row takes its duration and its
time from what the chain noted. A call that the chain noted and the answer does not hold
gets no row of its own: a model link
ran it, the provider failed over, and the next link was answered from its result, so the
call is not listed twice. A tool that a `Turn` ring of an agent extension adds is the
exception: the next link can run it again, and the run still lists one call. When a run fails or is cancelled, the events of its calls carry
the times the calls really ran.

Some tools are outside the chain, among them a hosted tool, an agent called as a tool and
the background agents, the framework's own `load_skill`, `read_skill_resource` and
`run_skill_script`, the file memory and to-do tools, and the harness's `mode_*` tools. A tool
that an [agent extension brings](/guides/any-maf-feature/#tools-that-an-extension-brings) goes
through the chain. The messages of the answer are the only record of a call outside it. A run that does not stream has a row for it when the run succeeds, with no duration,
and has none when the run fails.

### Writing your own event

The event types above are a closed set — the console maps every one of them to a
specific visual, and a client can rely on that never changing shape. `RunEventType.Custom`
is the one deliberate escape hatch: your own tool writes it directly, through the
writer your run already carries:

```csharp
[TraconTool("mark_preview_ready", "Marks an order's preview as ready to review.")]
public static async Task<string> MarkPreviewReady(string orderId)
{
    var writer = TraconRunContext.Current?.Writer;

    if (writer is not null)
    {
        await writer.AppendAsync(new RunEventDraft(RunEventType.Custom)
        {
            CustomType = "contoso.preview-ready",
            Payload = $$"""{"orderId":"{{orderId}}"}""",
        });
    }

    return $"Preview for order {orderId} is ready to review.";
}
```

`CustomType` names your event — 1-128 characters, lowercase ASCII letters,
digits, `.`, `_`, or `-`. It is required on a `Custom` event and rejected
(`ArgumentException`) on every other type: a caller who sets it on a built-in
event type gets told immediately, rather than having it silently dropped by
every store. The `tracon.` prefix is reserved, so a built-in
custom type can never collide with your own. Tracon writes these:
`tracon.quota.threshold` (the [quota threshold notice](/concepts/governance/#quotas-and-rate-limits)),
`tracon.output.truncated` (see [Truncated output](/concepts/run-errors/#truncated-output)),
`tracon.output.filtered` (see [Filtered output](/concepts/run-errors/#filtered-output)),
`tracon.content` and `tracon.workflow.event` (see
[Content and events the run has no type for](#content-and-events-the-run-has-no-type-for)),
`tracon.citation` and `tracon.context` (see [Citations and message sources](#citations-and-message-sources)),
`tracon.tool.progress` (see [Tool progress](#tool-progress)),
`tracon.tool.input.declined` (a [server's request for input](/concepts/tools/#a-server-asks-the-user-for-input)
that Tracon answered with `decline`), `tracon.agui.tools.ignored` (tools an
[AG-UI front end](/guides/ag-ui/#front-end-tools) declared that the agent does not carry) and
`tracon.client_call_withheld` (a call to a [client-side tool](/guides/client-side-tools/#when-the-model-asks-for-a-server-tool-and-a-client-side-tool-together)
that Tracon held back because the model asked for a server tool in the same answer; the payload is
`toolCallId` and `toolName`).
`AppendAsync` rejects any value under that prefix, so a `Custom` event carrying it can
only have come from Tracon itself. `Payload` is yours too — Tracon makes no claim about
its shape and never reads it.

The console draws an unrecognized `CustomType` with a single generic card —
its own name as the title, `Payload` pretty-printed as the body — so a new
custom type never needs a console change to show up. When a built-in event
type already fits what happened, use that instead; `Custom` is for events
Tracon has no name for.

### Content and events the run has no type for

A model response carries more than text and tool calls, and a code workflow can raise
events of its own. Anything Tracon has no event type for is **recorded, not dropped**, as a
`Custom` event under a reserved type. Its `Text` is a short summary; its payload never
carries the content itself, only metadata and, where noted, one bounded text.

| `customType` | Written for | `Text` | Payload keys |
|---|---|---|---|
| `tracon.content` | A hosted tool call or result that no registered hosted tool owns (the harness's web search, image generation, hosted MCP) | `web_search call`, `web_search result` | `type` (`hosted_tool_call` or `hosted_tool_result`), `tool`, `callId` |
| `tracon.content` | An `ErrorContent` the provider returned inside a response | `error: <code>` | `type` (`error`), `errorCode` (cut at 64), `message` (cut at 2 048) |
| `tracon.content` | Generated or attached data | `data: <media type>` | `type` (`data`), `mediaType`, `length` in bytes — never the bytes |
| `tracon.content` | A `UriContent` | `uri: <media type>` | `type` (`uri`), `mediaType` — never the address, because a signed URL can carry a credential |
| `tracon.content` | A hosted file or vector store | `hosted file`, `hosted vector store` | `type`, `id` |
| `tracon.content` | An [input request Tracon cannot answer](/concepts/run-errors/#input-requests-tracon-cannot-answer), which fails the run | `unsupported input request: <type>` | `type` (`input_request`), `clrType`, `requestId` |
| `tracon.content` | Any content type Tracon does not know yet | `unrecognized content: <type>` | `type` (`unrecognized`), `clrType` |
| `tracon.workflow.event` | A `WorkflowEvent` that is not one of the types the workflow stream already maps | The event's type name | `eventType` (full name), `executorId` when the event derives from `ExecutorEvent`, `data` (cut at 2 048 characters) |

Plain text and reasoning keep their own events (and their own options), tool calls and
results keep the tool events, and so does a call of a [hosted tool](/guides/hosted-tools/) that the host
registered: a `ToolInvoking` and a `ToolInvoked` event under the registered name, with the provider's call
identifier and no payload (its cost is on the tool invocation record), usage is part of the run's usage, and an approval request is
the run's pending request, so none of those writes a `tracon.content` event. A workflow
event's `data` is the text of a string or chat message, and only the type name of anything
else — never the object's `ToString()`.

Both types follow `RecordToolPayloads`: with it off the event and its `Text` stay and the
payload is `null`. A `tracon.content` event of a hosted call also names the call in
`toolCallId`, also with payloads off, and the live stream of an agent run sends it as it is
recorded (see [What a live stream shows while the run goes on](#what-a-live-stream-shows-while-the-run-goes-on)).
A workflow run only ever writes `tracon.workflow.event`, and
its stream (`POST /api/workflows/{name}/run`) sends it as an `event` frame like every
other recorded event.

### Citations and message sources

Two more reserved events say what an answer rested on.

| `customType` | Written for | `Text` | Payload keys |
|---|---|---|---|
| `tracon.citation` | Each citation the model attached to its answer (a web search, a file search, a retrieval tool) | `citation`, or `citation: <tool>` — never the title | `type` (`citation`), then each of `title`, `url`, `fileId`, `toolName`, `snippet` and the cited span `start`, `end` — `title` and `snippet` are cut at 2 048 characters, and a key the provider left out is not there |
| `tracon.context` | The first model request of the run | `context: <total> messages` | `type` (`context`), `sources`: a list of `type` (`External`, `ChatHistory`, `AIContextProvider`), `id` (the provider's, when it has one) and `count` |

A citation's `url` is the scheme and host of the source (`https://example.com`), because a retrieval tool's citation can
point at a signed address whose path or query is a credential. `RunRecording:RecordCitationUrls` writes the whole address.
Either way the user information of an address (`user:password@`) is never written, and an address that is not an
absolute `http` or `https` address is left out while the event stays. One event for each citation, however many
updates of a stream show it. A citation is not message text: it is recorded with `RecordMessageDeltas` off. It follows
`RecordToolPayloads`: with it off the event and its `Text` stay and the payload is `null`.

`tracon.context` counts messages and carries none of them. It answers one question: how many of the messages the model
saw did conversation memory or a retrieval provider add. Every run that calls a model carries it, so a client that counts events or reads the first `Custom` event as its own selects by `customType`. It is written once for each run, on the agent's own first model
call; the later calls of the tool loop, the context summarizer and a loop judge write none, and a child run writes its
own. A message with no source counts as `External`. Because it holds counts only it is written with `RecordToolPayloads`
off.

### Tool progress

An MCP server can report how far a long tool call has come. Tracon asks for it with a
`progressToken` and records each report it keeps as a `tracon.tool.progress` event, with the
tool's name in `toolName`, the call's identity in `toolCallId` and `progress: <n>/<total>` in
`text`. The payload holds `type` (`tool_progress`), `progress`, `total` when the server gave
one and `message` when it sent one (cut at 2 048 characters).

The server is not trusted. One call writes at most `MaxEventsPerCall` events (default 100),
no two closer than `MinInterval` (default 1 second); of the values that arrive in between,
the last one is written. A value that is not a finite number of zero or more, or that does not
increase, is dropped. With `RecordToolPayloads` off the numbers are still recorded and the
message is not.

```csharp
builder.AddTracon()
       .UseMcp(o =>
       {
           o.ToolProgress.MaxEventsPerCall = 40;
           o.ToolProgress.MinInterval = TimeSpan.FromSeconds(2);
       });
```

<!-- claim:option McpToolProgressOptions.Enabled=true -->
Progress is on by default; set `Tracon:Mcp:ToolProgress:Enabled` to `false` to send no
`progressToken` at all. With `Tracon:Mcp:EnableTasks` on, a server that offers the MCP Tasks
extension gets no token either: its calls may run
[as tasks](/guides/external-agents/#call-long-tools-as-tasks), and a task reports no progress.

## What a live stream shows while the run goes on

`POST /api/agents/{name}/run` sends four reserved events as `custom` frames the moment the run
records them: `tracon.citation`, `tracon.content`, `tracon.context` and `tracon.tool.progress`.
The frame is the recorded event, so what a client sees live is redacted exactly as the record
is. Only the run the request started sends them; a sub-agent's events stay in its own run. A
client that reads this stream slower than the recording's `SinkTimeout` allows gets no more of
them for that run. The [AG-UI endpoint](/guides/ag-ui/#run-signals) sends a narrower set to the
browser, and holds at most 256 of them for a front end that has stopped reading. The record
keeps every one.

## Place a run in a tree

When an agent calls another agent, Tracon places the child run itself. Code that runs an agent
inside another run — an executor of a workflow built in code, a [step](/guides/step-runs/), a
tool of an agent run — places it by naming the run it is in as the parent:

```csharp
var response = await agent.RunAsync(
    "Summarize the article.",
    options: new TraconRunOptions { ParentRunId = TraconRunContext.CurrentRunId });
```

When the parent is the run your code runs in, and that run belongs to the same tenant, the
child takes from it everything a child needs:

| Field | What the child gets |
|---|---|
| `rootRunId` | The parent's root |
| `depth` | The parent's depth plus one |
| Budget | The parent's budget, the same object: one ceiling for the whole tree |
| Session | The parent's session, unless the child is given one of its own |
| Culture | The parent's culture |

A value you set on `TraconRunOptions` wins over the parent's. The parent's `treeUsage` and
`treeCost` then count the child, `GET /api/runs/{runId}/tree` lists it, the quota counter counts
its tokens and cost under the root's name and no second run, and cancelling the root cancels
it. A run of another tenant is never joined: a child whose tenant is not the parent's starts a
tree of its own, and its record names no parent and no root.

A parent named **outside** the run it belongs to (a background task, a job that runs later)
still places the run below it: Tracon reads the parent from the store before the run starts,
filtered by the run's tenant, and the run gets `depth` 1 and the parent as its `rootRunId`.
Tracon does not take the depth from the row, so for a run deeper in a tree pass the real
`RootRunId` and `Depth` yourself; a `RootRunId` you pass is read the same way. Such a run cannot
reach the parent's budget, so it gets one of its own: its limits apply to it, and its tokens and
cost go to the quota counter of its own name, with no run counted. Pass the root's `Budget` to
keep one ceiling, or open the work as a [step](/guides/step-runs/) with the parent named there.

A parent or a root the store does not return for the run's tenant is not recorded: a run of
another tenant, a run that does not exist, a run whose row is not written yet, and a store that
cannot be read all leave the run a **root** of its own tree, counted as a run, with `depth` 0
whatever `Depth` says. A store that cannot be read is logged and counted on
`tracon.run.recording_failures` with the stage `lineage`; the run itself goes on. To attach a
child to a parent you start at the same moment, start the parent first, or open a
[step](/guides/step-runs/).

A run below a parent is a **child run** with a child's rules. A tool that asks for approval
fails the run instead of waiting, the run receives no parameter values, it publishes no
`run.completed` webhook of its own, and online evaluation does not sample it. A run that names
no parent and no root is a root, as before.

## Cancelling a run

`POST /api/runs/{runId}/cancel` and `IRunCancellationService.CancelAsync` do the same thing: they stop a
run, whatever state it is in. The HTTP endpoint asks your authorization gate first; the service asks nothing,
so a host that cancels on behalf of a user applies its own rule before it calls. The tenant is the ambient
one, and a run of another tenant is `NotFound`, never forbidden.

| The run is | What the call does | `RunCancellationOutcome` | HTTP |
|---|---|---|---|
| `Queued`, and no process holds it | Cancels its job (the job's identifier is the run's) and closes the run `Canceled`, because no worker will ever close it | `Canceled` | `202` |
| `Running`, or `Queued` for a concurrency slot, in this process | Cancels its job, then signals the run's own token; the run closes itself `Canceled` at its next check point | `Requested` | `202` |
| `Running` on another instance | Writes the request onto the run's row; the owner reads it on its next heartbeat. It needs `Tracon:RunReconciliation:Enabled` | `Requested` | `202` |
| `Running` on another instance, reconciliation off | Nothing: no process would read the request | `NotReachable` | `409` |
| `AwaitingInput` or `AwaitingApproval` | Closes what the run waits on (a workflow's open requests, an agent's pending tool approvals), then closes the run `Canceled` | `Canceled` | `202` |
| `Completed`, `Failed` or `Canceled` | Nothing | `AlreadyEnded` | `409` |
| Not in this tenant | Nothing | `NotFound` | `404` |

`Requested` means the request reached the run, not that the run has stopped: read the final status from the
run. A run that waits for a person is different. Nothing holds it, so the call closes it, and the answer
to the HTTP call already shows `Canceled`.

Every call that reaches a run writes `cancelRequestedAt` on its row, in each state of the table, before the
run can close: the row of a run somebody cancelled says so. A `NotReachable` or `NotFound` call writes
nothing.

### Why a cancelled run stopped

A run can end `Canceled` for four reasons. The row tells them apart, so a sink or a reconciliation job that
reads it later does not need to have seen the stop happen:

| The run stopped because | `status` | `error.type` | `cancelRequestedAt` | Closing event text |
|---|---|---|---|---|
| Somebody cancelled it (the endpoint, `IRunCancellationService`) | `Canceled` | none | set | `The run was canceled.` |
| Its host stopped, or its job's lease went to another worker (a queued agent or workflow run) | `Canceled` | `interrupted` | none | names the stop |
| It ran out of time (its run timeout, its job's `maxDuration`) | `Canceled` | the limit's type, such as `job_max_duration_exceeded` | none | names the limit |
| Its process died and recovery or reconciliation closed it | `Failed` | `interrupted` or `orphaned` | set only when somebody had asked | the recovery's sentence |

An interrupted queued workflow run is not over: with `Tracon:Workflows:ResumeInterruptedRuns` on, its job
continues it from the latest checkpoint as a new run (see
[continuing an interrupted run](#continuing-an-interrupted-run)). An interrupted queued agent run whose job has
an attempt left (`TraconAsyncRunOptions.MaxAttempts` above 1) is run again by its next attempt under the **same**
id: the row opens again, and a sink hears a second start and a second end for that id. Cancelling such a run
before its next attempt starts cancels its job and stamps `cancelRequestedAt`, and from then on the row stays
closed. The `interrupted` type is classified `Infrastructure`. A run whose job was cancelled carries no error:
somebody asked.

A closed row keeps its first close. A cancel that reaches a queued run after a worker took its job and before
the worker opened the row wins: the worker's start leaves the row `Canceled` and the run never calls the model.
A closer that arrives second (a cancel, an expiry, reconciliation) writes nothing and tells no sink, so a sink
hears one end per attempt. A run that reconciliation closed as `orphaned` while its process was only silent stays
`Failed` when that process ends it later; the process's own closing event is still in the run's events.

```csharp
public sealed class StopWorkWhenTheRecordIsDeleted(IRunCancellationService cancellation)
{
    public async Task HandleAsync(Guid runId, CancellationToken cancellationToken)
    {
        // The reason goes to the audit entry and the log, never to the run's row; 256 characters at most.
        var result = await cancellation.CancelAsync(runId, "the record was deleted", cancellationToken);

        if (result.Outcome == RunCancellationOutcome.NotReachable)
        {
            // The run is on another instance and reconciliation is off: cancel it there, or turn reconciliation on.
        }
    }
}
```

**A cancelled run waiting for a person refuses what comes later.** The open requests of a workflow leave
the [request list](/concepts/workflow-requests/), so an answer to the cancelled run is refused with `400`
like an answer to any run that is not `AwaitingInput`. A pending tool approval is closed without a decision
(it reads `Expired`), and a decision on it is refused with `409`. When an answer lands in the same instant
as the cancel, the cancel wins: an answer that was accepted a moment before has opened a run, and that run is
cancelled with the one it answered. The call is audited as `run.cancel`, once for each run it cancels.

**A decision that was made first moves the cancel to the run that carries it out.** Deciding a tool approval
queues a run of its own; the run that asked stays `AwaitingApproval`. Cancelling the run that asked cancels
that run instead, and the result names it. A run still in the queue is cancelled before a worker takes it,
so the approved tool does not run. A run a worker has taken already is only asked to stop: the tool body
that began runs until it looks at its cancellation token, and what it did before then stays done. A run that
has finished answers `409`. A decision whose hand-off stopped halfway is closed for you: when its run was
written but its job was not, both that run and the run that asked are closed `Canceled`, so repeating the
decision (which writes the missing job) finds both closed and the tool does not run; when its run is not
written yet, the run that asked is closed `Canceled`, and the run the repeat opens is refused and closes itself
`Canceled` without calling the tool. A run a worker has leased and not yet started is stopped through its job
alone.

**What follows the close does not depend on the caller.** The audit entry and the cancel of the runs an
answer started are written on a budget of their own (30 seconds), so a caller that disconnects after the
run was closed does not leave them undone. When one of those runs runs on an instance this process cannot
reach, the call logs a warning and the run goes on until it ends by itself. An audit entry that is not written in
the budget is a warning in the log and not an error: the run is cancelled, and asking again would find it over.

**Cancelling a run you answered is cancelling its answer too.** An answered workflow run stays
`AwaitingInput` until its request's time comes, and the run that carried out the answer is a run of its own.
Cancelling the first one also cancels the second when it is still in flight.

### Steering a running run

Set `allowMessageInjection: true` on an agent definition (`AgentDefinition.AllowMessageInjection`) to let callers steer an active tool loop without cancelling the run.

- `POST /api/runs/{runId}/inject` (role `Operator`, scope `RunsWrite`, authorization action `RunAccess.Inject`) accepts `{ "text": "..." }` and queues the message in `run_injections`. It returns `202` with status `pending`, `400` for empty, whitespace, or over-limit text (`RunInjection.MaxTextLength`, 32,768 characters), `404` when the run does not exist in the current tenant or is denied by the authorization handler, and `409` with problem type `run_not_running`, `injection_not_enabled`, or `injection_queue_full` (`RunInjection.MaxPendingPerRun`, 16 pending messages).
- `GET /api/runs/{runId}/injections` (role `Reader`, scope `RunsRead`, `RunAccess.Read`) lists messages in acceptance order with derived status `pending`, `delivered`, or `expired` (unclaimed once the run ends).
- The executing instance claims pending messages right before its next model call, appends them as user messages so content guards, budgets, caching, and extension `ModelCall` rings see them, echoes them into chat history in order (`tool -> user -> assistant`), and strips them from outward response, SSE, and AG-UI surfaces.
- Each claimed injection emits one `tracon.run.injected` custom event (`injectionId`, `length`, and `text` only while `Tracon:RunRecording:RecordRunInput` is enabled) and writes one `run.inject` audit entry without the message text.
- Embedded host code calls `IRunInjectionService.InjectAsync` directly.
- Stored message text is protected with `ProtectedColumn.RunInjectionText` and bounded by `TraconRetentionOptions.RunInjections` (`Tracon:Retention:RunInjections:MaxAgeDays`, default 30 days).

## Observing events beyond the store

Register an `IRunEventSink` to receive every event as it is written, in addition to
the store — a live dashboard, a message queue, a second archive:

```csharp
public sealed class QueueRunEventSink : IRunEventSink
{
    // Bounded and non-blocking: a full channel drops the oldest event rather
    // than holding up the run. Your own background reader drains it.
    private readonly Channel<RunEvent> _pending = Channel.CreateBounded<RunEvent>(
        new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest });

    public ChannelReader<RunEvent> Pending => _pending.Reader;

    public ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
    {
        _pending.Writer.TryWrite(runEvent);

        return ValueTask.CompletedTask;
    }
}

services.AddSingleton<IRunEventSink, QueueRunEventSink>();
```

A sink runs on the hot path — Tracon awaits `OnEventAsync` directly and holds no
queue of its own in front of it, so the buffer above is yours to own. Queue and
return; do not publish to a message bus inline. One instance serves every concurrent
run, so it must be thread-safe. A sink that throws is disabled for the rest of that
run and logged; neither the store write nor any other registered sink is affected —
and that includes a sink whose own call times out with an `OperationCanceledException`
while the run itself is not cancelled. So is a sink that does not return: Tracon waits
`RunRecording:SinkTimeout` (30 seconds by default, `00:00:00` waits for ever) for one
event, then drops the sink for that run, counts the loss at the `sink` stage of
`tracon.run.recording_failures`, and leaves its call to finish on its own. Nothing is
remembered between runs, so every run that meets a sink which does not return waits the
whole time on its first event. Register none and nothing changes.

**A sink hears every run end, whoever ends it.** The runner writes the closing event of a run it ends in its own
process. A run that something else closes gets the same closing event, handed to the sinks of the process that
closed it: a workflow request that expired while the run waited, a tool approval that expired, a run cancelled
while it waited in the queue or for a person, a queued run whose job the queue refused, an answer that lost the
claim of its request to another one, a run a restart interrupted, and a run whose process stopped answering and
that reconciliation closed. The event is `RunCompleted` or `RunFailed`; a cancelled run is `RunFailed` with the
text `The run was canceled.`, as the runner writes it, unless its error names the stop (see
[why a cancelled run stopped](#why-a-cancelled-run-stopped)), and the run's own `status` says `Canceled`. A run that was
closed in the queue never started, so its closing event is the first event a sink sees of it. A domain record
kept in step with a run needs no other signal for the end of a run. Two limits: the runs the control plane
records for itself (an online evaluation's judge) never reach a sink, neither their start nor their end, even
when reconciliation closes one; and while the host stops, a run that reconciliation closed is told on a
best-effort basis, with a budget of its own per run, within the host's shutdown timeout. A run an answered workflow request left
`AwaitingInput` ends `Completed` when the request's time comes, and the sink hears that too: it is the first
event for that run since the one that said it was waiting.

Within one run, a sink receives events in sequence order, the same order the store
holds. A run writes from more than one place at once — concurrent tool calls, a child
run writing into its parent's stream, a workflow's steps — so Tracon numbers an event,
stores it and hands it to every sink as one step, and the next event waits for it. Two
consequences follow: a slow sink holds up that run's next event (another reason to
queue and return), and a sink must not append an event to the run it is observing —
directly, or by running work inline that writes into that run. Such an append would
wait for the event the sink is still handling, so it throws
`InvalidOperationException` instead, and the sink is disabled for the run.

One event is not stored at that step: a [streamed text chunk](#streamed-text-is-written-behind-the-stream) is
numbered and handed to the sinks at once and its store write is queued. A sink can therefore see a chunk before the
store holds it, so a sink that reads the run back from the store must not expect to find the chunk it was just
given. Every other event is in the store when its sink call is made.

**When a sink hears the end, the row says it ended.** The closing event (`RunCompleted`, `RunFailed`,
`RunAwaitingInput`) reaches the sinks after the run's final state is written: `IRunStore.GetRunAsync` inside the
sink returns the final `status`, `error` and `cancelRequestedAt`. For a workflow run that waits, its requests are
pending and in the inbox by then, so a sink can answer one at once (see
[answering from a sink](/concepts/workflow-requests/#answering-from-a-sink)). Only a store that failed breaks
this: the sinks are told the end anyway, and the row says what the store kept.

## Errors are classified

A failed run carries an error class, a fingerprint and a message that is safe to display, so failures can be
grouped and counted. The classes, the fingerprint, the message, and the two cases where an answer ends early
(truncated and filtered output) are on [Run errors](/concepts/run-errors/).

## Find runs

Filtering the run list by status and labels, the newest run of each label value, and the events of a
page of runs in one call are on [Find runs](/concepts/finding-runs/).

## Replay and comparison

- `GET /api/runs/{runId}/input` — the recorded input, when input recording is on
- `GET /api/runs/{a}/compare/{b}` — both summaries, verbatim; the client shows the
  comparison
- `POST /api/runs/{runId}/replay` — create a sessionless, single-turn replay. The
  default `ReplayTools` mode reuses recorded tool results; `NoTools` produces only
  the model response; `LiveTools` can repeat real side effects and therefore
  requires Admin. An agent carrying a [client-side tool](/guides/client-side-tools/)
  cannot be replayed in any mode — its call was never recorded on the server.
  A replay keeps the input and changes the conditions. Without `agentVersion` it
  runs the agent's **current** version, not the version the source run used. To
  repeat the source run's version, send its `agentVersion`. The console's
  "Today's version" option is this default. A replay also uses the default
  instructions, because the run record does not store the culture. It does bind
  the [parameter values](/concepts/agents/#parameters) the source run recorded;
  a `parameters` field in the replay request changes the names it gives and keeps
  the rest. A replay compiles the definition the catalog runs for the agent's name: the stored
  one, or the one a custom [`IAgentDefinitionSource`](/guides/write-your-own-agent-source/)
  returns when that source outranks the store. An agent registered in code, or one that a custom
  `IAgentSource` builds, has no definition Tracon can compile again; it replays only in
  `LiveTools` mode, with no override. A workflow run is not replayed — it continues from its checkpoints
- `POST /api/runs/{runId}/judge` — score a run with the registered judges, skipping
  the sampling decision, for calibration

See [Reliable runs](/guides/reliability/) for idempotency, cancellation,
reconciliation, replay constraints, and failure handling.

## Continuing an interrupted run

Replay is something you ask for, on a run you choose, sessionless. Continuation is
automatic: when reconciliation closes a run a process never finished, a session-bound
run can be picked up again in that same session, as a new run whose
`continuedFromRunId` points back at the interrupted one. The run tree shows the link,
so an operator sees "this run continued that one" rather than two unrelated rows.
A continued turn compiles the same definition a replay does, so an agent whose definition a custom
[`IAgentDefinitionSource`](/guides/write-your-own-agent-source/) returns can be continued; an agent
registered in code cannot. Continuation is off by default and does not run every tool call again — see
[Continue an interrupted run automatically](/guides/reliability/#continue-an-interrupted-run-automatically)
for what gets replayed, what runs live, and which tools it refuses to continue.

A workflow run is continued by a different owner: the job that started it resumes
it from its latest checkpoint when it is leased again, if `ResumeInterruptedRuns` is
on (see [Resume an interrupted run automatically](/concepts/workflows/#resume-an-interrupted-run-automatically)).
The new run carries the same `continuedFromRunId` link. So does the run an operator starts with
`POST /api/workflows/runs/{runId}/resume`: it names the run it resumes. A run that answers a person's
request does not carry it; the answer names the run that waited in its own history. All of them
start their budget from what the runs before them spent (see
[the ceiling is the logical run's](/guides/reliability/#the-ceiling-of-a-workflow-is-the-logical-run)).

The link points back. To walk a chain forward, ask for the runs that continue a run,
then for those of the newest one returned:

```bash
curl "http://localhost:5081/tracon/api/runs?continuedFromRunId=01a1340e-ad31-75e4-b64b-e3d0a26ab0a1"
```

## Read next

- [Starting runs and who they belong to](/concepts/starting-runs/) — attribution, authorization, and the ways a run starts.
- [Sessions and conversations](/concepts/sessions/) — retain conversation state and understand session lifetime.
- [Evaluation and experiments](/concepts/evaluation/) — compare agent versions using cases, judges, and experiments.
