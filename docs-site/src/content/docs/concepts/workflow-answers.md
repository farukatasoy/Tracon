---
title: Answering a workflow
description: How an answer to a waiting workflow is audited and recorded, how a one-answer workflow treats a repeat, and how to answer a waiting tool call.
sidebar:
  order: 6
---

What happens when a person answers a workflow that waits for input, and what happens when
the same request gets a second answer? This page covers the two response modes, the audit
entry and the record every answer leaves, the cases where an answer can be given again, how
an administrator releases a locked answer, and the answer to an agent's tool call that waits
for approval.
How a workflow asks, and how an answer resumes it, is in
[Asking a human](/concepts/workflows/#asking-a-human).

## One answer per request

By default every answer opens a new run, so a second answer to the same request opens a
second branch — a double click or a retried call runs the steps after the request twice.
A workflow that must take one decision per request sets its **response mode** to
`SingleAnswer`: `responseMode` on `PUT /api/workflows/{name}`, the *One answer per
request* switch in the console's editor, or, for a workflow defined in code, the
`AddWorkflow` overload that takes `WorkflowRegistrationOptions`:

```csharp
builder.AddWorkflow(
    "publish-approval",
    services => BuildPublishApproval(services),
    options => options.ResponseMode = WorkflowResponseMode.SingleAnswer);
```

`WorkflowRegistrationOptions.Description` carries the catalog description and
`ResponseMode` the mode. A call that passes a literal `null` as the
third argument does not compile, because it fits both the description overload and this
one; leave the argument out instead.

A waiting run is answered under the mode of the definition version it recorded, so
changing the mode while a person decides does not change how that run is answered.
A request that already took an answer keeps it: when a run is resumed (or an answer
names a version) and the version it runs opens a branch for every answer, a second
answer to a request that was answered under `SingleAnswer` is still refused with `409`.

| The answer | `SingleAnswer` does |
|---|---|
| The first one | Starts the run, as in the default mode |
| The same answer again | Follows the run the first one started: the same SSE frames, read from the stored run, or the same `202` with `Prefer: respond-async`. No second run starts. A run whose [parameter value was blocked](/concepts/workflow-parameters/) ends with the same `error` frame on both streams |
| A different answer | `409 Conflict`; the body names neither the run nor the other answer |
| The same answer after its run stopped before it took the answer | Starts the work again in a new run; a tool approval only when its queued job ended before any worker took it |
| The same answer after its run was [erased](#when-the-answers-run-was-erased) | Starts it again only when nothing shows that the workflow received the answer; otherwise `409` |

A [resume](/concepts/workflows/#checkpoints) of a waiting run publishes the request again in a
new run. That run takes over the checkpoint it was resumed from, so it can be answered like the
first one, also after the first one was cancelled. Both runs hold the same request, so
`SingleAnswer` takes one answer for the two. An answer to a run that has no checkpoint is refused
with `400` before anything is recorded.

Two answers are the same when their `approved`, `text` and `data` are the same; the
checkpoint and the definition version they name do not count. "Stopped before it took the
answer" means the run failed or was cancelled before the workflow received the answer, or
after it with no checkpoint written, so nothing could resume from it. A queued answer whose
job is still waiting or running is followed, because the job's recovery owns that work. A
queued answer whose job was never written — the process stopped after the answer was
recorded and before the job was queued — is finished by a repeat of the same answer: the
repeat writes the job and follows the run, and two repeats at the same time write it once.
A queued answer whose job has ended while its run is still `Queued` (a close that failed)
is stopped too: the repeat closes that run as `Failed` and starts the work again.

The record that the workflow received an answer is best-effort. When it could not be written,
or when no run of the answer has a checkpoint left, the same answer starts the work again, so
it can be applied a second time.

A repeated answer or a release never starts a tool approval a second time. It is started again
only when it was queued and its job ended before any worker took it, as when you cancel it in
the queue; a streamed approval never is. Otherwise the same answer follows the stopped run.
It is `409` when the run was erased, when a queued approval's job is missing (the job is then
not written), and for a queued repeat of a stopped run that has no job. The request stays
closed: cancel the waiting run with `POST /api/runs/{runId}/cancel` and start the workflow
again. One case unlocks itself: when the job of a queued approval cannot be written and reads
back as missing, the answer is given up at once, so you can give it again. This is not about recovery: an interrupted run that
[recovery](/concepts/workflows/#resume-an-interrupted-run-automatically) continues runs its
step in progress again, the tool call included.

The run an answer starts has its row opened before the answer is recorded, so a recorded
answer always names a run that exists. Two answers that arrive in the same moment can
therefore both open a run before one of them claims the request. The other one closes its
own run as `Canceled` with the error type `request_already_answered` and no events. No
webhook, metric or run event sink fires for it, but it is still a run: `GET /api/runs`
lists it and `RunStatistics.CanceledRuns` counts it, so it is part of the error rate's
denominator.

### When the answer's run was erased

A [data subject erasure](/concepts/data-subject-rights/) can remove the run an answer started while the
run that waits stays. The same answer then starts the work again only when all four hold:

- the answer is not a tool approval;
- the answer's record is still `Accepted`: no run reported that the workflow received it,
  neither the answer's run nor a run that continued it after an interruption;
- no queued job of the erased run is pending or running;
- no run continues the erased run.

Otherwise the answer is `409`: it may have reached the workflow, and starting it again could
apply it twice. An administrator can [release it](#releasing-a-locked-answer), unless it is a
tool approval.

:::caution[A crash in the middle of a streamed answer locks the request]
When a process stops while a streamed `SingleAnswer` run is going, that run stays
`Running`, and a repeat of the answer follows it forever. Only run reconciliation
(`Tracon:RunReconciliation:Enabled`, off by default) closes it: reconciliation closes a
`Running` run whose heartbeat stopped, and it reads no `Queued` run. Turn it on where a
one-answer request must stay answerable after a crash.
:::

## Releasing a locked answer

An answer can keep its request closed after its work is over: its run failed after the
workflow received the answer and wrote a checkpoint, or its run was erased. The same answer
only follows that run or is `409`, and a different answer is `409`. An administrator releases
it. A tool approval is released only when its queued job ended before any worker took it:

```bash
curl -X POST "$TRACON/api/workflows/runs/$RUN/responses/$RESPONSE_RUN/abandon" \
  -H "Content-Type: application/json" \
  -d '{"reason": "the payment service was down"}'
```

`$RUN` is the run that was answered and `$RESPONSE_RUN` the `responseRunId` of the answer,
both listed by `GET /api/workflows/runs/{runId}/responses`. `$RUN` can also be another run of
the same session that holds the same request, because a resume publishes it again. The call
needs the `Admin` role and, for an API key, the `RunsWrite` scope. `reason` is optional, at most 256 characters, and is
kept in the audit entry. The console offers the same action on the waiting run's request card
as **Release answer**.

The answer is recorded as `Abandoned`, the request is listed as unanswered again, and it
takes any new answer. The new answer starts from the waiting run's checkpoint, so **side
effects the stopped run already had are not undone and can happen again**. The release is
written to the audit trail as `workflow.response.abandoned` before anything changes; when the
entry cannot be written, nothing changes and the call is `500`. The entry records a release that
passed its checks: a call that loses the answer to another one at the same moment keeps its entry
and gets `409`.

The release is refused with `409` when:

- the answer's run, or any run that continues it, is running, queued, waiting for another
  request or `Completed`, or a queued job is still working on it;
- no run can take a new answer to the request, so releasing the answer would reopen nothing. A
  run takes one when it waits for input, has a checkpoint of its own and the request has not
  expired;
- the answer is already `Abandoned`;
- the workflow opens a branch for every answer, so there is nothing to release;
- the answer approved or refused a tool call and nothing shows that it did not run: only a
  queued answer whose job ended before any worker took it can be released. Releasing another would let the
  same call be approved, and run, a second time. Cancel the waiting run instead.

A run of another tenant, an answer that the run does not hold, and a denial by a registered
`IRunAuthorizationHandler` are `404`. The handler is asked for `RunAccess.Cancel` with `$RUN`.

## A tool that asks for approval

An agent in a workflow can call a tool that
[needs approval](/concepts/governance/#approvals). Where the pattern hosts the agent — a
stored `Sequential`, `Concurrent`, `Handoff`, `GroupChat` or `Magentic` workflow that lists `agentNames`,
and a code graph that binds the agent with `GetWorkflowAgent` — the workflow stops instead of
failing. The step's run
closes `AwaitingApproval`, the workflow run closes `AwaitingInput`, and the request has the
form `ToolApproval`. Its `prompt` names the tool and adds what your
[approval presenter](/concepts/governance/#approvals) says about the call; the arguments
are not copied into it.

```mermaid
flowchart LR
    accTitle: A tool approval inside a workflow
    accDescr: An agent in a workflow calls a tool that needs approval. The workflow closes as awaiting input with a ToolApproval request. The answer is audited, optionally saved as a rule, and the workflow continues on a new run that runs the tool once or hands the agent the refusal.
    CALL["agent calls a tool<br/>that needs approval"] --> WAIT["workflow closes AwaitingInput<br/>request form: ToolApproval"]
    WAIT --> ANS["POST .../respond<br/>approved, text, remember"]
    ANS --> AUD["approval.decision audited<br/>rule saved when remembered"]
    AUD --> NEW["a NEW run continues<br/>the tool runs once, or the agent reads the refusal"]
```

Answer it on the same endpoint as any other request:

```bash
curl -X POST "$TRACON/api/workflows/runs/$RUN/respond" \
  -H "Content-Type: application/json" \
  -d '{"requestId": "'"$REQUEST"'", "approved": true, "text": "checked with the customer", "remember": true}'
```

| Field | Meaning |
|---|---|
| `approved` | Required. `true` runs the tool; `false` refuses it, and the agent reads the refusal |
| `text` | Optional reason. The agent reads it |
| `remember` | Optional. With `approved: true`, also saves a rule: this agent is not asked again for this tool |

A tool approval is answered **once**, whatever the workflow's response mode: in the default mode
every other answer opens a new run, but a second "approve" would run the tool a second time. The
same decision again follows the run the first one started, and a different one is `409`.

The answer carries a decision and nothing else. It cannot name a tool call, because the
call comes from the request the workflow recorded: a `data` value is refused with `400`, and
so is `remember` together with `approved: false`, or on a request of any other form. The
request's record keeps the tool's name, the agent's name and a SHA-256 of the arguments, never
the arguments; the hash lets a remembered rule bind to the exact call. The
decision is written to the audit trail as `approval.decision` before the workflow
continues, and an entry that cannot be written refuses the answer and leaves the
workflow waiting. A rule saved with `remember` is the same rule the run-request path saves,
for the agent that asked and the tool; a request that cannot name its agent (an agent
Tracon did not wrap) cannot be remembered.

The tool runs once, in the new run the answer opens, and it runs in whatever process takes
the answer: the call is in the checkpoint, so a restart in between loses nothing. A run that
[recovery](/concepts/workflows/#resume-an-interrupted-run-automatically) continues after an
interruption runs its step again, the call included. With
`Concurrent`, two agents can ask at once: each approval is a request of its own, answered on
its own, and the run that carries the first answer waits on the second. A request nobody
answers runs out like any other ([Workflow requests and time
limits](/concepts/workflow-requests/#giving-a-request-a-time-limit)); the step that waited
closes `Failed` with the workflow.

An agent that a step's agent calls as a sub-agent still cannot ask: its approval is a tool
result the step's model reads, as in [Agents calling
agents](/concepts/agents/#agents-calling-agents).

## What every answer leaves behind, in either mode

An answer that starts a run is written in three steps, in this order: the audit entry,
the row of the run it starts, and the record. A store that fails at any step refuses the
answer with `500`, and the run does not start.

- **An audit entry, written first.** Every answer that starts a run is written as
  `workflow.respond` before its run row opens. When the entry cannot be written, the answer is
  refused with `500` and nothing runs — see [What is guaranteed to be
  written](/concepts/governance/#what-is-guaranteed-to-be-written). The entry carries the
  source run, the request id, the run the answer started and a SHA-256 of the answer, never
  the answer. The hash tells two answers apart; it does not hide one. An answer with few
  possible values, such as `approved: true`, can be found by hashing each candidate.
- **A record.** `GET /api/workflows/runs/{runId}/responses` lists the answers given to a
  run's requests: who answered, when, the run each answer started and its state —
  `Accepted`, `Delivered` once the workflow received it, `Abandoned` once it was replaced or
  released. A record
  that cannot be written refuses the answer with `500`, and the run opened for it is closed
  `Failed` with the error type `answer_not_recorded`. Records live in the
  `workflow_responses` table and are removed only with their source run, by a data subject
  erasure. No retention target deletes runs, so the table grows with the run history.
- **A back-link.** The run an answer starts records `workflow.response-applied` as its
  second event, right after `run.started`, naming the run it answered and the request id,
  even with `RecordToolPayloads` off.

## An answer from your own code

`IWorkflowRunQueue.EnqueueRespondAsync` queues an answer the way `respond` with
`Prefer: respond-async` does, and both make the same decisions: the claim of a
single-answer request, the audit entry before the run, the record that names the run, the
refusal of a repeat that differs. A repeat of the same answer returns the run the first one
started and queues nothing.

`NewRunId` lets you choose the answer's run id, for a retry that must not answer twice. The
record of the answer that names the id owns it, and every call under the id is judged by that
record, whether it races the first try or comes later: the same answer to the same request gets
the run back and writes nothing, and anything else (a different answer, the same answer with
another `Remember`, or an answer to another request or another waiting run) is refused with a
conflict and closes no run. A repeat is judged before the waiting run is checked, so the same
answer still gets its run after that run was cancelled or its request expired. If the first
call stopped after it recorded the answer and before it queued the job, the same answer under
the same id queues the missing job. A run's or a resume's id is not an answer's. If the record
store cannot be read, the call fails with the store's error and writes nothing; retry it.

```csharp
var queue = provider.GetRequiredService<IWorkflowRunQueue>();
var admission = provider.GetRequiredService<RunAdmission>();
var waitingRunId = Guid.NewGuid();
var requestId = "5082c7814c0245e884c7c70460b1ab7f";

// Ask about the run that waits, as the respond endpoint does: the handler judges "may this user continue this run".
var decision = await admission.CheckContinuationAsync(waitingRunId);

if (decision.IsAllowed)
{
    var answered = await queue.EnqueueRespondAsync(
        new WorkflowEnqueueRespondRequest
        {
            RunId = waitingRunId,        // the run that waits; it keeps waiting
            RequestId = requestId,
            Approved = true,
        });
}
```

The audit entry names the actor `IAuditActorResolver` reports. Code that runs outside a request
has no actor, so the entry is written as the system, and the record's `respondedBy` is empty.
The service asks no authorization and no session ownership question: ask `RunAdmission.CheckContinuationAsync`
first, as above, so your handler sees the run that waits (see
[a run queued from code](/concepts/workflows/#queue-a-run-from-your-own-code)). A refusal
(`TraconWorkflowQueueException`) comes before the audit entry, so a refused answer leaves
nothing behind.

### Which labels and user the answer's run gets

The run an answer starts (and the run `EnqueueResumeAsync` starts) is a root run of its own:
its `parentRunId` is `null`, and it is linked to the run it continues, not nested under it.

| Field | The caller's attribution (`IRunAttributionContext`) has it | It does not |
|---|---|---|
| `labels` | the caller's labels | the labels of the run that waits |
| `userId` | the caller's user | empty: the user is never taken from the run that waits |

The two label sets are not merged. A host that maps runs to its own record by label finds the
answer's run under the same record when it names no labels of its own; the user is the person
who answered, so a background service that answers leaves it empty.

### The run that waits keeps waiting

An answer never rewrites the run that asked, in either response mode. That run stays
`AwaitingInput` until a request's time limit closes it or until it is cancelled; a workflow with no
time limit keeps it waiting. To follow
the work, read the run the call returned, or the newest run under the chain's label
(`IRunStore.ListLatestByLabelAsync`, see [the newest run of each label
value](/concepts/finding-runs/#the-newest-run-of-each-label-value)); the request itself says whether it
was answered.

## Read next

- [Workflows](/concepts/workflows/#asking-a-human) — how a workflow asks and how an answer resumes it.
- [Governance](/concepts/governance/#what-is-guaranteed-to-be-written) — the other operations that refuse to proceed without their audit entry.
- [Runs and recording](/concepts/runs/) — reading the run an answer started and its events.
