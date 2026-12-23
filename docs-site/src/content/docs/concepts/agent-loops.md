---
title: Run an agent until the work is done
description: Re-invoke an agent until a declared stop criterion is met, with each iteration recorded, and a reviewer agent or your own criterion.
sidebar:
  order: 3
---

A single agent invocation answers once. `HarnessSettings.Loop` re-invokes the
agent until a declared stop criterion says the work is finished, and records
every iteration in the run:

```csharp
new AgentDefinition
{
    Name = "researcher",
    Model = new ModelBinding { Provider = "openai", Model = "…" },
    Harness = new HarnessSettings
    {
        Loop = new LoopSettings
        {
            Criteria = [new LoopCriterion { Kind = "completionMarker", Marker = "ALL DONE" }],
            MaxIterations = 5,
        },
    },
    // ...
};
```

The loop is off while `Loop` is null, which is the default.

```mermaid
flowchart TD
    accTitle: Loop of an agent that runs until the work is done
    accDescr: The agent answers, the run records the iteration, and the criteria decide. When they accept the answer the run returns it. When they ask for more and iterations are left the agent is invoked again. At the ceiling the run returns the last answer, or fails when OnExhausted is FailRun.
    A["agent answers"] --> R["LoopIterationCompleted recorded"]
    R --> C{"criteria accept?"}
    C -->|"yes"| D["run returns the answer"]
    C -->|"no, iterations left"| A
    C -->|"no, MaxIterations reached"| E{"OnExhausted"}
    E -->|"ReturnLastResponse"| L["run returns the last answer"]
    E -->|"FailRun"| F["run fails: loop_unsatisfied"]
```

