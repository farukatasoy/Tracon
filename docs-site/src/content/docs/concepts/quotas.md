---
title: Quotas
description: Tenant quotas on runs, tokens and cost, with threshold notices, call-tree counting and refused starts.
sidebar:
  order: 9
---

A quota limits what a tenant or one agent spends over a day or a month. This page says what a rule
limits, how a crossed threshold is announced, how a call tree is counted, and where a spent quota
stops work. Tenancy, the audit trail and the other guarantees around it are on
[Governance](/concepts/governance/).

```mermaid
flowchart TD
    accTitle: Where a quota is read and where it is written
    accDescr: A request is checked against the tenant's rules at the door, and a spent rule returns 429. Inside a run, a workflow function node, an agent step or a child agent asks the quota before it starts, and a spent token or cost limit refuses that start. Each run of the tree adds its tokens and cost to the counter when it ends. A crossed threshold is claimed once per period and announced by the quota.threshold webhook, and, when turned on, in the stream of the run whose entry crossed it. A writer with no stream of its own and no webhook subscriber leaves the threshold open for the next run.
    REQ["Request"] --> DOOR{"Rule spent?"}
    DOOR -->|"yes"| R429["429 with the quota<br/>and its reset time"]
    DOOR -->|"no"| RUN["Run starts"]
    RUN --> STEP{"Node or step<br/>about to start:<br/>token or cost spent?"}
    STEP -->|"yes"| REFUSED["Start refused<br/>tenant_quota_exceeded"]
    STEP -->|"no"| WORK["Work runs,<br/>never cut off"]
    WORK --> END["Each run ends and<br/>adds to the counter"]
    END --> CROSS{"Threshold<br/>crossed?"}
    CROSS -->|"yes"| NOTICE["Claimed once per period:<br/>webhook, run stream notice"]
    CROSS -.->|"no stream, no subscriber"| OPEN["Left open for<br/>the next run"]
```

## Quotas and rate limits

Two different mechanisms, deliberately not merged. Rate limits work at second and
minute scale and, by default, in memory; quotas work at day and month scale in the
database.

Neither refuses anything by default: rate limiting is off, and quotas are empty until
a rule exists. An agent with no matching rule is unlimited.

A rule sets any of three limits — runs, tokens, or cost — over a period, scoped to the
tenant or to one agent. Exceeding one returns `429` with which quota was hit and when
the counter resets.

You are told **before** the wall, not only at it. As the counter crosses each
percentage in `Quotas:ThresholdPercents` (`80` and `100` by default) Tracon posts
a [`quota.threshold`](/concepts/webhooks/) webhook carrying the metric, the period, the limit,
the consumption, the threshold crossed, and when the counter resets. Each threshold
fires **once per period**, so a counter that keeps climbing past `80` does not
re-notify. To turn the notifications off, clear the list in code
(`Configure<TraconQuotaOptions>(o => o.ThresholdPercents.Clear())`); an empty list in
configuration keeps the default. An entry that is not a whole number from 1 to 100
stops the application at startup, and the error quotes it.

