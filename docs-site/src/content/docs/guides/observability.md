---
title: Observability
description: Record and inspect runs, export OpenTelemetry signals, configure health checks, and diagnose storage, provider, and pricing failures.
---

Tracon exposes four complementary views of a running system:

1. **Run records and events** preserve the product-level history.
2. **OpenTelemetry traces and metrics** feed your existing observability backend.
3. **Persisted run traces** make one run inspectable through the console and API.
4. **Health and diagnostics** explain whether storage, migrations, and providers are
   ready.

```mermaid
flowchart LR
    accTitle: Where each observability signal comes from and where it goes
    accDescr: One run emits events, spans, and measurements. Events go to the run store that the console and replay read. Spans go both to your OpenTelemetry exporter and, when sampling selects them, to the internal trace store. Measurements go to the meter. Health checks read storage and providers separately.
    RUN["One run"] --> EV["Run events<br/>RunRecording"]
    RUN --> SPAN["Spans<br/>tracon.run"]
    RUN --> MET["Measurements<br/>meter Tracon"]
    EV --> STORE[("Run store")]
    STORE --> UI["Console · replay · tool history"]
    SPAN --> OTLP["Your OpenTelemetry exporter"]
    SPAN --> SAMP{"Observability<br/>sampling"}
    SAMP -->|kept| TRACE[("Trace store<br/>per-run inspection")]
    MET --> OTLP
    HEALTH["Health checks"] --> STORE
    HEALTH --> PROV["Provider health"]
```

These views have separate switches and retention concerns. Turning down event
recording does not configure your OpenTelemetry exporter, and disabling trace
persistence does not stop an exporter from receiving spans.

## Export traces and metrics

Tracon does not choose an exporter. Add its stable source and meter to the
OpenTelemetry pipeline that your application owns:

```csharp
using Tracon;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource(TraconDiagnostics.ActivitySourceName)
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddMeter(TraconDiagnostics.MeterName)
        .AddOtlpExporter());
```

Set the OTLP address, headers, protocol, sampling, and resource attributes through
the OpenTelemetry packages and configuration used by your application. Tracon's
activity source and meter are both named `Tracon`. The root run span is
`tracon.run`.

To see these spans and metrics in a dashboard without running a collector, start the host from an Aspire AppHost.
[Run Tracon with Aspire](/guides/aspire/) shows the exporter registration that reads the standard `OTEL_*`
variables, and the span tree that the Aspire dashboard shows for one run.

### Stable metric names

| Instrument | Meaning |
|---|---|
| `tracon.runs` | Completed run count by status |
| `tracon.run.duration` | Run duration in seconds |
| `tracon.tokens` | Reported input and output token count |
| `tracon.tool.invocations` | Tool invocation count |
| `tracon.tool.duration` | Tool duration in seconds |
| `tracon.run.cost` | Calculated token cost of a run when a price is known. What a run reported beyond tokens is not in it |
| `tracon.quota.usage` | Current quota usage gauge when enabled |
| `tracon.quota.limit` | Current quota limit gauge when enabled |
| `tracon.judge.cost` | Cost reported for evaluation judges |
| `tracon.judge.score` | Judge score distribution |
| `tracon.model.cache` | Response-cache lookups, tagged hit, miss or error |
| `tracon.agent_source.failures` | Agent-source failure and contract-violation count |
| `tracon.job.executions` | Background jobs that reached a terminal status |
| `tracon.job.duration` | Duration of a single background-job attempt, in seconds |
| `tracon.job.queue.depth` | Outstanding jobs per lane and open status, when enabled |
| `tracon.audit.write_failures` | Audit entries that could not be written, tagged by outcome |
| `tracon.run.recording_failures` | Run records that could not be written, tagged by the stage they were lost at |
| `tracon.rate_limit.store_failures` | Calls to the rate-limit counter store that failed, tagged by limiter; the instance applied its own limit instead |

### The attribute names

These are the tag keys the instruments and the run span carry. They are the names you
group and filter by in a dashboard or an alert rule, so they are as stable as the
metric names above.