A non-streaming run returns the **final iteration's answer**; its usage and cost
are the sum of every iteration. The native streaming run
(`POST /api/agents/{name}/run`) streams every iteration as it happens, and sends a
`loop.iteration-completed` frame after each iteration the loop evaluated — see
[Streaming](/http-api/#streaming) for how to find the answer. Every
other surface that hands the answer to a program, or speaks it, gets the
**final iteration only**: a workflow step and the step after it, the
OpenAI-compatible streams, the A2A stream and both voice surfaces. On those
surfaces a loop agent's answer arrives in one piece when the loop ends. Either
way each iteration is recorded on the run as a `LoopIterationCompleted` event.

**`MaxIterations` is not `MaximumIterationsPerRequest`.** The two bound
different loops. `MaximumIterationsPerRequest` bounds the harness's *inner*
tool-calling loop inside one invocation. `MaxIterations` bounds the *outer*
loop that invokes the agent again after a criterion says the work is not
finished.

Five criterion kinds are built in, and each one takes data only:

| Kind | What stops the loop | Fields it reads |
|---|---|---|
| `completionMarker` | The answer contains a marker text | `marker` (required) |
| `todoCompletion` | The todo list has no open item left | `modes` |
| `aiJudge` | A judge model decides the work is finished | `judgeCriteria` (required), `judgeInstructions` |
| `backgroundTaskCompletion` | No background task is still running | — |
| `agentReview` | Another agent of the catalog approves the draft | `reviewerAgent` (required), `reviewerAgentVersion` |

`modes` limits `todoCompletion` to the listed [agent modes](/guides/context-and-memory/#know-the-agent-modes):
in any other mode the criterion does not ask for another iteration. Leave it empty
to apply the criterion in every mode. The names are those of the definition's
`modes`, or `plan` and `execute` when it names none, and they are matched with exact
case. A save with another name, or with any name while
`disableAgentModeProvider` is on, is refused with `400` and the code
`loop_criterion_mode_unknown`. A definition that is already stored, or written in
code, still compiles and logs a warning.

Two kinds read something the agent must have. `todoCompletion` reads the todo list, so
it needs `disableTodoProvider` off. `backgroundTaskCompletion` reads the background
tasks, so it needs a [callable agent](/concepts/agents/#agents-calling-agents) that runs
in the background, not one the agent calls as a tool. Without it the criterion fails on
every iteration and the loop stops after the first answer. A save is refused with `400`
and the code `loop_criterion_unavailable`; a definition that is already stored, or
written in code, still compiles and logs a warning.

An [agent extension](/guides/any-maf-feature/) can set the modes of a definition
that names none, and can add a todo, mode or background provider of its own. A
definition that names an extension is therefore not refused for what the extension may
bring: `POST /api/agents/validate` reports a warning for a missing provider and for a
mode name other than `plan` and `execute` (for every name when
`disableAgentModeProvider` is on). The compiled agent logs a warning when it lacks the
provider, or a mode, that the criterion reads.

A criterion whose logic is code is registered in code and referenced by name,
the same boundary tools and eval checks live behind:

```csharp
// Microsoft Agent Framework marks the loop types for evaluation only, so
// naming one in your own code needs this suppression.
#pragma warning disable MAAI001
tracon.AddLoopEvaluator("hasCitations", new DelegateLoopEvaluator((context, ct) =>
    new ValueTask<LoopEvaluation>(
        context.LastResponse?.Text?.Contains("[1]", StringComparison.Ordinal) == true
            ? LoopEvaluation.Stop()
            : LoopEvaluation.Continue("Add a numbered citation for every claim."))));
#pragma warning restore MAAI001
```

A definition can then use `Kind = "hasCitations"`. A kind that is neither built
in nor registered is refused when the definition is saved, with `400`. It is
never ignored: a stop criterion that is silently dropped leaves a loop with no
stop criterion.

The overload with a last `description` argument sets the sentence the console
shows next to the kind. Every reader of `GET /api/loop-criteria` receives it, so
do not put a secret in it.

Four more rules are worth knowing before you turn the loop on:

- **Criteria are evaluated in order, and the first one that asks for another
  iteration wins.** The rest are not evaluated that iteration, so the loop stops
  only when every criterion is satisfied. Put the cheapest criterion first — an
  `aiJudge` placed after a `completionMarker` costs nothing on the iterations the
  marker already keeps going.
- **The iteration ceiling is never open.** An unset `MaxIterations` takes
  Tracon's own default of 10. A criterion that can never be satisfied then
  ends as a bounded run, not as an invoice.
- **`aiJudge` calls a model on every iteration it reaches.** It runs on the
  judge binding configured with `AddModelRunJudge(...)`, never on the agent's own
  model. Without that binding the definition does not compile. The judge reads
  each answer, so a tenant's egress policy applies to its provider; it keeps the
  setup-time key, not the tenant's own. Its tokens are part of the run's
  `usage`, cost and quota consumption, and they are priced at the judge model's
  own price — see [what a run carries](/concepts/runs/#what-a-run-carries).
- **By default the loop never fails the run.** A criterion that fails to
  evaluate stops the loop, the work already finished is returned, and the
  iteration event names the criterion. A loop that reaches its ceiling returns its
  last response too. The next section makes either case fail the run instead.

Each evaluated iteration writes a `LoopIterationCompleted` run event carrying
the iteration number, whether a criterion asked for another iteration, and which
one. The criterion's feedback text is not carried in the event. The event keeps its
payload when `RunRecording:RecordToolPayloads` is off: the payload holds counters, flags and
criterion kinds, never free text.

The event also says who decided. Its `criteria` list holds every criterion that was
evaluated that iteration, in order, each with its `kind` and its `decision`: `stop`,
`continue` or `failed`. The list ends at the first criterion that asks for another
iteration or fails, because the rest are not evaluated. An `aiJudge` entry names the
`judge` — the provider and model the judge call really used, which is the fallback
when the judge's own model failed over. An `agentReview` entry names the `reviewer`:
the agent, the version its run recorded, and the `runId` of the child run it executed
in. An entry of any other kind carries only `kind` and `decision`. The event text
names the reviewer too, for example `iteration 2 continued by 'agentReview' (reviewer
'draft-reviewer' v3)`. No judge reasoning, reviewer answer or draft is written.

The event marks an *evaluated* iteration, not a model turn. The turn that
reaches `MaxIterations` is never evaluated — there is nothing left to decide —
so a loop that ends at its ceiling writes one event fewer than it takes turns.
Its last event carries `ceilingReached`, which is how the run record tells "the
criterion was finally satisfied" apart from "we ran out of iterations".

The native streaming run mirrors each of these events as a `loop.iteration-completed`
frame, with the same data, between the last update of the iteration and the first of the
next. The answer is the iteration before the last frame when that frame has
`continued: false`. It is the iteration **after** the last frame when that frame has
`ceilingReached: true`, because the turn at the ceiling is not evaluated. An event the
run could not record sends no frame.

## Another agent as the reviewer

`agentReview` makes an agent of the catalog the stop criterion. The reviewer reads
the draft and either approves it or sends feedback back for the next iteration:

```csharp
Loop = new LoopSettings
{
    Criteria = [new LoopCriterion { Kind = "agentReview", ReviewerAgent = "draft-reviewer" }],
    MaxIterations = 4,
},
```

The criterion needs no code and the console builds it: pick the reviewer from the
list of agents. `ReviewerAgentVersion` pins a version of the reviewer, the way
`agentVersion` pins a workflow step; leave it empty to run the current one. An agent
defined in code keeps no versions, so a version for one is refused.

**The reviewer answers with a JSON object.** Its last message must be
`{"approved": true, "feedback": ""}` or `{"approved": false, "feedback": "..."}`.
`approved: true` stops the loop. `approved: false` continues it and sends `feedback`
to the agent as the next input; an empty `feedback` sends a fixed sentence instead.
An answer that is not that object — not JSON, no boolean `approved`, a `feedback`
that is not a string — is a **failure of the criterion**. It never counts as an
approval. The criterion cannot ask the model for this shape when it calls the
reviewer, because a response format is a protected option of a run. Give the
**reviewer agent** a JSON schema response format with a boolean `approved` and a
string `feedback`, and put the review rules in its instructions. Validation warns
(`loop_reviewer_verdict_unknown`) when the reviewer's current definition has no
such schema; it stays a warning, because the reviewer can change after the save.

**What the reviewer receives** is one text: the last user message the loop started
with, the iteration number, and the draft — the last assistant message of the
iteration, not the whole turn. Images and files do not go. The text carries no
instruction of its own; the reviewer's definition holds those. Feedback longer than
4,000 characters is cut, and the cut says so.

**The reviewer is a child run.** It appears under the run being evaluated, with the
tree's tenant check, depth limit, run and token budget, the tenant's quota, the wait
limit (`SubAgents.ChildDeadline`, or `Tracon:AgentGraph:ChildDeadline`) and the
refusal of a tool that waits for approval. Its tokens and cost are its own run's;
they count against the tree budget and the tenant's quota. A refused or failed call
is a failure of the criterion, and `OnCriterionError` decides what follows: by
default the loop stops and the last draft comes back. A reviewer is called on every
iteration the earlier criteria did not already keep going, so place it after the
cheap ones.

Two things are not checked before the loop runs. A reviewer deleted after the save
fails the criterion at run time. Two agents that review each other are not detected
when they are saved; the depth limit ends the chain and the call fails.

A criterion written in code can still do more: compute a check before the reviewer
reads the draft, keep state across rounds, or read a verdict of another shape.

## A criterion that needs your services

`LoopContext` carries no service provider. A criterion that needs one of your
services takes it from a factory:

```csharp
#pragma warning disable MAAI001
tracon.AddLoopEvaluator(
    "reviewed",
    services => new ReviewerCriterion(services.GetRequiredService<IAgentCatalog>()),
    description: "The reviewer agent approves the draft.");
#pragma warning restore MAAI001
```

The factory receives the application's root service provider. It runs once, on
the first compilation of an agent that names the kind, and its result serves
every agent, run and tenant from then on:

- **It does not run at startup.** At startup the agent catalog is still being
  built, so a factory that asks for `IAgentCatalog` could not get it. A
  duplicate kind or a kind that shadows a built-in one is still refused before
  any factory runs.
- **A factory that throws is not cached.** The compilation fails with
  `TraconCompilationException`, which names the kind and the exception type; a
  save returns `400`. The exception's own message goes to the host log only. The
  next compilation calls the factory again.
- **Take singletons only.** The provider is the root one: a scoped service would
  outlive its scope.
- **Read the tenant when you evaluate, not in the factory.** The factory runs
  for whichever tenant compiles the agent first. Read
  `ITenantContext.TenantId` inside `EvaluateAsync`; it is the tenant of the run
  being evaluated, also inside a workflow step.

**A reviewer agent as the criterion.** The `AddLoopEvaluator` factory overload's
XML example shows a criterion that does what `aiJudge` cannot: it computes a
check in code before the reviewer reads the draft, asks a reviewer agent from
the catalog, and reads the reviewer's own JSON verdict. It keeps the round
number for one loop run in `LoopContext.AdditionalProperties`, and it reads the
draft from the last message of `LoopContext.LastResponse`: a harness turn can
write a plan or an earlier version first, and `LastResponse.Text` joins every
message of the turn. The sample application's `DraftReviewCriterion` goes
further: it reads the last *assistant* message and also keeps the previous
round's findings for the next round. The reviewer runs as a child of the run being
evaluated when the criterion passes `TraconRunOptions` built from
`TraconRunContext.Current` (`ParentRunId`, `RootRunId`, `Depth + 1`, `Budget`).
The child run then appears under the evaluated run, and its tokens are its own
run's usage, not the evaluated run's. Its tokens also count against the shared
tree budget. Two limits a sub-agent call checks for you are the criterion's to
check: the tree's depth limit, and `Budget.TryReserveRun()` for the run count.
See `DraftReviewCriterion` in the sample application for the whole class.

## List, edit, and validate a loop

`GET /api/loop-criteria` lists the kinds a definition can name: the five
built-in kinds first, then the kinds registered in code, each with its
description. It also returns the judge model an `aiJudge` criterion calls
(`provider` and `model` only), or `null` when the host bound none. Listing runs
no factory. It needs the Reader role and, for an API key, the `AgentsRead` scope.
The [console](/guides/console-editors/#the-loop-panel) builds its Loop panel from this list.

`POST /api/agents/validate` reports every loop problem at once, each with its
own code and the path of the field. Saving a definition with a loop problem
returns `400` with every message:

| Code | Path | Meaning |
|---|---|---|
| `loop_criteria_empty` | `harness.loop.criteria` | The loop has no criterion |
| `loop_max_iterations_invalid` | `harness.loop.maxIterations` | The ceiling is zero or negative |
| `loop_outcome_invalid` | `harness.loop.onExhausted` or `.onCriterionError` | The value is not a `LoopOutcome` member |
| `loop_criterion_kind_missing` | `harness.loop.criteria[i].kind` | The kind is empty |
| `loop_criterion_unknown` | `harness.loop.criteria[i].kind` | The kind is neither built in nor registered |
| `loop_criterion_mode_unknown` | `harness.loop.criteria[i].modes[j]` | A `todoCompletion` names a mode the agent does not have; a **warning** when an extension may set the modes |
| `loop_criterion_unavailable` | `harness.loop.criteria[i].kind` | A `todoCompletion` on an agent without a todo list, or a `backgroundTaskCompletion` on an agent that starts no background task; a **warning** when the definition names an extension |
| `loop_marker_missing` | `harness.loop.criteria[i].marker` | A `completionMarker` has no marker |
| `loop_judge_criteria_missing` | `harness.loop.criteria[i].judgeCriteria`, or `.judgeCriteria[j]` for a blank entry | An `aiJudge` has no criterion, or one of its criteria is blank |
| `loop_judge_unconfigured` | `harness.loop.criteria[i].kind` | An `aiJudge` on a host with no judge model |
| `loop_judge_unavailable` | `harness.loop.criteria[i].kind` | The judge model cannot be built: its provider is not registered, or the caller's egress policy forbids it |
| `loop_reviewer_missing` | `harness.loop.criteria[i].reviewerAgent` | An `agentReview` names no reviewer |
| `loop_reviewer_self` | `harness.loop.criteria[i].reviewerAgent` | The reviewer is the agent itself |
| `loop_reviewer_version_invalid` | `harness.loop.criteria[i].reviewerAgentVersion` | The version is below 1, or the reviewer is defined in code |
| `loop_reviewer_not_found` | `harness.loop.criteria[i].reviewerAgent`, or `.reviewerAgentVersion` | The reviewer is not in the caller's catalog, or has no such version |
| `loop_reviewer_verdict_unknown` | `harness.loop.criteria[i].reviewerAgent` | A **warning**: the reviewer has no JSON schema with a boolean `approved` and a string `feedback` |

A kind registered in code counts as known whether or not its factory has run.
A factory that fails reports as `compilation_error`, naming the kind.

## Fail the run when the loop is not satisfied

A loop that runs out of iterations returns the last response as a success. In a
workflow, the next node then receives a response no criterion accepted — a
draft the judge never approved goes on to text-to-speech. Two settings choose
what happens instead, each `ReturnLastResponse` (the default) or `FailRun`:

| Setting | Applies when | With `FailRun` |
|---|---|---|
| `OnExhausted` | The ceiling is reached and a criterion still asks for another iteration | The run fails with error type `loop_unsatisfied`, class `LoopUnsatisfied` |
| `OnCriterionError` | A criterion throws while it is evaluated | The run fails with the criterion's own error, so an unreachable judge stays a provider error |

```csharp
Loop = new LoopSettings
{
    Criteria = [new LoopCriterion { Kind = "aiJudge", JudgeCriteria = ["Ready to publish"] }],
    MaxIterations = 3,
    OnExhausted = LoopOutcome.FailRun,
},
```

In JSON the values are names: `"onExhausted": "FailRun"`. An unknown name is
refused with `400` when the definition is saved.

What `FailRun` changes, besides the outcome:

- **The last iteration is evaluated.** By default the turn at the ceiling is
  not, because nothing is left to decide. Failing the run without evaluating it
  would refuse a last response that meets every criterion, so in this mode the
  criteria run once more after that turn. The agent still takes at most
  `MaxIterations` turns; the cost is one more evaluation, which for `aiJudge` is
  one more judge call. With `MaxIterations = 1` the single turn is evaluated too.
- **The events match the turns.** Every turn is evaluated, and the last event
  carries `ceilingReached` and `failsRun`. A criterion that throws under
  `OnCriterionError = FailRun` writes `failedCriterion` and `failsRun`.
- **A streaming client receives the last turn's text before the failure.** The
  decision is made after that turn has streamed: the client gets the text, then
  the error frame, and the run closes as `Failed`.
- **A failed run keeps its usage.** Its tokens and cost cover every turn the
  loop ran, so quotas and cost reports count the work.
- **A workflow stops at that agent.** Its run fails and the next node does not
  run. The agent's own run and the workflow's run both carry the
  `loop_unsatisfied` error type and the `LoopUnsatisfied` class.
- **Called from your own code, the agent throws.** `TraconLoopUnsatisfiedException`
  carries `AgentName`, `Iterations` and `UnsatisfiedCriterion`; its message never
  repeats what the model wrote. Match a run's `error.type` with
  `TraconLoopUnsatisfiedException.LoopUnsatisfiedErrorType`.

The run's own cancellation is never a criterion error: a cancelled run ends as
`Canceled` in both modes.

## Read next

- [Agents and definitions](/concepts/agents/) — the definition that carries `HarnessSettings.Loop`.
- [Run errors](/concepts/run-errors/) — how a loop that is not satisfied fails its run.
