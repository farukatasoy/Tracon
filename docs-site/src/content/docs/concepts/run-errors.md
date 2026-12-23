---
title: Run errors
description: How a failed run carries an error class, a fingerprint and a safe message, and what truncated and filtered output mean.
sidebar:
  order: 3
---

A failed run keeps what went wrong as data you can group and count, not only as a sentence. This page is
the part of [Runs and recording](/concepts/runs/) that explains the error class, the fingerprint, the text
that is safe to show and the two cases where an answer ends early without a failure.

```mermaid
flowchart LR
    accTitle: How a failure becomes a classified run error
    accDescr: A failure on a run is classified into an error class and a clustering fingerprint, its message is made safe to store, and the full detail goes to the server log under the same correlation id.
    FAIL["A run fails"] --> CLS["Classifier<br/>built in, or your own"]
    CLS --> ROW["Run record<br/>error type, class, fingerprint"]
    FAIL --> MSG["Message made safe<br/>fixed sentence and ref for a foreign exception"]
    MSG --> ROW
    FAIL --> LOG["Server log<br/>full detail, same ref"]
    ROW --> STATS["GET /api/stats<br/>counts by class"]
```

## Errors are classified

A failed run carries an error class, not just a message: a provider outage, a content
filter, a blocked guard decision, a quota, a timeout, a rejected structured response, a
structured response cut off at the output limit (`OutputTruncated`, see
[Truncated output](#truncated-output)), a
harness loop that ran out of iterations unsatisfied (`LoopUnsatisfied`, see
[failing the run](/concepts/agent-loops/#fail-the-run-when-the-loop-is-not-satisfied)), a
provider the tenant's rules refused before any call (`TenantProviderRefused`, error type
`tenant_provider_refused`: its egress policy does not allow the provider, or it has its
own credential for a provider that cannot use one), a response that asked for input
Tracon cannot answer (`InputRequestUnsupported`, see
[Input requests Tracon cannot answer](#input-requests-tracon-cannot-answer)), a content guard
that could not inspect the content (`ContentGuardFailed`, see
[A content guard that cannot inspect](#a-content-guard-that-cannot-inspect)). A file of
the turn that the model's API cannot send fails with error type `attachment_unsupported`
and class `Unknown`, since it is the caller's input (see
[what the OpenAI providers send](/guides/multimodal/#what-the-openai-providers-send)).
The workflow node retry and the job queue do not repeat it. A provider that answered `429` is
`RateLimited`, also when the provider SDK's failure was masked as `upstream_error`.
Two of them are deliberately distinct — `ContentFiltered` means the *provider's*
filter cut the response, while `ContentBlocked` means *your* guard refused it. The
operator response differs: one is a provider setting, the other is your policy.

`GET /api/stats` aggregates the classes of the failed runs, so a rise in one bucket is
visible before anyone reports it. `GET /api/runs?status=Failed&errorClass=ProviderError` lists
the runs behind one number; the list also includes eval runs, which the statistics leave out.
A failed run that carries no class counts as `Unknown`. The console's
[dashboard](/ui/#dashboard) links each class to that list.

A workflow run is classified the same way. Its `error.type` is the same stable
identity the failing step's own run records — `loop_unsatisfied`,
`child_run_timeout`, `run_budget_exceeded`, `tenant_quota_exceeded` — not the exception's .NET type name,
and its class is the step's class.

Both the class and the clustering fingerprint come from a classifier you can
replace or compose with your own rules — see
[Write your own error classifier](/guides/write-your-own-error-classifier/).

### Decide a retry from the failure, not from its text

A model call that fails throws `ProviderInvocationException`, a `TraconException` with
error type `upstream_error`. The built-in ElevenLabs speech client and the image generators throw the
same type. A speech call through OpenAI or Gemini throws a plain `TraconException`, so catch that
too where you call a transcriber or a synthesizer yourself. Four properties answer what a job or a pipeline
step asks: `Provider`, `StatusCode` (the HTTP status the provider answered with, `null` when the
failure carried none), `IsTransient` and `ProviderErrorCode`. A failure with no status is one of
three things: the provider answered nothing, it answered with a body the client could not read, or
the request was never sent. `IsTransient` tells the last from the other two.

`ProviderErrorCode` is the machine-readable code the provider put in its answer, and `null` when it
put none: a short token such as `insufficient_quota` or `content_policy_violation` (letters, digits,
`_`, `.` and `-`, at most 64 characters), never the provider's sentence. It tells a spent quota from a
rate limit when both are a `429`. It is read from the OpenAI and Azure OpenAI client library's
message, from the body the OpenAI image generator and the speech client read, from the status name
Gemini puts in its error body (`UNAVAILABLE`, `RESOURCE_EXHAUSTED`), and from nowhere else:
a provider that reports its code another way leaves it `null`. The vocabulary is each provider's own.

```csharp
async Task<bool> TryRunAsync(AIAgent agent, string message, CancellationToken cancellationToken)
{
    try
    {
        await agent.RunAsync(message, cancellationToken: cancellationToken);

        return true;
    }
    catch (ProviderInvocationException failure) when (failure.IsTransient)
    {
        // No answer, timeout, 429, 5xx or an unreadable answer: a later try can succeed. The caller schedules one.
        return false;
    }
    catch (ProviderInvocationException failure)
    {
        // 400, 401, 403, 404 and every other 4xx: the same call gets the same answer. Fail it.
        throw new InvalidOperationException($"The {failure.Provider} call was refused with {failure.StatusCode}.", failure);
    }
}
```

`IsTransient` is the decision the model fallback chain makes to move a call to the next
provider, so your retry and Tracon's do not disagree about which failure is worth another
try. No answer from the provider (a refused connection, a timeout), a `429`, a `5xx` and an
answer the client could not read (a `200` with an empty body, a body cut short or a page
that is not JSON, which a gateway or a dropped connection produces) are transient. Every
other `4xx` is not, and neither is a failure that happened before a request was sent. A
`401` or `403` is not transient: a key the provider refuses stays refused until it is
replaced.

A server can answer `200` and fail afterwards. OpenAI, Azure OpenAI and compatible servers then put the error inside
the answer: an `error` event of a stream, or an `error` object in a buffered body. Tracon treats it as a failed call.
An error that names a status or a known kind (`invalid_request_error`, `rate_limit_exceeded`) is judged by that
status; any other one, and a stream that ends with neither a finish reason nor `[DONE]`, is an answer the client
could not read, so it is transient. What the model wrote before the error has already reached the caller of a streamed
run, and the run ends `Failed`.

One stream shape is not recognized as an unreadable answer: a Google stream that ends inside a segment raises an error
with no line number.

Two differences from the chain are worth knowing. The chain asks a registered
`IProviderRetryClassifier` first; `IsTransient` does not. And a streamed call that already
delivered an update never moves to the next provider, though `IsTransient` can be `true`
for the failure that ended it.

`Message` is a fixed sentence with the provider, the fault type and the status; it does
not carry the provider's own words. `InnerException` and `ToString()` do, with the key of
the call replaced, so treat them as you would the raw exception: log material. The full
failure also goes to the server log under the same correlation id.

### Read why a provider refused a call

By default the failed run's `error.message` says that a provider rejected the call and with which status, and not why.
Set `Tracon:Observability:RecordProviderErrorText` to `true` and the message ends with the provider's sentence:

```text
The model provider request failed. Provider: 'google', fault: 'HttpRequestException' (HTTP 400). Provider said: "Thinking level minimal is not supported by this model."
```

The text is added only to this sentence, so only a run error of type `upstream_error` carries it.
`ProviderInvocationException.ProviderErrorText` holds the same text for code that catches the failure (`null` while the
setting is off). The text is cut to 200 characters, on one line, with the key of the call replaced, and it is read from the
failure of the model call and the image call, so it is as short and as plain as the provider made it. It is read only from a
`4xx` answer of the provider: a refused connection, a name that did not resolve and a timeout add none, a `5xx` adds none
because a gateway or a proxy writes it and names what it could not reach, and neither does a `401`, `403` or `407`, whose
sentence can quote part of a key. The class and the fingerprint of the built-in classifier are computed
without it: `GET /api/stats` still counts one fault as one cluster. A classifier you register gets the whole message (see
[the text of a provider in the message](/guides/write-your-own-error-classifier/#the-text-of-a-provider-in-the-message)).

The text is in every place the run record is: the run row (the runs API and the run page), the run's events (`RunFailed`), the
workflow event stream, the status of an MCP task built from the run record, the `run.failed` webhook, exports, and the status description of the run
span. The error message of a job, the error of a batch item, a webhook delivery's error, the error frame of an agent stream and
the HTTP problem response never carry it. Only the key of the call is replaced; a provider that quotes more of its request puts
it in the record. See [Provider error text in the run record](/guides/provider-error-text/#provider-error-text-in-the-run-record)
for the list and for when to turn it on.

A run that the circuit breaker stopped throws `TraconProviderUnavailableException`
instead. Its `RetryAfter` says when a try can reach the provider again.

### Truncated output

A model that reaches its output token limit stops in the middle of its answer and
reports a `length` finish reason. Tracon reads that reason for every provider and
treats the two kinds of answer differently:

| The agent asks for | Outcome |
|---|---|
| A structured response (`Json` or `JsonSchema`) | The run fails with error type `output_truncated`, class `OutputTruncated`. A cut-off JSON document cannot be parsed. No repair turn runs, because it would hit the same limit; the `StructuredResponseRejected` event carries `repairSkippedTruncated: true` when a repair attempt was left |
| Plain text | The run completes with the partial answer and writes a `Custom` run event of type `tracon.output.truncated`. Its payload names the provider, the limit when the binding set one, and the `cause` — never the answer text |

Only the turn that ends the run decides. A tool call the model was still writing when
it hit the limit is an intermediate turn: the tool loop runs it and asks the model
again. The tokens of a failed truncated call still count in the run's usage, cost and
quota.

A client streaming the run learns about a cut-off plain-text answer before the stream
ends: the `tracon.output.truncated` event arrives as a `custom` frame right before
`done`, with the same data the run's events carry. Each recorded event is one frame, so
a harness loop whose iterations were cut sends more than one, and a tool turn cut in
the middle of the run sends none. A cut-off structured answer ends the stream with an
`error` frame instead. No event, and no frame, is written while run recording is off
(`Tracon:RunRecording:Enabled`).

The `update` frames also carry a `finishReason` field. It is the model's raw reason
for each model call — `tool_calls` on a tool turn, possibly reported more than once in
a loop — passed through from Microsoft Agent Framework, not a Tracon guarantee. Read
the `custom` frame to decide whether the answer is complete.

The fix is a higher `ModelBinding.MaxOutputTokens`. When the binding leaves it empty,
`POST /api/agents/validate` warns with `output_truncation_risk` if the provider's
default is below the catalog's `MaxOutputTokens` for the model.

A model can also stop because the conversation and its answer filled the model's
**context window**. A provider reports that with
`TraconFinishReasons.ContextWindowExceeded` (Anthropic's
`model_context_window_exceeded`), and the outcome is the same as above, with one
difference: the error message and the event's `cause` (`context_window` instead of
`output_limit`) name the window. A higher output limit does not help there; a shorter
conversation (context compaction) or a model with a larger window does.

A job does not run a cut-off structured answer again: the next attempt sends the same
limit (see [Delivery and failure behavior](/guides/background-work/#delivery-and-failure-behavior)).

An online-evaluation judge asks for a structured answer too. When its answer is cut
off, the judge fails with `judge_failed` and the job does not retry it: the next
attempt would send the same limit. Raise the `MaxOutputTokens` of the judge's own
binding.

### Filtered output

A provider's content filter can stop a model in the middle of an answer: Anthropic
reports a `refusal`, Gemini a safety block. Tracon reads every provider's report as
one finish reason, and the outcome depends on what the model had written in the turn that ended the run:

| The final turn had written | Outcome |
|---|---|
| Nothing | The run fails with error type `content_filtered`, class `ContentFiltered`. Nothing is left to keep. A tool call, or text, from an earlier turn of the tool loop does not count: a filter that leaves the final turn empty fails the run even after tool calls |
| Text | The run completes with the partial answer and writes a `Custom` run event of type `tracon.output.filtered`. Its payload names the provider — never the answer text. The provider's own word for the filter is not in it |

A structured response (`Json` or `JsonSchema`) a filter stopped after it wrote text
gets the event too. The structured-response validator, when it is on, still decides
whether that document is usable. As with truncation, only the turn that ends the run
decides, and the event keeps its payload when `RecordToolPayloads` is off.

A client streaming the run receives the event as a `custom` frame right before `done`,
the way it receives `tracon.output.truncated`, with the same data the run's events
carry. No event, and no frame, is written while run recording is off
(`Tracon:RunRecording:Enabled`). On `/v1/responses` the same answer is `incomplete`
with the reason `content_filter` (see [OpenAI-compatible API](/guides/openai-api/)).

### A cut or filtered step of a workflow

An agent step of a workflow is a run of its own, and that run writes the event above. The run of the workflow says it too,
so a client that follows only the workflow learns that the answer of a step is incomplete. It writes a `Custom` run event
of type `tracon.workflow.step-incomplete` with this payload:

```json
{ "executorId": "review", "reason": "output_limit" }
```

| `reason` | What happened to the answer of the step |
|---|---|
| `output_limit` | The model stopped at its output token limit |
| `context_window` | The model's context window was full |
| `content_filter` | The provider's content filter stopped the model after it wrote text |

- **The workflow does not fail.** Its output can still be complete, because a later step can rewrite what the cut step said.
- **A step that fails writes no such event.** A cut structured response, or a filtered answer with nothing in it, fails the
  run of the step and the workflow with it.
- **One event for each step answer that ended that way.** The last reason of the answer counts, so an earlier turn of the
  step's tool loop does not. A step that runs again (a loop in the graph, a turn of a group chat) is a new step answer.
- **`executorId` names the step** as the workflow's other events do. For an agent node of a `Sequential` node list and for a
  `GetWorkflowAgentStep` step it is the node's name. For the agent of a pattern it is the framework's executor id, which
  carries a generated suffix, so do not compare it with the agent name for equality.
- **It carries no answer text.** It is written with `RecordToolPayloads` and `RecordMessageDeltas` off.

The workflow's stream sends it as an `event` frame, like every recorded event. Two cases are not covered. The manager of a
`Magentic` workflow is not a step, so its cut final answer is reported in the manager's own run only. And a workflow run
that is cancelled, or stopped by its time limit, before the super step of a step ends may not write the event of that step.

### A content guard that cannot inspect

A [content guard](/concepts/governance/#content-guards) fails closed. When its service answers
with an error, does not answer in time or returns something it cannot read, or when the guard's
own code throws, the content goes no further and the run fails:

- The error type is `content_guard_failed` and the class is `ContentGuardFailed`. Code that
  calls the agent catches `TraconContentGuardException`; `GuardName` names the guard.
- It is neither a provider failure nor a block. No fallback link is tried, because every link
  asks the same guard, and the circuit breaker does not count it.
- A non-streaming run answers `503` with `errorType` `content_guard_failed`. The `/v1` endpoints
  answer `503` with that `error.type`, and a stream ends with an `error` frame of that type.
- The job queue and a workflow node retry treat it as transient and try again. A workflow node
  still does not repeat a permanent `4xx` from the guard's service, such as a `401`.
- The guard's own cancellation, a timeout of its HTTP client for example, is this failure too.
  Only the caller's cancellation ends the run `Canceled`.

The message names the guard. It adds the text of what the guard threw only when that is a
`TraconException`, as the [Azure AI Content Safety guard](/guides/azure-content-safety/) throws:
any other exception can quote the content it was reading, so its text stays out of the run
record, the response, the run's span and the log. `InnerException` is a stand-in for it that
names its type and keeps its stack trace without any message, because an error tracker writes
the message of every inner exception. Code cannot test it for your own exception type. If you
need the text, write it to your own log inside the guard.

### Input requests Tracon cannot answer

Microsoft.Extensions.AI lets a chat client, an agent or a framework layer ask the caller for
input with a subclass of `InputRequestContent`. Tracon carries one of them to the caller and brings
the answer back: the tool approval request (`ToolApprovalRequestContent`). No other one has an
answer Tracon could send, so the run fails instead of ending `Completed` with an open question:

- The error type is `input_request_unsupported` and the class is `InputRequestUnsupported`. Code that
  calls the agent catches `TraconInputRequestException`, which carries the request identifier and the
  content's type name. The message names them, never what the request asks.
- The run's events hold one `tracon.content` event with `type: input_request`, `clrType` and
  `requestId`.
- A streaming caller receives the updates before the request, then the error. It never receives the
  request.
- A model client that Tracon builds (for an agent defined as data, or for a factory that declares its
  model) refuses the answer before the agent reads it, so the chat history keeps nothing of the turn and
  an agent loop starts no other turn. A request that your own wrapper adds above the model client fails
  the run too, but the history the agent already wrote for that turn stays.
- A tool that the same model answer calls, and that needs no approval, has already run when a
  non-streaming call fails. A streaming call stops before the tool runs.
- A workflow step fails and stops the workflow. A step on your own agent in a code workflow is read from
  the step's updates: a step the workflow has already started can still finish.
- A sub-agent's run fails, and its caller is told that the sub-agent could not complete and why, like any
  other failed sub-agent. The calling agent goes on, and its own run can end `Completed`.
- A queued run is not attempted again.
- When the same response also asks for a tool approval, the run fails: nothing is put in the approval
  inbox.

It is not a provider fault: the model fallback chain does not move to the next provider. The tokens the
refused answer used still count. The fix is to change or remove the chat client, the agent extension or
the framework feature that produces the request. One known producer is the AG-UI client: an
`AGUIChatClient` that uses a remote AG-UI agent as its model reports the remote agent's interrupt as an
`InterruptRequestContent`.

### The error message is safe to display, not safe to debug from

`error.message` is deliberately shallow. When the failure is Tracon's own —
a content filter, a blocked guard, a quota — the message is the same stable text
you'd write in a UI. When the failure comes from somewhere else (a provider SDK,
a webhook target, an MCP connection), the message is one fixed sentence and a
correlation id, `An internal error occurred. (ref: 7f3a9c21)`: a foreign exception's
own text can carry a request detail, an internal address, or a partial credential,
and its type name can name the database or the library behind the installation.
None of that belongs in a persisted field or an HTTP response. The run row still
records the exception's type name in `error.type`, for the operator, and the built-in
classifier clusters such failures by that type, so two different foreign failures do
not share one fingerprint. The full detail, matched to the same correlation id, goes to
your server's own log — that is where you debug a specific failure from, not from
the run record.

This applies everywhere a run, job, or webhook delivery can fail: the
`error`/`error_message` field on a run, job, or webhook delivery, the error
body of the HTTP, SSE, and MCP endpoints, and the `payload` of a workflow's
`ExecutorFailed` event all follow the same rule. One failure carries one
correlation id: the workflow's `ExecutorFailed` event and its run row name the
same log entry.

What a caller reads as the error's kind is a code, never a .NET type name. The `type` of
an agent or workflow stream's `error` frame and the `code` of an AG-UI `RUN_ERROR` are the
failure's stable error type (`content_blocked`, `upstream_error`, `run_budget_exceeded`)
when Tracon knows it, and `internal_error` (`TraconErrorTypes.InternalError`) for any
other exception. The `text` of a workflow's graph-level `ExecutorFailed` event carries
the same code. Branch on the code; read the `ref` in the message to find the log line.

One setting relaxes this for model providers, and it is off by default: with
[`RecordProviderErrorText`](#read-why-a-provider-refused-a-call) the run record of a provider's
`4xx` rejection also holds a bounded cut of the provider's sentence. Everything that is a view of the
run record then carries it: the run row, the run's events (`RunFailed`), the workflow event stream, the
status of an MCP task that is built from the run record, and the `run.failed` webhook. The rule above
holds without exception for the error of a job and of a batch item, the error of a webhook delivery, the
error frame of an agent stream, the HTTP problem response and the error of an MCP tool call that
answers at once.

A failure the queue itself produces — rather than a handler — carries a stable
code instead of prose. A job queued for a handler key nobody registered fails
with `tracon.job.unknown-handler-key`, and the key itself is written to the
log rather than to `errorMessage`, for the same reason a foreign exception's
text is: the key may have come from an untrusted source, and that field is read
back over HTTP. A job whose worker died and whose attempt limit is used up fails
with `tracon.job.attempts-exhausted`. A queued run whose turn finished but whose
session could not be saved fails with `tracon.job.session-save-failed`; the model
is not called again. One whose turn asked for approval but whose approval could not be
written fails with `tracon.job.approval-save-failed`, and its run closes `Failed`. Match
on the code, never on the sentence around it.

### A failed run still records what it spent

A run that fails, or is canceled, keeps the tokens the provider reported before it ended.
The run's `usage` and `cost`, and the tokens the tenant's quota counts, hold the total of
every model call the run made: the calls before the one that failed, a response a content
filter or the output limit turned into the error, and the usage of a stream that dropped after
it reported its usage. Before, such a run said it spent nothing although the provider had
billed the calls. A call that failed adds nothing, and a call is counted once however many layers
read its answer. When the provider reported no usage, `usage` is `null`, not `0`. See
[What a run carries](/concepts/runs/#what-a-run-carries) for how the cost is priced.

## Read next

- [Runs and recording](/concepts/runs/) — what gets written, and when.
- [Starting runs and who they belong to](/concepts/starting-runs/) — attribution, authorization, and the ways a run starts.
- [Governance](/concepts/governance/) — what is guaranteed to be written.