| Attribute | Carried by | Value |
|---|---|---|
| `tracon.agent.name` | Every run signal | The agent's registered name |
| `tracon.agent.version` | Run signals for a versioned definition | The definition version that ran |
| `tracon.run.status` | `tracon.runs`, run span | `Completed`, `Failed`, `Canceled`, and the other run statuses |
| `tracon.run.streaming` | Run signals | Whether the caller asked for a stream |
| `tracon.model.id` | Run and cost signals | The model the run was bound to |
| `tracon.tenant.id` | Run spans, and the quota gauges. On the other metrics only when `IncludeTenantTag` is `true` (see [the tenant tag](#the-tenant-tag-on-metrics)) | The resolved tenant |
| `tracon.tool.name` | `tracon.tool.invocations`, `tracon.tool.duration` | The invoked tool |
| `tracon.token.direction` | `tracon.tokens` | `input` or `output`, and nothing else |
| `tracon.cost.currency` | `tracon.run.cost` | The currency the configured price is expressed in |
| `tracon.quota.scope` · `tracon.quota.period` · `tracon.quota.metric` | Quota gauges | Which quota the gauge reports |
| `tracon.judge.name` | `tracon.judge.cost`, `tracon.judge.score` | The judge that produced the score |
| `tracon.model.provider` | `tracon.model.cache` | The model provider name |
| `tracon.model.cache.result` | `tracon.model.cache` | `hit`, `miss`, or `error` when the read of the cache store failed |
| `tracon.skill.name` | Skill signals | The loaded skill |
| `tracon.script.name` · `tracon.script.exit_code` · `tracon.script.duration_ms` | Skill-script span | The script, how it ended, and how long it took |
| `tracon.script.denial_reason` | Skill-script span | Present only when a gate stopped the run before it started: which gate, and why. The span's status is `Error` and it carries no exit code or duration, because no process ran |
| `tracon.compaction.input_tokens` · `tracon.compaction.output_tokens` | Compaction span | What the summarization call itself cost |
| `tracon.agent_source.name` | `tracon.agent_source.failures` | The failing `IAgentSource`'s name |
| `tracon.agent_source.operation` | `tracon.agent_source.failures` | `list`, `resolve`, or `consistency` |
| `tracon.job.lane` | Every job signal | The lane the job was queued in |
| `tracon.job.handler_key` | `tracon.job.executions`, `tracon.job.duration` | The key of the handler that ran the job |
| `tracon.job.status` | Every job signal | A terminal status on the counter and the histogram; an open one on the gauge |
| `tracon.job.id` · `tracon.job.attempt` · `tracon.job.outcome` | `tracon.job` span only | The job, the attempt and how it ended; unbounded or per attempt, so no metric carries them (see [the job span](#one-span-for-each-attempt-of-a-job)) |
| `tracon.audit.action` | `tracon.audit.write_failures` | The action that could not be recorded, such as `approval.decision` |
| `tracon.audit.outcome` | `tracon.audit.write_failures` | `swallowed` if the operation continued, `refused` if it was stopped |
| `tracon.rate_limit.limiter` | `tracon.rate_limit.store_failures` | Which rate limiter asked: `endpoint` for the endpoint groups, `trigger` for the inbound trigger accept endpoint |
| `tracon.recording.stage` | `tracon.run.recording_failures` | Which write was lost: `start`, `event`, `tool_invocation`, `non_token_usage`, `completion`, `sink`, or `input` |

Three spans and one tool name are not metrics at all, and are named here because a
trace search needs them: `execute_skill_script` (a skill script's own span, carrying
the three `tracon.script.*` attributes), `compact_history` (the summarization
call, carrying the two `tracon.compaction.*` attributes), and the tool name
`skill_script`, which is what a script-backed skill appears as in
`tracon.tool.invocations`.

:::caution
Four of these are **span attributes only** and are deliberately not metric tags:
`tracon.run.id`, `tracon.session.id`, `tracon.run.parent_id`, and
`tracon.run.depth`. Each is unbounded, and promoting one to a metric tag creates a
new time series per run. Use them to find a trace, not to group a chart.
:::

### The tenant tag on metrics

`tracon.tenant.id` has three different states, because the three kinds of signal
pay a different price for it:

| Signal | Carries `tracon.tenant.id` |
|---|---|
| Run spans | Always. A trace is not aggregated, so a tag adds no series. |
| `tracon.quota.usage` and `tracon.quota.limit` | Always. A quota is a fact about one tenant. A gauge without the tenant says nothing. |
| `tracon.runs`, `tracon.run.cost`, `tracon.judge.cost`, `tracon.judge.score`, `tracon.model.cache`, `tracon.audit.write_failures`, `tracon.run.recording_failures`, `tracon.job.executions` | Only when `Tracon:Observability:IncludeTenantTag` is `true`. Off by default. |

The tag multiplies every series of those eight metrics by the number of tenants.
A metric backend slows down and bills by the series. Turn the tag on when the
number of tenants is small and bounded, and a dashboard or an alert must split a
metric by tenant. With the tag off, the series of all tenants add up, so a chart
shows the total.

```json
{
  "Tracon": {
    "Observability": {
      "IncludeTenantTag": true
    }
  }
}
```

The value must be `true` or `false`. Any other text stops the application at
startup.

:::caution[Upgrading from a preview before 1.0.0-preview.6]
Earlier previews put `tracon.tenant.id` on these metrics without a setting. A
dashboard or an alert that filters or groups by that attribute now sees no series
until you set `IncludeTenantTag` to `true`. The release notes list the change.
:::

### What a tenant's own provider endpoint does to the spans

A model call writes a `chat` span, and an agent run writes an `invoke_agent` span. Both carry the
provider name, and the host and port of the provider endpoint (`server.address`, `server.port`) when the
model client reports one. The `invoke_agent` span also carries the agent's default model as
`gen_ai.request.model`. The model calls get a meter and an activity source of their own for each distinct
provider, host and port, and the agents for each distinct provider, default model, host and port. They live until
the host stops, and the host and the port are text a tenant administrator writes when they bind a provider
endpoint of their own. A host with many tenants on their own endpoints would therefore keep one set for every
address a tenant ever wrote.

`Observability:MaxTelemetryLaneCardinality` (1024 by default) bounds that. The model calls and the agents
each keep telemetry of their own for that many distinct endpoints and models. An endpoint or a model that comes
after the limit is reached **keeps its spans and its metrics, and loses its labels**: the `chat` span
and the `invoke_agent` span name the provider and carry no `server.address` and no `server.port`, and the
`invoke_agent` span carries no default model. The `chat` span still names the model of the call. Every endpoint over the limit is summed into one series for
its provider, so a dashboard can still break the series down by provider and no further. One `Warning` for the
model calls and one for the agents name the setting and the limit, and never the host, the port or the model.

:::caution
An endpoint that earned telemetry of its own keeps it for the life of the process, so a chart never sees one
endpoint move between its own series and the shared one. Which endpoints earned it is decided by which came
first, so it can differ from one start to the next. Set the limit above the number of endpoints and models you
expect. The limit is separate from `AgentCache:MaxEntries`, which bounds compiled agents and not the endpoints
they report. `0` gives no endpoint a label of its own, and no agent span its default model; a negative value, or one above
1 000 000, stops startup.
:::

### What a failed audit write looks like

`tracon.audit.write_failures` counts audit entries that could not be written. Until it
existed, a broken audit store was visible only to whoever went looking through logs —
which is the wrong way to find out that your evidence has holes in it. **Any non-zero
value deserves an alert**: unlike a failed model call, nothing retries this and nothing
else reports it.

The `tracon.audit.outcome` tag says what the failure cost you, and the two answers are
very different:

- `swallowed` — the operation went ahead without its record. You have a gap in the
  audit trail and a working system.
- `refused` — the operation did not happen. This is one of the eight fail-closed
  operations in [What is guaranteed to be
  written](/concepts/governance/#what-is-guaranteed-to-be-written), and your callers
  are seeing errors.

`tracon.audit.action` names the action, such as `approval.decision` or `script.run`. The
affected entity is deliberately **not** a tag: an entity name is your data, so tagging
it would give every agent, trigger and session a time series of its own. Use
`GET /api/audit` to find the specific records.

### What a lost run record looks like

Run recording is best-effort and stays that way: if the store refuses a write, the run
keeps going and answers your caller. That is a deliberate choice — by the time a write
fails, the model has already been called and the tools have already had their effects,
so failing the run would buy you nothing and cost you an answer you already paid for.

What changed is that the loss is no longer silent. `tracon.run.recording_failures`
counts **write attempts whose record was lost**. Any non-zero value means a run
happened whose evidence is incomplete or missing, and nothing retries it. The one exception
is the closing write: it is tried once more after a short pause, so a single failed event
does not leave the run record `running` after the run has ended.

On the store side, that count is in practice the number of runs that lost their record.
This is not a coincidence: the writer gives up after its first store failure and stops
attempting (the closing write apart), so one broken run contributes one measurement no
matter how long it ran or how many events it would have written. A closing write that
goes through on its second try adds none.

`tracon.recording.stage` says what was lost, and the stages are not interchangeable:

- `start` — the run record was never opened. Nothing about this run is queryable.
- `event` — the run exists but its event stream stops partway. Replay and the run
  timeline are incomplete. When streamed text is
  [written behind the stream](/concepts/runs/#streamed-text-is-written-behind-the-stream),
  the loss is a group of chunks and the log entry names how many; the store keeps the start of the reply.
- `tool_invocation` — a tool's measurement was lost. The run and its events survive;
  tool analytics under-report.
- `non_token_usage` — an item a workflow function node reported with `ReportUsageAsync`
  could not be written, so it is missing from `GET /api/runs/{runId}/usage`. The run's
  call-tree budget already counted the amount before the write. Recording of the run stops
  there, as after any other lost write, so the run's own `nonTokenCost` total is not
  stored. Its quota entry and webhook still count what its nodes reported.
- `completion` — the run never reached a terminal status in the store, not even on the
  second try, so it looks unfinished to anything that queries it.
- `sink` — a registered [`IRunEventSink`](/concepts/runs/#observing-events-beyond-the-store)
  threw and was dropped for that run. The store is unaffected; your own downstream
  consumer missed events. Counted once per sink per run, and the failing sink's type
  is named in the accompanying log entry.
- `input` — the run's input messages were not saved. The run and its record are whole;
  only [replay](/concepts/runs/#replay-and-comparison) is impossible for it.

A `sink` failure and a `start` failure are the two ends of the range: the first costs
you a downstream copy, the second costs you the run's entire record. Alert on both, but
do not page the same person for them.

The run identity is deliberately **not** a tag here, for the same reason it is not one
anywhere else: it is unbounded. It is in the log entry that accompanies every one of
these measurements.

### What a failed rate-limit counter call looks like

With `Tracon:RateLimit:Scope` set to `Deployment`, every counted request calls the counter store. When
that call fails, the instance does not lift the limit and does not refuse the request: it applies the
limit it keeps in its own memory, built from the same settings, for that request.
`tracon.rate_limit.store_failures` counts those calls, tagged by `tracon.rate_limit.limiter`
(`endpoint` or `trigger`). A warning in the log names the partition, at most once a minute for each.

While the counter is above zero the limit holds **per instance**, not for the deployment: two
instances admit the limit twice. A short burst after a database restart is expected. A counter that
keeps rising means the database that holds the limit is the one that is failing; alert on a sustained
rate, not on a single failure.

### What the job metrics count

`tracon.job.executions` counts jobs that **finished**. Only a terminal status
reaches it — `Completed`, `Failed`, or `Cancelled`. When an attempt fails and the
job is released for another try, nothing is counted; a job configured with three
attempts that ultimately fails is counted **once**, not three times.

`tracon.job.duration` follows the same rule and measures **one attempt**, not
the job's whole lifetime. For a job that failed twice before succeeding, the
single recorded measurement covers the last attempt. It is taken from a monotonic
clock, so a clock correction during the job cannot produce a negative duration.

`tracon.job.queue.depth` is **off by default**, because it reads the database.
Turn it on with `Observability:EnableJobQueueDepthGauge`: a background refresh
then reads the depth once at startup and again every
`Observability:JobQueueDepthRefreshInterval`, and a scrape only reads the last
result. A scrape never waits for the database, so a reported value can be up to
one interval old, and the first scrape after startup can be empty. It reports only
the open statuses — `Pending`, `Leased`, and `Running` — so its cost tracks the
work still outstanding rather than the queue's whole history. A lane with no open
jobs is absent rather than reported as zero. The gauge carries **no tenant tag**:
the worker pool leases across every tenant, so queue depth is a signal about the
pool, not about one tenant's work.

:::caution
A lane name is chosen by you, and Tracon does not bound how many exist. To keep
the metric backend safe from a deployment that derives a lane per user, only the
first `Observability:MaxJobLaneCardinality` distinct lanes a process sees (64 by
default) get a series of their own; every further lane is reported as `other`. A
lane that earned its name keeps it for the life of the process, so a chart never
sees the same lane move between its own series and `other`.
:::

Token and cost data depend on the provider response. Missing usage remains unknown;
it is not converted to zero. Tracon also does not invent a price. A run can have
token metrics but no cost metric when neither the model catalog nor your pricing
configuration supplies a price.

That is the honest answer, not a useful one, so the host **says so at startup**: a
`Warning` names every `provider/model` pair no price source covers, and
`GET /api/diagnostics` reports the same list under `pricing` along with how many
models do resolve to a price. A catalog with no prices at all records every run with
empty cost columns and `PricingSource.Unknown`, which reads exactly like a cost
report that is broken. Set the rate on the catalog entry
(`InputCostPerMillionTokens` / `OutputCostPerMillionTokens`) or under
`Tracon:Pricing:{provider}:{model}:Input` and `:Output`, then backfill the runs you already have with
`POST /api/stats/recalculate-costs`. Tracon ships no built-in price table on
purpose: rates change far faster than a NuGet package is released.

A speech, transcription or image model is never in a catalog, so the catalog list cannot name
it. The models **you configure** for them (`Tracon:Voice:SynthesisModelId`,
`Tracon:Voice:TranscriptionModelId`, and the `Model` of each entry under
`Tracon:Images:Providers` while image generation is on) get a second `Warning`, and
`GET /api/diagnostics` lists the ones no rate covers under `pricing.unpricedMediaModels`
as `provider/model (kind)`. A synthesis is priced by `Tracon:Pricing:Voice:{provider}:{model}:PerMillionCharacters`,
a transcription by `…:PerMinute`, an image by `Tracon:Pricing:Images:{provider}:{model}:PerImage`
or `…:OutputCostPerMillionTokens`; a model that carries only the other unit's rate is still
unpriced for the call. With no `SynthesisModelId` or `TranscriptionModelId`, the built-in speech
client's own default model is the one named.

Both lists read your configuration and nothing else. A model that only a **saved agent
definition** names belongs to a tenant, and neither the report nor the startup check reads
tenant data, so such a model is not in either list. It is named in the log instead, once for
each model and process, the first time a run, a cost budget, a judge call or a recalculation
finds no price for it. A speech, transcription, live voice or image call that finds no price
for its model writes the same single line, including a model a tenant brings with its own
provider credentials; the line names the provider and the model and never the tenant.

A rate written under a key Tracon does not read is ignored without an error. Under a model,
Tracon reads `Input`, `Output`, `CachedInput`, `CacheWrite` and `CacheWriteLong`, with any
casing. A key such as `CacheRead` or `CachedInputCostPerMillionTokens` is not one of them: the
host still starts and the rate the key carries is ignored (cached tokens, for example, are priced
at the plain input rate), and one startup `Warning` names each unread key with the key it most
likely meant. A model with neither `Input`
nor `Output` still stops the start.

A run's cost is a **price snapshot** ([concepts/runs](/concepts/runs/#what-a-run-carries)):
computed once, from the unit price in effect when the run ended, and never
recomputed from a later price change. `POST /api/stats/recalculate-costs` is a
repair tool for the runs that were unpriced at the time — it fills in a price
for them once one becomes available, and never touches a run that already has
a known cost.

:::caution
This tag set is **fixed**, and run attribution is deliberately absent from it.
Neither the user id nor the labels of a run become metric tags: both are
unbounded key spaces, and promoting either would multiply the time series of
`tracon.tokens` and `tracon.run.cost` without limit. Attribution is a
query dimension — break costs down with `GET /api/stats` instead, which returns
`byUser` and `byLabel`.
:::

`tracon.tokens` reports only two `direction` values, `input` and `output`.
The finer counters a provider may report — prompt-cache hits, prompt-cache writes,
reasoning tokens, audio tokens — are counted **inside** those two totals and are recorded on the
`runs` row rather than emitted as extra metric series, for the same reason:
adding them would double count every token on the dashboard.

Where the tokens actually went is a query:

```bash
curl -s "http://localhost:5081/tracon/api/runs?take=1" | jq '.[0].usage'
```

```json
{
  "inputTokens": 12480,
  "outputTokens": 310,
  "totalTokens": 12790,
  "cachedInputTokens": 11900,
  "reasoningTokens": 128
}
```

A counter the provider never reported stays `null`, not `0`. The distinction is
load-bearing: `0` claims a measured cache miss, `null` says nothing was measured
— and a report that cannot tell them apart will show a confident 0% cache hit
rate for every provider that stays silent.

## Configure trace persistence

The internal trace store keeps a sampled copy for run-level inspection:

```json
{
  "Tracon": {
    "Observability": {
      "Enabled": true,
      "PersistSpans": true,
      "SuccessSampleRatio": 0.1,
      "AlwaysPersistFailures": true,
      "MaxSpansPerRun": 200,
      "RecordSensitiveData": false,
      "RecordProviderErrorText": false,
      "IncludeAgentVersionTag": true,
      "IncludeTenantTag": false,
      "EnableQuotaUsageGauge": false,
      "QuotaUsageRefreshInterval": "00:00:30"
    }
  }
}
```

Successful traces are sampled when the run finishes because only then is the result
known. Failed traces bypass the success sample when `AlwaysPersistFailures=true`.
Spans remain in memory until that decision, bounded by `MaxSpansPerRun`. Excess spans
are dropped and one warning is logged for the run.

Read a retained trace with the root run ID:

```bash
curl -sS \
  -H "Authorization: Bearer $TRACON_API_KEY" \
  https://agents.example.com/tracon/api/runs/$RUN_ID/trace
```

Child spans are collected into the root run's tree. A `404` can mean that the run was
not sampled, trace persistence was off, the trace was removed, or that no trace was
written. It does not by itself mean the run never existed.

A trace belongs to one run. The W3C trace ID is the caller's to choose: a gateway that
sends a `traceparent` header gives every run it starts the same one. Those runs still
keep a trace each, and each answers `GET /api/runs/{runId}/trace` with its own spans and
the shared `traceId`. Deleting a run, erasing a data subject and the retention sweep act on
the run's own trace. A run that is written under two IDs (a retried job) keeps one trace
with the spans of both attempts and the ID of the last write. Do not look a trace up by its
trace ID: the store has no such read, and several runs can hold the same ID.

Other useful views are `GET /api/runs/{runId}/tools` and
`GET /api/tools/usage`. The usage endpoint defaults to 50 tools and clamps its
`maxTools` query value to the range 1 through 200.

### Trace defaults and limits

| Setting | Default | Effect |
|---|---:|---|
| `Observability.Enabled` | `true` | Controls the MAF telemetry decorator and internal span collector; run recording remains separate |
| `PersistSpans` | `true` | Writes sampled spans to the Tracon trace store |
| `SuccessSampleRatio` | `0.1` | `0` persists no successful trace; `1` persists all successful traces; a value outside 0 to 1 (`10` for ten percent) stops the host at start |
| `AlwaysPersistFailures` | `true` | Keeps failed traces independent of the success sample |
| `MaxSpansPerRun` | `200` | Bounds the in-memory trace buffer; excess spans are dropped |
| `RecordSensitiveData` | `false` | The store keeps no content from a span: prompt, message and completion text, system instructions, tool arguments and results, and workflow executor input and output. Token counts stay |
| `RecordProviderErrorText` | `false` | Off, a failed provider call is recorded as a sentence Tracon chose. On, the run's error message ends with what the provider said, cut to 200 characters (see [Provider error text in the run record](#provider-error-text-in-the-run-record)). Independent of `RecordSensitiveData` |
| `IncludeAgentVersionTag` | `true` | Adds agent version to run spans and run metrics |
| `IncludeTenantTag` | `false` | Adds the tenant to the run, cost, judge, cache, audit, recording and job metrics. Spans and the quota gauges always carry it |
| `EnableQuotaUsageGauge` | `false` | Avoids background database reads until explicitly enabled |
| `QuotaUsageRefreshInterval` | 30 seconds | How often a background refresh reads the quota gauge samples; a collection only reads the last result and never waits for the database |

`PersistSpans=false` only disables the internal store. Spans can still reach the
consumer's configured exporter.

`Observability.Enabled` is not a global exporter switch. The run-recording wrapper
owns the root run span and stable run metrics. Your OpenTelemetry source, meter, and
sampler configuration still decides what the consumer pipeline collects.

### The span tree of a job and a run

An exporter that listens to every source sees one tree for a queued agent run. Each model call is one
`chat` span, whatever the number of sources you add:

```mermaid
flowchart TD
    accTitle: The spans of a queued agent run
    accDescr: A tracon.job span, one for each attempt of the job, is the root. The run, tracon.run, is its child. Under the run is one invoke_agent span. Under the agent are one chat span for each model call and one execute_tool span for each tool call. The HTTP client writes its request span under the chat span of the call it sends.
    JOB["tracon.job<br/>one for each attempt"] --> RUN["tracon.run"]
    RUN --> AGENT["invoke_agent name"]
    AGENT --> CHAT["chat model<br/>one for each model call"]
    AGENT --> TOOL["execute_tool name"]
    CHAT --> HTTP["HTTP client request<br/>System.Net.Http source"]
```

A run you start from a request has the ASP.NET Core request span in the place of `tracon.job`. A run you start
from your own code with `ResolveAsync` and `RunAsync` has `tracon.run` as its root.

| Span | Kind | Written by | `gen_ai.operation.name` |
|---|---|---|---|
| `tracon.job` | `Consumer` | Tracon's job worker | |
| `tracon.run` | `Internal` | Tracon | |
| `invoke_agent <agent name>` | `Client` | The agent framework, on the `Tracon` source | `invoke_agent` |
| `chat <model>` | `Client` | The model-call pipeline of Tracon, on the `Tracon` source | `chat` |
| `execute_tool <tool name>` | `Internal` | The tool loop, on the `Tracon` source | `execute_tool` |

With the OpenAI client Tracon uses, no other source writes a span of these three operations, and the HTTP
client's own span (`System.Net.Http`) is a different span under the `chat` span. Nothing needs switching off to get
one `chat` span for each model call. A provider SDK that writes telemetry of its own would add its spans from its
own source: a `chat` span from a source other than `Tracon` belongs to that SDK or to your code, and Tracon does not
turn it off. Take that source out of the exporter's list if you want one span for each model call.

#### One span for each attempt of a job

The job worker opens a `tracon.job` span for every attempt of every job: a job of your own, an agent run or workflow
run that was queued, and the jobs Tracon keeps for itself (retention, webhook delivery, evaluation). The span starts
its own trace. Tracon does not keep the trace of the request that queued the job, so the span does not join it.
A run or an HTTP call the handler starts is a child of the span.

| Tag | Value |
|---|---|
| `tracon.job.id` | The job's identifier. Unbounded: it is on the span only, never on a metric |
| `tracon.job.attempt` | The attempt, counted from 1 |
| `tracon.job.handler_key` | The key of the handler. A job whose key no handler is registered for carries `unregistered` |
| `tracon.job.lane` | The lane the job was queued in |
| `tracon.tenant.id` | The job's tenant |
| `tracon.job.outcome` | How the attempt ended, set when the span ends: `completed`, `failed`, `retry`, `time_limit`, `interrupted`, `cancelled`, `lease_lost`, or `unwritten` |

The outcomes mean the following. `retry` is an attempt that failed and put the job back in the queue, and `failed` is
the failure the job ends with. `time_limit` is an attempt that reached its time limit, whether the job is tried again
or not. `interrupted` is an attempt the handler gave back because the host was stopping. `lease_lost` is an attempt
whose job another worker holds by then: this attempt wrote nothing. `unwritten` is an attempt whose result the store did not take;
the job is left to its lease. `failed`, `retry` and `time_limit` set the span's status to `Error`.

An error span names the exception type in an `exception` event and carries nothing else of the exception: its message is
free text that a handler wrote, and a span is exported to places you do not control. The status description is the exception
type, or the stable code of the failure when it has one (`order.not-found` from a handler that failed for good, or the code of the time limit).

#### Reading the agent span

**Important:** the agent span starts under the name of a model call and is renamed while the call runs. The agent framework builds
it from the telemetry client of a model call: it starts as `chat <model>` with no tag, and the framework then sets its
`DisplayName` to `invoke_agent <agent name>` and writes `gen_ai.operation.name` and the `gen_ai.agent.*` tags. An
`Activity` keeps the name it was created with in `OperationName`, which cannot change.

- A reader that takes the name from `DisplayName` and the tags when the span **stops** sees the agent span. Every
  OpenTelemetry exporter does.
- A reader that takes `OperationName`, or copies the span when it **starts**, sees a second span called `chat <model>` with
  no agent tag and no `invoke_agent` span. That reader counts two `chat` spans for a run of one model call.

If your own processor or exporter shows two `chat` spans for one model call, read `DisplayName` at the end of the span.
To count model calls, count the spans whose `gen_ai.operation.name` tag is `chat`, not the spans whose name starts with
`chat`. The stored run trace reads the span when it stops, so it shows the agent span under its name.

With `Observability:Enabled` set to `false` a run has no `invoke_agent` span. It still has one `chat` span for each model call.

### Spans in the run trace

A retained trace holds the spans a run produced. Besides the root `tracon.run` span and
the agent, chat and tool spans, it holds the calls that used to be invisible:

| Span name | What wrote it | `gen_ai.output.type` |
|---|---|---|
| `embeddings` | The embedding generator you registered: the `search_knowledge` tool and knowledge ingestion | |
| `generate_content` | The image generator, when an agent calls the `generate_image` tool | `image` |
| `generate_content` | A Microsoft.Extensions.AI text-to-speech client served as a speech provider, when an agent calls a voice tool | `audio` |
| `generate_content` | A Microsoft.Extensions.AI speech-to-text client served as a speech provider, when an agent calls a voice tool | `text` |
| `workflow.session`, `invoke_workflow <workflow name>`, `executor.process <step>` | A workflow made from a stored definition that lists its `nodes`: one `executor.process` per step | |

The span name is the operation followed by the model, for example `embeddings text-embedding-3-small`
or `generate_content gpt-image-1-mini`; `gen_ai.operation.name` holds the operation alone. A speech provider
that is not a Microsoft.Extensions.AI client (the Google and ElevenLabs providers, or an
`ISpeechSynthesizer` you wrote) writes no span of its own.

A span is stored only when a run made the call. An ingestion, and the HTTP endpoints
`POST /api/images/generate` and `/api/voice/*`, are operator actions outside any run: their spans reach
your exporter, and no stored trace holds them.

A stored definition that names a pattern instead of listing `nodes` (`agentNames` with `Sequential`,
`Concurrent`, `Handoff`, `GroupChat` or `Magentic`) writes the agents' own spans (`invoke_agent`, `chat`)
but no `workflow.session`, `invoke_workflow` or `executor.process` span: the framework builds those graphs
itself and offers no place to attach the telemetry.

A stored workflow that lists its `nodes` leaves out message sends and edge groups, which are most of what the
framework would write. A workflow of three steps, two of them agent steps and one a function, keeps 13 spans of
the default 200: four for the run itself (the root run span, `workflow.session` and two `invoke_workflow <workflow name>`), four
for each agent step (its executor, the agent's child run, the agent and its chat call) and one for the function
step. A tool call adds a tool span and a further chat span. Raise `MaxSpansPerRun` for a long graph or a graph
with a way back.

A workflow you build in code is yours, so Tracon cannot add the telemetry to it. Call
`WithOpenTelemetry()` on the builder and its steps join the trace of the run; a graph that does
not call it writes nothing, as before:

```csharp
builder.AddWorkflow("triage", services =>
{
    var start = services.GetWorkflowFunction("classify");
    var finish = services.GetWorkflowFunction("route");

    return new WorkflowBuilder(start)
        .AddEdge(start, finish)
        .WithOutputFrom(finish)
        .WithName("triage")
        .WithOpenTelemetry(options =>
        {
            // Message sends and edge groups multiply the span count; leave them out unless you read them.
            options.DisableMessageSend = true;
            options.DisableEdgeGroupProcess = true;
        })
        .Build();
});
```

The trace listens to two sources: `Tracon` and the framework's own `Microsoft.Agents.AI.Workflows`,
the source `WithOpenTelemetry()` writes to when you pass none. Pass your own `ActivitySource` and the
spans go to that source instead, which the trace does not read.

#### Content and the two switches

Whether a span carries content is decided twice, by two different owners:

- **The ring that writes the span.** The Microsoft.Extensions.AI rings (chat, embeddings, image, speech)
  record message content only when `OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT` is `true`. The
  framework's workflow telemetry wrote executor input and output only when `EnableSensitiveData` was set on
  it; since Microsoft Agent Framework 1.28 it writes no workflow payload at all, and that option does
  nothing. Tracon sets neither. Whatever you choose here is what **your exporter** receives.
- **The Tracon store.** With `RecordSensitiveData=false` the store drops every content key before it
  keeps a span, whichever ring wrote it: any key that contains `message`, `prompt` or `completion`,
  `gen_ai.system_instructions`, `gen_ai.tool.call.arguments`, `gen_ai.tool.call.result`,
  `executor.input` and `executor.output`. `gen_ai.usage.input_tokens` and `gen_ai.usage.output_tokens`
  stay: the cost view reads them.

A stored trace therefore never holds the content keys the rings write while `RecordSensitiveData` is off,
even on a host whose exporter records everything. One channel stays open: a ring whose content switch is on also
copies the entries of a request's `AdditionalProperties` to tags under the names you chose, and the store cannot
know those names. Keep user data out of `AdditionalProperties` while the content switch of a ring is on.
If you wrap your own generator with `UseOpenTelemetry`, your exporter sees
two spans for each call: yours on your source, and Tracon's on `Tracon`. The trace store keeps only the
second.

## Control run recording

Run recording is the durable source for the console, event replay, tool history, and
run inspection:

```json
{
  "Tracon": {
    "RunRecording": {
      "Enabled": true,
      "RecordMessageDeltas": true,
      "WriteDeltasBehind": true,
      "RecordToolPayloads": true,
      "RecordCitationUrls": false,
      "RecordReasoningDeltas": false,
      "MaxPayloadLength": 8192,
      "RecordRunInput": true
    }
  }
}
```

| Setting | Default | Limit or consequence |
|---|---:|---|
| `RunRecording.Enabled` | `true` | When false, no run event is written |
| `RecordMessageDeltas` | `true` | Turning it off reduces write volume for streaming runs |
| `WriteDeltasBehind` | `true` | The stream does not wait for the store once for each chunk: chunks queue and are written in groups. A process that dies loses the chunks still queued (about one round trip of text, at most 1,024 chunks), and the store keeps the start of the reply. `false` writes each chunk before the stream continues. See [Streamed text is written behind the stream](/concepts/runs/#streamed-text-is-written-behind-the-stream) |
| `RecordToolPayloads` | `true` | Tool arguments and results can contain personal or secret data |
| `RecordCitationUrls` | `false` | A citation event writes the scheme and host of its source; `true` writes the whole address, which can hold a signed credential. User information is never written |
| `RecordReasoningDeltas` | `false` | Off unlike the other flags: reasoning output can run far longer than the answer and can restate input the answer never shows |
| `MaxPayloadLength` | 8,192 characters | Valid range is 0 through 1,048,576; `0` means no truncation |
| `RecordRunInput` | `true` | Required for run replay; input is not truncated by `MaxPayloadLength` |

Event-store failures are logged and then event writes stop for that run. The agent
run continues. A run-input write failure also leaves execution intact, but that run
cannot be replayed. This failure isolation prevents an observability outage from
becoming an agent outage. A registered [`IRunEventSink`](/concepts/runs/#observing-events-beyond-the-store)
is held to the same rule: a sink failure never stops the store write, and a store
failure never stops a sink from seeing the rest of the run.

Two events answer what an answer rested on. `tracon.citation` is written for each citation the model attached
to its answer, and `tracon.context` once for each run: it counts the messages of the first model request by the
source that added them (`External`, `ChatHistory`, `AIContextProvider`), so you can see that memory or a retrieval
provider added three messages the caller never sent. See [Citations and message sources](/concepts/runs/#citations-and-message-sources).

`RecordSensitiveData=false` does not redact run events, tool payloads, or saved run
input. It applies to the span store. Configure both sections and retention according to
the data that your agents process.

## Provider error text in logs

A provider that refuses a call says why, and Tracon keeps what it says, because an operator needs
that text. It reaches five loggers that write the exception with its inner exceptions:
`Microsoft.Extensions.AI.OpenTelemetryChatClient` (at `Warning`), `Tracon.ModelProvider`,
`Tracon.RunRecordingAgent`, `Tracon.AgentEndpoints` and `Tracon.OpenAICompat`. It also becomes the
status description of the `chat` span. With `RecordSensitiveData` on, the trace store keeps that
status description. The same holds for a tool that throws an exception other than a `TraconException`:
the exception's message is the `error.message` of the `execute_tool` span, so with the flag on the stored
trace and `GET /api/runs/{id}/trace` carry it, and with the flag off they do not. The model is told a fixed
sentence either way, a Responses answer carries that sentence in `function_call_output`, and the log keeps the full exception. A `TraconException` is different: its message
is a sentence written for the model, so the model reads it.

Some providers quote the key they refused inside that text. Tracon replaces the key of the call with
`[redacted]` in the log lines, in the span status, in the stored trace, in the run record and in the
response a caller reads. Which key that is depends on how the call was made:

- **A tenant's own key** (see [Per-tenant provider credentials](/concepts/governance/#per-tenant-provider-credentials-and-egress)).
- **The key the provider was set up with**, such as `UseOpenAI(apiKey)`, `UseAnthropic`, `UseGoogle`,
  `UseAzureOpenAI` and `UseOpenAICompatible`, whether you pass it in code or read it from configuration.
  Every provider Tracon ships reports its key. A provider you write reports its key by overriding
  `IModelProvider.SetupApiKeys` (see [A provider without a package](/guides/write-your-own-provider/#a-provider-without-a-package)).

The match is exact. It finds the key as it is sent (a key that ends in a line break is sent without
it), escaped for JSON and encoded for a URL. Everything else the provider wrote stays: the sentence,
the HTTP status, the exception types and the stack. The one change you may see in a structured log:
the `Tracon.ModelProvider` line of such a call carries the exception type `Tracon.MaskedFailureView`,
and the original type is the first word of the exception text.

The inner exception of the exception a failed call ends with is the same view (when every link of a
fallback chain has failed, the chain's exception holds the first failure, and the view is one level
down). A writer that walks inner exceptions property by property (an error tracker, Serilog.Exceptions) reads the type names, the
messages and the stacks with the key replaced, and reaches no frame that holds it. A call that has
no key to hide keeps the real inner exception. If your code catches a Tracon exception and tests
`ex.InnerException is HttpRequestException`, that test is `false` for a call that had a key.

```text
Incorrect API key provided: Bearer [redacted]. Find your key at the provider's console.
```

An image call is covered the same way: the key set up for OpenAI, Azure OpenAI or Google is replaced in the log and in the span of a failed image generation. The speech clients of OpenAI and Gemini report a failure that never carries the service's text.

What this does **not** cover:

| Not replaced | Why | What to do |
|---|---|---|
| A key a custom provider holds and does not report | Tracon replaces only the values it is told of. `SetupApiKeys` is empty by default, so a provider written before it existed keeps working and keeps quoting. | Override `SetupApiKeys` and return the key as you send it. |
| A token a provider fetches while it runs, such as the Entra token of Azure OpenAI `CredentialFactory` | It is short-lived, it is not a configured key, and `SetupApiKeys` names static keys. | Nothing: the token expires. |
| A part of the key that the provider quotes itself | The match is exact. It is not a pattern of keys. At the time of writing, OpenAI quotes the first eight and the last four characters of a refused key, and the Anthropic and Google answers quote no part of it. | Nothing: the provider chose to show that part. |
| A key shorter than eight characters | A value that short is also ordinary text. | Use the key the provider issued. |
| The error of a live voice provider | This call does not pass through the model pipeline, and this replacement was not measured on it. | Treat the log line of a failed live voice call as readable by anyone who reads the log. |

If a log reader must never see what a provider quoted (the partial key above, for example), filter all
five loggers. The first two carry nothing but the provider's detail. The other three also carry the run
id and the `ref` that an operator uses to find a failed run, so filtering them hides those too.
Filtering only the first two leaves the provider's text in the other three.

```json
{
  "Logging": {
    "LogLevel": {
      "Microsoft.Extensions.AI.OpenTelemetryChatClient": "Error",
      "Tracon.ModelProvider": "None",
      "Tracon.RunRecordingAgent": "None",
      "Tracon.AgentEndpoints": "None",
      "Tracon.OpenAICompat": "None"
    }
  }
}
```

This keeps the provider's text out of the log. It does not keep it out of the `chat` span status.

## Provider error text in the run record

A failed run records the status and the type of the failure, and not the provider's own words:

```text
The model provider request failed. Provider: 'google', fault: 'HttpRequestException' (HTTP 400).
```

That is enough to tell a spent quota from a missing model, and it is not enough to tell why a provider refused a
setting. The reason is in the log (see [Provider error text in logs](#provider-error-text-in-logs)), and a host that
keeps no log, or filters it, has to guess. `RecordProviderErrorText` puts the provider's words in the run record.

```json
{
  "Tracon": {
    "Observability": {
      "RecordProviderErrorText": true
    }
  }
}
```

With it on, the error message of a run that a provider rejected ends with the provider's sentence:

```text
The model provider request failed. Provider: 'google', fault: 'HttpRequestException' (HTTP 400). Provider said: "Thinking level minimal is not supported by this model."
```

The same text is `ProviderInvocationException.ProviderErrorText` for code that catches the failure. The exception's `Message` never
carries it.

What happens to the text before it is kept:

- The key of the call is replaced with `[redacted]` first, and then the text is cut, so a cut cannot leave half a key.
- The status line the SDK writes in front of the provider's sentence (`HTTP 400 (invalid_request_error: ...)`) is left out:
  the status and the code are properties of the exception already.
- Line breaks and other control characters become spaces, and at most 200 characters stay.
- A message with nothing left, such as an answer with an empty body, adds no text.
- The text is read only from a `4xx` answer of the provider. A refused connection, a name that did not resolve and a timeout
  carry the HTTP client's own words, and those name the address of the call (`Connection refused (10.0.0.5:11434)`). A `5xx`
  is written by a gateway or a proxy in front of the provider, and its body names what it could not reach
  (`upstream connect error ... 10.0.0.7:8080`). None of these adds text.
- A `401`, `403` or `407` adds no text either. The sentence that comes with a refused key can quote part of it (the OpenAI client
  library writes the first eight and the last four characters), and the replacement of the key matches the whole value only; see
  [what the replacement does not cover](#provider-error-text-in-logs). The setting is for the answer to a setting the provider
  rejected: a `400`, a `404`, a `409`, a `422`, and also a `429`.
- The run's error class and fingerprint of the built-in classifier are computed without the text, so the same fault with a
  different request id in the provider's words is one cluster. A classifier you register reads the whole message (see
  [Write your own error classifier](/guides/write-your-own-error-classifier/#the-text-of-a-provider-in-the-message)).

**The text goes everywhere the run record goes.** These show it: the run row, and so the runs API, the run page and the run
comparison; the run's events (the `RunFailed` event carries the same message); the workflow event stream, which sends the run's
events; the status of an MCP task when it is built from the run record (a poll that reaches another instance of the host; the instance that ran the call hands back the tool's own result, which names the sentence only); the `run.failed` webhook; an export of the run; the status description of
the `tracon.run` span that your exporter receives; and the retention and erasure rules of a run record. The key of the call is
the only value Tracon replaces. A provider that quotes part of the prompt, an internal address, a customer's text or a
credential that is not the call's own puts it in the record. Turn the setting on for a provider whose messages you have read,
and where the people and systems that read run records may read them. It is **off by default**.

These never carry it, and say what they said before: the error message of the job that ran the failed call (a queued run is a
job, and `jobs.error_message` is the job's), the error of a batch item (`job_items.error`), a webhook delivery's error, the error
frame of an agent stream, the HTTP problem response, and the error of an MCP tool call that answers at once. A batch item and a
job are records of the queue, not of the run, so they keep the sentence only even when the run they started has the text.

Like every setting of Tracon, `RecordProviderErrorText` is read when the host starts, and a change needs a restart. The setting
covers the model calls of every provider Tracon ships and the image calls of OpenAI, Azure OpenAI and Google.

## Add readiness and provider health

Register Tracon in ASP.NET Core health checks, then choose the route yourself:

```csharp
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

builder.Services.AddHealthChecks()
    .AddTraconHealthChecks(tags: ["ready"]);

var app = builder.Build();

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains("ready"),
});
```

The check performs a light storage connection probe. It does not spend model tokens.
It reads the cached model-provider health view:

| State | Meaning |
|---|---|
| `Healthy` | Storage is reachable, migrations are current, and no provider is known to be broken |
| `Degraded` | Storage works, but a provider circuit is open, more than one persistence provider is registered, no provider is registered at all, or every provider that was probed came back unhealthy |
| `Unhealthy` | Storage is unreachable or migrations are pending |

A provider that has not been probed yet is not a degradation, and the description
says so: `Healthy. No model provider has been probed yet`. The status reflects only
what is known to be wrong, so a correct installation reads green from its first
request and a real outage stands out against it.

Provider probes call the provider's model-list health surface, not a completion. A
provider that has no health implementation reports `Unknown`. Read the cache with
`GET /api/models/health`; add `?refresh=true` to request a fresh probe.

Health results are cached for 60 seconds by default. No background refresh timer runs
unless `Tracon:Health:BackgroundInterval` is set. Nothing else fills the cache — a
completion through the provider does not — so without one of those two the readiness
description keeps saying that nothing has been probed.

## Enable setup diagnostics deliberately

The setup report is not mapped by default:

```csharp
app.MapTracon("/tracon", options =>
{
    options.EnableDiagnosticsEndpoint = true;
    options.RequireRolePolicies = true;
});
```

`GET /api/diagnostics` reports selected storage, migration state, provider setup,
whether expected configuration keys resolve, and the run recording settings in force.
It never returns secret values. It performs a light SQL probe and does not run a
migration or call a model. The endpoint requires the Tracon Admin role when role
policies are registered.

The `runRecording` block is there for one question in particular: an event that was
never recorded looks exactly like one the model never produced. `RecordReasoningDeltas`
is off by default, and while it is off a model that returns reasoning content
streams it to the caller and records nothing, with no warning anywhere. Reading the
effective value is the difference between "the model did not think", "recording is
off" and "something is broken" — a distinction that otherwise costs real provider
calls to establish.

:::caution[Production caveat]
Tenant, agent, model, and version tags create time series. Review cardinality before
you retain them at high volume. Leave sensitive span tags off, reduce message-delta
recording when complete messages are sufficient, and set explicit retention for run
events, inputs, tool payloads, and traces. Protect the diagnostics endpoint even
though it hides secret values; topology and configuration-key names are still
operational information.
:::

## Troubleshooting

| Symptom | Check |
|---|---|
| No Tracon telemetry reaches the backend | Add both `TraconDiagnostics.ActivitySourceName` and `MeterName`; then verify the consumer exporter, endpoint, and sampler |
| A run exists but `/trace` returns `404` | Check `PersistSpans`, success sampling, failure override, retention, and that you used the root run ID |
| A trace is incomplete | Look for the one-per-run span-limit warning and raise `MaxSpansPerRun` only after checking memory cost |
| Run cost is absent | Confirm that the provider reported tokens and that the exact provider/model has a catalog or configured price |
| Replay says input is unavailable | Keep `RecordRunInput=true`; inspect logs for an input-store failure or retention deletion |
| The run succeeded but events stopped | Inspect the first run-store write error; Tracon disables later event writes for that run so execution can continue |
| A reasoning model's thinking never appears in recorded events | Set `RunRecording.RecordReasoningDeltas = true`; the live stream shows it either way, only recording is gated |
| A registered `IRunEventSink` stops receiving events partway through a run | Check the warning log for that sink's exception; it is disabled for the rest of that run only, other sinks and the store are unaffected |
| Readiness says no provider has been probed | Nothing probes on its own: call `/api/models/health?refresh=true` or set `Tracon:Health:BackgroundInterval` |
| Health is `Unhealthy` after deployment | Check database reachability and pending migrations before investigating providers |
| Quota gauges never appear | Enable `Observability.EnableQuotaUsageGauge` and confirm the meter is collected; the first collection after startup can be empty until the first background refresh completes |

## Read next

- [Runs and event recording](/concepts/runs/) — inspect recorded status, events, tokens, and recording limits.
- [Reliable runs](/guides/reliability/) — configure durable execution and understand recovery limits.
- [Production deployment](/guides/production/) — prepare migrations, replicas, health checks, and operational settings.