The threshold event is a notification, not a decision: it stops nothing. `429` refuses a run at the
door, and a spent cost quota stops new work inside a run that is already going (see
[below](#a-quota-also-stops-work-that-has-not-started)).

A **cost** limit counts what a run spent, not only its tokens. The amount a run
writes into the counter is its token cost plus what its workflow function nodes and tools
[reported beyond tokens](/concepts/workflow-function-nodes/#report-what-a-node-spent-beyond-tokens), in the
currency set by `Tracon:Pricing:Currency`. An item that reported no amount, or one in
another currency, counts for nothing, because Tracon cannot add what it cannot price; the run
lists it as not added instead of reading it as free. An item whose quantity was estimated
does count, so a ceiling is not passed on a quantity nobody measured. A quota has no limit on
a unit such as characters or seconds: it limits runs, tokens and cost only.

Turning on `Quotas:PublishThresholdToRunStream` (off by default) also writes the
crossed threshold into the *triggering run's own* event stream — a `custom` frame
carrying `tracon.quota.threshold` before the run's terminal event, so a client
already watching that one run's SSE stream sees the warning without a separate
webhook subscription. When the same run's answer was also cut off, its
`tracon.output.truncated` frame comes first, in record order; if the run store cannot
be read back at that point, the stream still ends with `done` and the notice stays on
the run's recorded events. The frame's payload carries a `noticeId` (stable across a
reconnect, for dedup), the run and user the threshold belongs to, and the same
metric/period/limit/consumption fields the webhook carries. A threshold is claimed
for notification **once per period** durably — a restart or a second worker
process never re-announces one that already fired.

A call tree is one run and one counter. Every run in the tree adds its own tokens and
cost to the counter **when it ends**, under the root's tenant and name: a child agent
never opens a counter of its own, and adds no run. A child that is still running in the
background when its root ends is therefore counted when it ends, and so is the amount a
tool reports after its call timed out and its run closed (it reaches the counter only; the
run's recorded total stays as it was when the run closed). The notice is written to the
run whose entry crossed the threshold: usually the root, and a child when its entry is
the one that crosses it. A late tool amount that crosses a threshold is announced by the
`quota.threshold` webhook only, because the run's stream is closed. When no webhook
subscription listens to `quota.threshold`, the late amount does not claim the threshold:
it stays open, and the next run that adds to the same counter announces it in its own
stream. The same holds for a workflow root, which writes no notice into its own stream: a
threshold its own share crosses goes to the webhook, or to the next run that adds to the
counter (a later agent step writes it into the step's own stream). A child priced
in another currency than `Tracon:Pricing:Currency` adds its tokens and the amounts it
reported beyond tokens, not its token cost.

A run whose process stopped never reached its end, so it is counted when something else
closes it: the recovery that continues a workflow, or the reconciliation that claims a run.
The counter gets one run and the amount the run reported beyond tokens, under the run's name
and its user. For a workflow that is the amount its function nodes reported, and the agent steps
of the run had added their own tokens as they ended. For an agent run it is the amount its tools
reported, read from the records of its calls: a call that reported an amount is recorded the
moment it ends, whether the run streams or not. A call still running when the process stopped had
not ended, so what it reported is not counted, and neither is the amount of a hosted tool (one the
provider runs inside the model call) in a run that did not stream. A child agent run (an agent step
of a workflow, or an agent another agent called) adds the amount its tools reported to its root's
counter, with no run: the run is the root's to count. A step of a workflow that is itself a workflow
adds nothing. The tokens of an agent run were on its own process, which is gone, so they are not
counted. A run that wrote no event never started and adds nothing. If the process was only silent
and ends its run later, neither the run nor the amount its tools reported is counted a second time:
it adds its tokens and what they cost. A closed run has no stream, so a threshold its share crosses is announced by
the `quota.threshold` webhook, or, with no subscription, left open for the next run that adds to
the same counter to announce in its own stream.

:::caution[Counters are approximate]
The check happens **before** a run starts; consumption is written **after** it
finishes. A run already in progress is never cut off during execution, so brief overshoot is
possible by design.
:::

## A quota also stops work that has not started

The quota is read where the work begins, not only where the request comes in. A workflow that waits
for a person, or that simply runs for hours, would otherwise pass a quota that was spent in its first
minutes. Before a **workflow function node** or an **agent step** starts, Tracon asks the tenant's
quota whether the tree may start one more thing:

| What is about to start | The limits that stop it |
|---|---|
| A workflow function node | The **cost** limit. A node spends no tokens, so a token limit does not stop it |
| An agent step, or one agent's call to another | The **token** and **cost** limits. A child run adds no run to the counter, so the run limit does not stop it |
| An agent run your code starts below a run of the tree (`TraconRunOptions.ParentRunId` inside a function node, a step run or a tool) | The **token** and **cost** limits, as an agent step. A refused run throws `TraconTenantQuotaExceededException` before it writes a row, so the node fails and the workflow ends `Failed` with `tenant_quota_exceeded` |

The run limit stays at the door: it is the one limit that counts runs, and a tree that is already
running is not a new run. Code that queues a run asks it with `RunAdmission.CheckAsync` first.

A refused node or step does not start. A workflow run ends `Failed` with error type
`tenant_quota_exceeded` (`TraconTenantQuotaExceededException`, class `QuotaExceeded`, the same class a spent call-tree budget has, with a
different remedy: the budget is a setting, and the quota resets when its period ends). The message
names the metric, the period and the limit. When one agent calls another, the refusal comes back to the
calling model as a tool result, as a spent call-tree budget does, and the run goes on. A refused
node is not retried by its retry policy, and a node registered with
`options.StartsWhenBudgetIsSpent = true` is exempt from the quota as it is from the budget.

Only the **start** is refused. A node or a model call that is running is never stopped, so a tenant
can pass its limit by as much as the work that was running when the limit was reached. The check adds
what the tree has spent that its counter has not seen yet (a run writes its consumption when it
ends), so the nodes the run already finished count before the root has written anything. What an
earlier run of the same workflow chain wrote is in the counter already and is not added a second time.
The tenant is the tree's, the one its root names, never the caller's: an agent step that runs in a
background task reads its own tenant's counter.

The check costs the store one read of the tenant's rules when it has none, and two (the rules and the
current periods' usage) when it has some, per node or step that starts. A store that cannot be read
follows `Quotas:AllowOnStoreFailure`: the node starts when it is on (the default), and is refused when it
is off. With quotas off (`Quotas:Enabled = false`) nothing is read.

This is a *different* budget from the one every root run's call tree carries
(`AgentGraph.MaxTotalTokens`/`MaxTotalCost`/`MaxDuration`, see [Reliable
runs](/guides/reliability/#bound-multi-agent-trees)): a quota is scoped to a tenant
or agent over a day or month and never interrupts a run in progress; the call-tree
budget is scoped to one run's tree (for a workflow, the whole chain of runs that continue one
another) and is checked between model turns, so it *does* cut a long tool loop off mid-run. It also
keeps a tool call from starting once it is spent (see [A spent budget stops a tool call from
starting](/guides/reliability/#a-spent-budget-stops-a-tool-call-from-starting)).

## Read next

- [Governance](/concepts/governance/): tenancy, the audit trail and approvals that quotas work beside
- [Webhooks](/concepts/webhooks/): subscribe to `quota.threshold` and read its payload
- [Reliable runs](/guides/reliability/#bound-multi-agent-trees): the call-tree budget, which cuts one run off where a quota does not
