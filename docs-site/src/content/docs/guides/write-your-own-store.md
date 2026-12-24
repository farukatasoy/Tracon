---
title: Write your own store
description: Implement IRunStore against your own persistence engine and prove it correct with the same contract suite the four shipped providers run.
---

:::note[Preview packages]
Tracon is published as `1.0.0-preview.13`. Use `--prerelease` for discovery or
pin the exact version for reproducible builds.
:::

The three built-in providers (`Tracon.PostgreSql`, `.SqlServer`, `.Sqlite`) cover
most deployments. When none of them fit — a document database, an existing
event-sourced system, a managed table service — `IRunStore` and the 37 other store
interfaces in `Tracon.Abstractions` (including `IRunInjectionStore`, backed by
`RunInjectionStoreContract`) are the extension point. This guide covers the
largest and most-documented one, `IRunStore`, using its behavior contract to verify
the result.

```bash
dotnet add package Tracon.Testing.Contracts.Xunit --prerelease
```

Add it to your **test** project only. It brings in `Tracon.Abstractions` and
nothing else from Tracon — no `Tracon.Core`, no SQL package, no ASP.NET Core.
xunit.v3 and Shouldly are ordinary dependencies: your test project's own xunit.v3
runner discovers the `[Fact]` methods the inherited contract class declares. The
package asks for xunit.v3 `3.2.2` or newer; it was run on xunit.v3 `4.0.2` with
`Microsoft.Testing.Extensions.TrxReport` `2.5.1`. On the .NET 10 SDK, xunit.v3 4
also needs `"test": { "runner": "Microsoft.Testing.Platform" }` in your `global.json`;
without it `dotnet test` stops with "Testing with VSTest target is no longer supported".

## Implement the interface

```csharp
public sealed class MyRunStore : IRunStore
{
    public ValueTask<RunRecord> StartRunAsync(RunStartInfo info, CancellationToken ct = default) { /* ... */ }
    public ValueTask AppendEventAsync(RunEvent runEvent, CancellationToken ct = default) { /* ... */ }
    public ValueTask<long?> GetLastEventSequenceAsync(Guid runId, CancellationToken ct = default) { /* ... */ }
    public ValueTask<bool> CompleteRunAsync(RunCompletion completion, CancellationToken ct = default) { /* ... */ }
    public ValueTask<RunRecord?> GetRunAsync(Guid runId, CancellationToken ct = default) { /* ... */ }
    public ValueTask<IReadOnlyList<RunRecord>> QueryRunsAsync(RunQuery query, CancellationToken ct = default) { /* ... */ }
    public ValueTask<IReadOnlyList<RunRecord>> ListLatestByLabelAsync(LatestRunQuery query, CancellationToken ct = default) { /* ... */ }
    public ValueTask<RunStatistics> GetStatisticsAsync(RunStatisticsQuery query, CancellationToken ct = default) { /* ... */ }
    public IAsyncEnumerable<RunEvent> ReadEventsAsync(Guid runId, long fromSequence = 0, CancellationToken ct = default) { /* ... */ }
    public ValueTask RecordToolInvocationAsync(ToolInvocationRecord invocation, CancellationToken ct = default) { /* ... */ }
    public ValueTask<bool> CompleteLateToolInvocationAsync(LateToolCompletion completion, CancellationToken ct = default) { /* ... */ }
    public ValueTask<IReadOnlyList<ToolInvocationRecord>> ListToolInvocationsAsync(Guid runId, CancellationToken ct = default) { /* ... */ }
    public ValueTask RecordNonTokenUsageAsync(NonTokenUsageRecord record, CancellationToken ct = default) { /* ... */ }
    public ValueTask<IReadOnlyList<NonTokenUsageRecord>> ListNonTokenUsageAsync(Guid runId, CancellationToken ct = default) { /* ... */ }
    public ValueTask<IReadOnlyList<ToolUsage>> GetToolUsageAsync(ToolUsageQuery query, CancellationToken ct = default) { /* ... */ }
    public ValueTask<IReadOnlyList<ExperimentVariantResult>> GetExperimentResultsAsync(ExperimentResultsQuery query, CancellationToken ct = default) { /* ... */ }
    public ValueTask<IReadOnlyList<TimeSeriesPoint>> GetTimeSeriesAsync(RunTimeSeriesQuery query, CancellationToken ct = default) { /* ... */ }
    public ValueTask UpdateRunCostAsync(Guid runId, RunCost? cost, string? tenantId, CancellationToken ct = default) { /* ... */ }
    public ValueTask<IReadOnlyList<RunCancellationRequest>> TouchHeartbeatAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct = default) { /* ... */ }
    public ValueTask<bool> RequestCancellationAsync(Guid runId, string tenantId, DateTimeOffset at, CancellationToken ct = default) { /* ... */ }
    public ValueTask<IReadOnlyList<RunRecord>> ClaimOrphanedRunsAsync(TimeSpan staleAfter, int max, CancellationToken ct = default) { /* ... */ }
}
```

Twenty-one methods, and twelve behavior axes the contract suite checks that a compiler
cannot:

| Axis | Rule |
|---|---|
| Idempotency | `StartRunAsync` is an UPSERT. A second call with the same `RunId` updates the row instead of opening a new one; `UserId`, `Labels`, `ContinuedFromRunId` and `Culture` are COALESCED (a `null` value on the call leaves the previous value in place), and the **returned** record reflects that COALESCE, not the raw call arguments. Workflow recovery depends on the link: it writes a continuation's row with `ContinuedFromRunId`, and the engine writes the same row again without it. The continuation after an approval decision, an automatic continuation and a replay read `Culture` back from the row, and `ClaimOrphanedRunsAsync` returns it for the continuation it queues |
| Tenant behavior | Three modes across the interface: **expected tenant** (`AppendEventAsync`, `CompleteRunAsync`, `UpdateRunCostAsync`, `RequestCancellationAsync` compare the call's tenant against the record's own, ignoring the ambient tenant), **ambient tenant** (the read methods filter by `ITenantContext` unless overridden), **tenant-independent** (`TouchHeartbeatAsync`, `ClaimOrphanedRunsAsync` are maintenance work that scans every tenant) |
| Thread safety | Registered as a singleton; must be safe under concurrent calls from unrelated runs and must not depend on a scoped service |
| Null / not-found semantics | `GetRunAsync` returns `null`; `ReadEventsAsync` returns an empty sequence; `AppendEventAsync` and `CompleteRunAsync` throw `TraconException` for a run that does not exist or belongs to another tenant than the expected one |
| Closed rows | The first close wins. `CompleteRunAsync` leaves a `Completed`, `Failed` or `Canceled` row as it is and returns `false`; it returns `true` only when it wrote the row, and the check must be part of the write, or two closers both say they closed the run. `StartRunAsync` leaves a `Canceled` row as it is (it writes nothing and returns the row, so the caller reads `Status == Canceled` and does not run), while a `Failed` or `Completed` row opens again for a retry. One `Canceled` row is not closed for good: one whose `Error.Type` is `interrupted` and whose `CancelRequestedAt` is `null`. Its worker stopped or lost the job's lease, and the job's next attempt opens it under the same id, so a start opens it, a close writes over it, and `RequestCancellationAsync` stamps it and returns `true`; the stamp closes it for good |
| Completion overrides | `CompleteRunAsync` may correct the model attribution a run started with: `RunCompletion.ModelId` and `RunCompletion.ModelProvider` each **overwrite** the stored value when set, and **leave it unchanged** when `null` — the common case, since only a `ModelBinding.Fallbacks` link answering makes a completion carry them. Persisting `ModelId` but forgetting `ModelProvider` costs the run its provider attribution silently, and the cost resolver then falls back to matching by model name alone |
| Non-token cost | What a run reports beyond tokens is a total of its own, never a term of the token cost. `CompleteRunAsync` stores `RunCompletion.NonTokenCost` on the run, and `RunRecord.NonTokenCost` and `TreeNonTokenCost` read it back: `null` means the run reported nothing and is never `0`, an item that carried no amount keeps its count in `UnsummedItemCount` with an `Amount` of `null`, and the tree total counts the run itself and every run below it once. `RecordNonTokenUsageAsync` writes an item at once, and when `NonTokenUsageRecord.TenantId` is set it writes only for a run of that tenant. `ListNonTokenUsageAsync` returns the run's own items, not its children's, in the order they were reported, and an empty list for a run that does not exist or belongs to another tenant |
| Promotion out of the queue | A run that waits in its process for a slot has a `Queued` row, and the job that carries it can be cancelled on another instance, which closes the row. `PromoteQueuedRunAsync` writes the same row as `StartRunAsync` (the same COALESCE, the same first heartbeat) only while the row still reads `Queued` or there is no row, and returns `false` and leaves the row as it is otherwise. The default implementation reads the row and then calls `StartRunAsync`, so a closure that lands between the two is overwritten; make the check part of your write to close that window |
| Cancellation requests | `RequestCancellationAsync` writes the request on a `Running` or `Queued` row of the expected tenant, or on a `Canceled` row its job continues (see *Closed rows*), and returns `true`; for a run that does not exist, belongs to another tenant or has ended it writes nothing and returns `false`. A second call keeps the **first** time (`RunRecord.CancelRequestedAt`) and still returns `true`. `TouchHeartbeatAsync` returns, in the same call that writes the heartbeat, a `RunCancellationRequest` for every id you were given whose row is still `Running` or `Queued` and carries a request, with the run's own tenant; the owner cancels the run, so return the same request on every call until the run ends. A second `StartRunAsync` must not clear the request |
| Event order | `RunEvent.Sequence` is assigned by the caller, not the store; events are append-only; `ReadEventsAsync`'s `fromSequence` is inclusive |
| Duplicate `Sequence` | A second `AppendEventAsync` call reusing a sequence number already written for that run is a caller error — reject it with `TraconException`, do not silently accept or silently drop it |
| Groups of events | `AppendEventsAsync` has a default implementation, so your store works without it; override it to write a group in one call (see below). The rules of `AppendEventAsync` hold for every event of the group |
| Events of several runs | `ReadEventsOfRunsAsync` has a default implementation that calls `ReadEventsAsync` for each run and filters in memory; override it to read a page of runs in one call. The answer is the same: the ambient tenant only, the runs in the order the query names them, each run's events in sequence order, and `Types` and `CustomTypes` both applied |

The full text lives on `IRunStore`'s own XML documentation — see [the API
reference](/api/tracon.irunstore/) for the exact wording each method carries.

### Write events in a group

Tracon writes a streamed reply [behind the stream](/concepts/runs/#streamed-text-is-written-behind-the-stream): the
text chunks of a run queue while the previous write is on its way and go to the store together. They arrive in one call
of `AppendEventsAsync`, a default interface method that calls `AppendEventAsync` for each event, in order, and stops at
the first failure. Your store needs nothing for that to work, and loses nothing: it pays one call for each chunk, as it
did before.

Override it when each call costs you a round trip or a connection. The contract:

- The events belong to **one run**, carry **one tenant**, and come in ascending `Sequence` order. The list is reused by
  the caller after the call returns, so read it during the call and do not keep it.
- Every rule of `AppendEventAsync` holds for each event: the expected tenant, the sequence number the caller assigned,
  `TraconException` for an unknown run, another tenant's run or a sequence number that is already written.
- Write the group **whole or not at all** if you can (one statement, one transaction). The default is not atomic: when
  it fails, the events before the failing one are written. Tracon treats a failed group as lost either way, turns
  recording off for the run and counts one loss, so a half-written group is a shorter stream and not a corrupt one.
- An empty list writes nothing and is not an error.

`RunStoreContract` checks all of it. A store that writes groups atomically says so by overriding
`AppendsEventGroupsAtomically` to return `true`, which turns on the scenarios that look for a half-written group; the
default is `false` so that a store that relies on the default implementation still passes. A store that checks the status
inside its `PromoteQueuedRunAsync` write says so the same way with `PromotesQueuedRunsAtomically`, which turns on the
scenario that races a closure against a promotion. A store that shares its database between nodes marks a run alive in
the write that makes it `Running`, with the database server's clock, and says so with `MarksAStartedRunAlive`: the
scenario that then opens a run an hour in the past and expects the first orphan scan to leave it alone runs against it.

## Prove it with the contract suite

```csharp
using Tracon.Testing.Contracts.Storage;

public sealed class MyRunStoreTests : RunStoreContract
{
    protected override ValueTask<IRunStore> CreateStoreAsync()
        => new(new MyRunStore(/* your dependencies */));
}
```

`dotnet test` now runs every scenario `RunStoreContract` defines: the idempotency and
duplicate-`Sequence` rules above, two-directional tenant isolation (a tenant reads its
own runs and never another tenant's), statistics aggregation computed *inside* the
store rather than by fetching rows into memory, tree totals across parent/child runs,
and error-cluster grouping. A method your store has not implemented yet makes the
inherited test **fail** with whatever exception that method throws — it does not fail
to compile, so an incomplete store is still a normal, greppable red build.

A store that reads its tenant from `ITenantContext` takes it from the suite: build the store in
`CreateStoreAsync` over `AmbientTenant`, and the suite switches the tenant on that object between calls.
A store you set up once per test class, such as one database schema per class, captures one context
object for all the tests. Keep a `MutableTenantContext` in the class fixture, build the store over it,
and call `UseAmbientTenant(fixture.Tenant)` first in `CreateStoreAsync`: the suite attaches to that
object and resets it to its first tenant, so a tenant one test left behind does not reach the next.
`samples/Tracon.Samples.FileRunStore.Tests` shows both shapes.

Two parts of `IRunStore` have a contract class of their own, derived the same way: `ToolInvocationContract`
for the tool-call records (it also checks that a measurement's provider and model survive
the round trip) and `NonTokenUsageContract` for `RecordNonTokenUsageAsync` and
`ListNonTokenUsageAsync`. `RunStoreContract` covers the snapshot that comes back on the run.

:::caution[Testing against a prerelease build]
If you point your project at a **prerelease** Tracon package that you built
yourself rather than one from nuget.org, give the run its own package cache:

```bash
NUGET_PACKAGES=$(mktemp -d) dotnet test
```

A prerelease version string can name different content over time. NuGet caches
by package id and version, so once `1.0.0-preview.13` is extracted into your
global cache, a later build carrying the same version is never re-read — your
store then compiles against the older contract and the contract suite reports
failures that do not exist in the package you just built.
:::

```mermaid
flowchart TD
    accTitle: How the contract suite verifies a custom store
    accDescr: A test class derives RunStoreContract and supplies a store instance. The base class runs idempotency, tenant isolation, event ordering, and statistics scenarios against it. A scenario that fails names the exact behavior axis that is wrong.
    IMPL["Your IRunStore implementation"] --> DERIVE["Test class : RunStoreContract<br/>CreateStoreAsync() returns it"]
    DERIVE --> RUN["dotnet test"]
    RUN --> IDEMP["Idempotency + duplicate Sequence"]
    RUN --> TENANT["Tenant isolation, both directions"]
    RUN --> STATS["Statistics computed in the store"]
    RUN --> TREE["Tree totals across parent/child runs"]
```

## Cancellation: the one promise every store makes

Every store contract in the package — not just `RunStoreContract` — asks the same
two questions about a `CancellationToken` that was **already cancelled** when the
call started:

| Scenario | What your store must do |
|---|---|
| `Canceled_token_throws_on_read` | Throw `OperationCanceledException` from a read |
| `Canceled_token_throws_on_write_and_leaves_no_trace` | Throw from a write **and** leave no record behind |

The second one is the one to design for. Throwing is not enough on its own: a check
placed after the work throws too, and the row is already written. The contract reads
the store back and requires it to be untouched, so the check belongs **before** the
work:

```csharp
public ValueTask<MyRecord> SaveAsync(MyRecord record, CancellationToken cancellationToken = default)
{
    ArgumentNullException.ThrowIfNull(record);
    cancellationToken.ThrowIfCancellationRequested();   // before the write, not after

    // ... write
}
```

A store built on ADO.NET usually satisfies this for free: `ExecuteReaderAsync(token)`
and `OpenAsync(token)` observe an already-cancelled token themselves. A store built on
in-process state, a file, or an HTTP client that does not take the token has to say so
in one line per method.

Two limits are deliberate. Cancellation **during** a call is not covered — it races,
so no deterministic scenario can assert where the work stopped. And the contract
exercises one read and one write per store rather than every method; that is enough
to prove the rule is implemented, not a substitute for applying it everywhere.

Your store's **own** timeout is not a cancellation, even when it arrives as one. An
HTTP client reports `HttpClient.Timeout` as `TaskCanceledException`; Tracon tells the
two apart by the token, not by the type. While the token it passed is not cancelled,
an `OperationCanceledException` from your store is a store failure and gets the same
treatment as any other: a recording write is dropped and counted, the run continues, a
job attempt is retried, and an HTTP endpoint answers its documented error. You do not
need to convert it yourself.

A method returning `IAsyncEnumerable<T>` is lazy: its body does not run until the
first step. `RunStoreContract` therefore asks that the **first** `MoveNextAsync`
throws, including on a run with no events at all — the case a store that only checks
the token between yields misses.

## Text your engine cannot hold

A model reply, a tool result, or a request body can carry the character U+0000, and
PostgreSQL cannot store it in a `text` or `jsonb` value. The suite expects a store to
accept it: keep it, or write U+FFFD in its place, but do not refuse the write and lose the
event, the job, or the schedule. Tracon's own SQL stores write U+FFFD (in a JSON text, the
escape `\u0000` becomes `\uFFFD`); the in-memory stores keep the value as it came.
`RunStoreContract.An_event_whose_text_holds_a_NUL_character_is_stored`,
`JobStoreContract.A_job_whose_payload_and_input_hold_a_NUL_character_is_stored` and
`JobScheduleStoreContract.A_schedule_whose_payload_holds_a_NUL_character_is_stored` check it.

## What the suite does not check

The same three things every store contract leaves to you, regardless of interface:

- **Performance at scale.** The suite proves correctness on a handful of records; it
  is not a load test.
- **Your own persistence engine's guarantees.** If your backing store does not offer
  atomic upserts, `StartRunAsync`'s idempotency requirement is your problem to solve,
  not something the contract can verify for you.
- **Wiring into `AddTracon()`.** The contract suite exercises the store directly.
  Registering it (`services.AddSingleton<IRunStore, MyRunStore>()`, called before or
  after `AddTracon()` — `TryAdd*` means your registration always wins) is a
  separate, ordinary DI step.

## Other store interfaces

`IRunStore` is the largest and most heavily documented seam, but the same package
ships a contract class for 35 of the other store interfaces in `Tracon.Abstractions` —
sessions, agent definitions, jobs, evals, experiments, webhooks, and more. Each follows
the same shape: derive the matching `*Contract` class, supply a store instance, run
`dotnet test`.

`IVectorSearchStore` has `VectorSearchStoreContract`, in the
`Tracon.Testing.Contracts.Knowledge` namespace: it is optional, so it is a family of its own
and a store coverage check does not ask for it. Derive it, return your store from
`CreateStoreAsync(dimensions)`, and check coverage with
`ContractCoverage.KnowledgeContracts`. It also runs against a `VectorData` connector through
`UseVectorDataKnowledgeStore()`'s store. Its `ListCollectionsAsync` returns only the
calling tenant's collections, ordered by name (ordinal), with each source counted once;
a collection whose last source was deleted is not listed.

Three have no contract yet: `IConversationBranchStore`, `IDataSubjectStore` and
`ITenantStore`. Implementing one of those is supported; you write your own tests for it.

An `IVectorSearchStore` that can rank by keywords as well overrides
`SupportsKeywordSearch` to return `true` (the default is `false`). Tracon then passes the
query text in `VectorSearchRequest.QueryText` when the host asks for
[hybrid search](/guides/knowledge/#hybrid-search). In that case your store (`VectorSearchStoreContract`
checks each point; override `SupportsMaxDistanceWithKeywordSearch` when your engine cannot
apply a maximum distance to the vector ranking alone, and refuse the combination):

- keeps the tenant and collection filter in **every** ranking it combines, not only in
  the final result;
- applies `MaxDistance` to the vector ranking only;
- returns a `Score` (larger is better) on every hit, ordered by descending score and then
  by ascending distance, and still fills `Distance` with the cosine distance;
- treats the text as data: it is what a user or a model typed, so it must never fail on
  punctuation or search-syntax characters, and a text with no words ranks by vector alone.

A store that wraps another one forwards `SupportsKeywordSearch`; the interface default
would otherwise report `false` for a store that supports it.

`IProviderFileStore` keeps the only record of the copies of
[attachments at model providers](/guides/multimodal/#keep-large-attachments-at-the-provider),
and `ProviderFileStoreContract` checks its rules: a claim of one key is atomic
and two collectors never take one row; a lease and an expiry are read from one
clock that every instance shares; a row is removed only when its copy is gone;
and no key, nor anything derived from one, is stored. The contract adds and
removes attachments through your attachment store, so your test class implements
`AddAttachmentAsync` and `RemoveAttachmentAsync`.

One contract asks for a diagnostic suppression. `AgentFileStoreContract` hands you
`AgentFileStore`, a Microsoft Agent Framework type that Microsoft marks experimental, so a test
class that derives from it reports `MAAI001` until you suppress it
(`#pragma warning disable MAAI001` around the class, or `<NoWarn>MAAI001</NoWarn>` in the test
project). No other contract class has this requirement.

`IJobStore`'s contract (`JobStoreContract`) also verifies lane behavior: `LeaseAsync`
takes a `JobLeaseRequest` whose `Lanes` it must honor (only a job from one of them, `null`
or an empty list applies no filter), and a retried job keeps its lane. See
[Background work](/guides/background-work/) for what a lane is and how a job's lane is
chosen.

Two more `IRunStore` and `IJobStore` rules carry
[workflow recovery](/concepts/workflows/#resume-an-interrupted-run-automatically), and
both contracts check them:

- **`ReportItemAsync` changes only a pending item.** A report for an item that
  already completed or failed changes nothing. A `Pending` report is a marker: it
  writes the item's run id before the run starts and counts nothing, so a job leased
  again after a crash finds the run its item was processing.
- **`RunQuery.ContinuedFromRunId` filters by the continued run**, within the query's
  tenant. Recovery walks a continuation chain forward with it.
- **`RunQuery.ErrorClass` and `RunQuery.StartedBefore` narrow the run list too.** A named class matches the runs that
  carry it. `RunErrorClass.Unknown` matches only `Failed` runs, including the ones with no class, and
  `GetStatisticsAsync` counts those runs as `Unknown` even when they carry no error, so the count and the list agree.
  `StartedBefore` is exclusive, like `StartedAfter`.
- **`RunQuery.Statuses` and `RunQuery.Labels` are lists the store honors whole.** A run matches `Statuses` when its
  status is any one of them, and an empty list or `null` is no filter. Each `RunLabelFilter` is a key, with the values it
  may have (`key IN (values)`; no values asks only for the key), and the filters are combined with AND. A key and a value
  are compared as exact text: letter case counts, trailing spaces count, and a key with a quote, a dot or a dollar sign in
  it is that text and not a path or a pattern. The limits (8 filters, 100 values, the label key and value lengths) are
  checked when the query object is built, so the store never sees a list it cannot answer.
- **`ListLatestByLabelAsync` has no default implementation, and the order of its steps is the contract.** Narrow the runs
  by the query's filters (tenant, agent, kind, user, root runs, the listed values of the key), keep the run with the newest
  `StartedAt` for each value of `LabelKey` (the larger `Id` wins a tie, compared as text: `Guid.ToString()` order, the first group of digits first; a database that orders its identifier type by its bytes, as SQL Server does, needs the text form in the `ORDER BY`), **then** apply `LatestStatuses` to the run you
  kept, and order the result by that run's `StartedAt`, newest first, for `Skip` and `Take`. The only default that is
  correct pages the whole history through `QueryRunsAsync` and groups it in memory, which is the cost the method exists to
  remove, so a store that does not implement it does not compile.

`IEvalStore` follows the run store's closed-row rule for eval runs, and `EvalStoreContract`
checks it:

- **A closed eval run is final.** `CompleteRunAsync` writes only a run that is still
  `Pending` or `Running` and returns `ValueTask<bool>`: `true` when this call closed the
  run, `false` when the run does not exist or was already `Completed`, `Failed` or
  `Cancelled`, in which case it writes nothing. The check must be part of the write: the
  job handler, the job worker and the job cancel endpoint can close the same run at the
  same moment, and exactly one of them may win. `MarkRunRunningAsync` also writes only an
  open run, so a cancelled run is never marked `Running` again.

`IWebhookStore` counts a delivery's failure once, and `WebhookStoreContract` checks it:

- **`RecordSubscriptionOutcomeAsync` takes the delivery id.** Keep the delivery whose failure
  the counter counted last with the subscription. A failure of that same delivery is the
  delivery job writing it again after a lost answer: change nothing (the update time
  included) and answer `false`. A success sets the counter to zero and keeps the remembered
  delivery; `SaveSubscriptionAsync` keeps it too, and reads do not report it. Reject
  `Guid.Empty`. Read and write the remembered delivery in the same atomic step as the counter,
  or two concurrent repeats both count.
- **`TryReopenDeliveryAsync` is one conditional write.** It makes a `Failed` or `Dropped`
  delivery of the given tenant `Pending`, changes nothing else, and answers `true` to exactly one
  of several concurrent callers; any other status, another tenant's delivery and an unknown id
  answer `false`. In SQL it is one `UPDATE` whose `WHERE` names the tenant and both statuses. A
  store that reads the status and then writes it lets two requests each queue the delivery.

Two more rules carry the
[per-tenant workflow limit](/guides/background-work/#limit-workflow-runs-per-tenant):

- **`IJobStore.LeaseAsync` honors `JobLeaseRequest.TenantCaps`.** The request carries a list
  of ceilings, each a set of handler keys and a number. A ready job whose handler key is in
  one ceiling is skipped while its tenant already holds that ceiling's `MaxLeasedPerTenant`
  live leases on the keys of that ceiling (an expired lease does not count); the oldest job
  that is still eligible is leased instead. Count each ceiling by itself: a lease on a key of
  one ceiling is not a lease under another, and a job whose key no ceiling names is never
  skipped. With no ceiling (`null` or an empty list) the oldest ready job is leased whichever
  tenant owns it. The count may be read without a lock. Refuse with `ArgumentException`, and
  lease nothing, a ceiling that is `null`, names no key, names a blank key or allows fewer than
  one job, and a request in which two ceilings name the same key, compared without regard to
  letter case (a SQL database may do the same); a key a ceiling names twice, in any letter
  case, counts once.
- **Lease durations have one range, and a store refuses what is outside it.**
  `ISingletonLeaseStore.TryAcquireAsync` and `RenewAsync` (`duration`), `IJobStore.LeaseAsync`
  (`JobLeaseRequest.LeaseDuration`) and `RenewLeaseAsync` (`leaseDuration`) and
  `IRunStore.ClaimOrphanedRunsAsync` (`staleAfter`) take a duration from **1 millisecond to
  `2147483647000` milliseconds** (a little over 68 years). Anything else throws
  `ArgumentOutOfRangeException`, before the cancellation token is looked at and before any
  row is written: zero or less would be a lease that is over at once (or, for `staleAfter`,
  a run that is beating called orphaned), `Timeout.InfiniteTimeSpan` is minus one
  millisecond and not "never", and the upper limit is the one SQL Server's `DATEADD` reaches.
  `IJobStore.ReleaseForRetryAsync` takes a `retryAfter` that is `null` or from zero to the
  same maximum; a negative delay is refused, not read as "at once". `SingletonLeaseStoreContract`,
  `JobStoreContract` and `RunStoreContract` check each of these with the same values, the two
  ends of the range included.
- **`IJobStore` fences every write that needs the lease.** `RenewLeaseAsync`,
  `MarkRunningAsync`, `CompleteAsync`, `ReleaseForRetryAsync` and `ReleaseInterruptedAsync`
  take a `JobLease` (the job, the owner and the attempt that `LeaseAsync` returned) and
  change the job only while its lease is exactly that one, in the `Leased` or `Running`
  status. Otherwise they return `false` and change nothing. Check and write in **one**
  statement: a store that reads the lease first and writes after leaves a window in which a
  worker that stalled past its lease closes the attempt of the worker that took the job over.
  Compare the attempt as well as the owner, because a worker keeps its owner when it leases a
  job again. Cancelling a job clears its lease, so a cancelled job answers `false` to all five.
  `JobStoreContract` checks the owner, the attempt, the status and a cancelled job. It cannot prove
  that check and write are one step, so keep them in one statement.
- **`IJobStore.ReleaseInterruptedAsync` gives an attempt back.** It returns the job to
  `Pending` and clears its lease like `ReleaseForRetryAsync`, and it also lowers
  `JobRecord.Attempt` by one, never below zero. It leaves `ScheduledFor` and the last
  `ErrorMessage` as they are, so the job keeps its place in the queue and the next lease counts
  the same attempt again. The worker calls it for one case only: the host is stopping and the
  job's handler threw `JobInterruptedException` to say it had not begun its work. Every
  other way a job comes back (a failed attempt, a lease that runs out) keeps the attempt it
  counted: a job limited to one attempt is never run twice after a crash. The attempt number is
  therefore no longer strictly increasing: a lease taken after the call carries the number the
  one given back had, so tell two leases apart by owner and attempt together, never by "an older
  attempt has a smaller number". No migration is
  needed; the attempt is an existing column. Add the method to a store you wrote before this
  member existed, and run `JobStoreContract` against it.
- **`IRunStore` marks and closes a `Queued` row that has a heartbeat.**
  `TouchHeartbeatAsync` writes `Running` and `Queued` rows, and `ClaimOrphanedRunsAsync`
  closes a `Queued` row whose heartbeat is stale as `Failed` (`orphaned`). A `Queued`
  row that never sent a heartbeat belongs to the job queue and is never closed by it.
  A second `StartRunAsync` leaves the heartbeat as it was. `TouchHeartbeatAsync` takes no time:
  the store marks the row with its own clock. `ClaimOrphanedRunsAsync` takes an age
  (`staleAfter`), not an instant: a store whose database is shared between nodes stamps the heartbeat
  and measures that age with one clock, the database server's, so a node whose own clock is ahead
  cannot close a run that is beating. Such a store also marks a run as alive when it starts running
  (`StartRunAsync` with `RunStatus.Running`), with the same clock, so a run is never aged by the
  `StartedAt` of a node whose clock is behind before its first beat; a `Queued` run is marked
  when it starts running. `RunStoreContract` lets a short age pass in real time, because
  such a store cannot backdate a heartbeat.
- **`IRunStore` carries cancellation requests across instances.**
  `RequestCancellationAsync` records a request on the row and `TouchHeartbeatAsync` hands it
  to the instance that owns the run. A store that returns an empty list from
  `TouchHeartbeatAsync` still compiles and passes most scenarios, but a cancel that reached
  another instance is then never delivered; `RunStoreContract` checks both members.

`ISessionStore`'s contract (`SessionStoreContract`) checks four rules. Two of them make
per-user [session ownership](/concepts/sessions/#session-ownership) work, and all four are
easy to miss in a custom store because everything else keeps passing without them:

- **A session is keyed by the tenant and the identifier.** Two tenants can hold the same
  identifier, and each one's `GetAsync`, `SaveAsync`, `DeleteAsync` and `QueryAsync` reach
  only its own record. The OpenAI-compatible and voice endpoints rely on it: for the caller
  an identifier that only another tenant holds is an unused one, and the first turn opens a
  session under it. A store keyed by the identifier alone overwrites the other tenant's
  session instead. The endpoints refuse a record that carries another tenant's `TenantId`,
  but that is a backstop, not a substitute for the key. `ISessionStore` has no member that
  looks across tenants.

- **An identifier is compared by its characters, letter case included.** `Session-A` and `session-a` are
  two sessions. The client chooses the identifier, so a store whose comparison ignores case
  (SQL Server's default collation, a case-insensitive Redis key scheme, a `LOWER()` index) writes
  the second session over the first one without a sign, and a read by either spelling returns
  the other's state. `SessionStoreContract` saves both spellings and reads each back. The same
  holds for every key a client chooses: an idempotency key
  (`IdempotencyStoreContract.Keys_that_differ_only_in_case_are_two_reservations`), a file path
  (`AgentFileStoreContract.Paths_that_differ_only_in_case_are_two_files`), a workflow
  checkpoint and session id, a run score's author, message id and name, and a rate-limit
  partition key. So does the name of a definition: an agent, a workflow, a skill, a schedule and
  the other definitions each have a contract test that saves `Support` and `support` and expects
  two records, and so does the agent name on a run or a session. The identity of a user is such a
  key too: `SessionStoreContract.Owners_that_differ_only_in_letter_case_are_two_owners` and
  `RunStoreContract.Users_that_differ_only_in_letter_case_are_two_users` save `Alice` and `alice` and expect two
  owners and two users in the lists and the breakdown, and
  `RunStoreContract.Experiment_results_of_variants_that_differ_only_in_case_are_listed_apart` does the same for
  the name of an experiment variant. Compare them ordinally; do not fold them to lower case, because the identifier
  you return has to be the one that was written. The shipped SQL Server store does not tell
  `abc` from `abc ` (that engine ignores trailing spaces in every collation); the contract does
  not test it, and your store may keep the two apart.

- **The tenant is the one identifier that is not compared by its characters, and it has a closed
  alphabet.** A tenant is made of the ASCII letters, the digits, `_`, `.` and `-`, and nothing else:
  `AmbientTenantScope.Normalize` throws an `ArgumentException` for any other character, because an
  engine that compares text by a collation may join two other spellings into one tenant (SQL Server
  treats a composed accented letter and its decomposed form as equal, and a full-width letter as
  its plain one). `TenantIsolationContract.Tenant_identifiers_outside_the_allowed_characters_are_refused`
  hands your store such a tenant and expects the same exception on a write and on every read, with
  nothing written. `AmbientTenantScope.TryNormalize` answers the same question without throwing, for
  the code that holds a client's text. `Acme`, `acme` and
  `ACME` are one tenant, and the folded form is `acme`. Pass every tenant you write, query or
  delete with through `AmbientTenantScope.Normalize`, whichever way it reaches the store: as a
  parameter, through `ITenantContext`, or inside a record. Store the folded value, compare it with
  a bare `=`, and return it in the records you read back. Do not reach the same result with a
  case-insensitive collation, comparer or `LOWER()` index: each engine behaves differently, and the
  primary key would then differ too. `TenantIsolationContract` writes a record under one spelling and
  reads, lists and deletes it under another, in both directions, so every store contract in the
  suite checks it. `SessionStoreContract` and `RunStoreContract` also read the record back and
  expect the folded `TenantId`; the endpoints compare it with the request's tenant as ordinal
  text.

- **`SessionQuery.OwnerId` filters before `Skip`/`Take`.** The contract seeds five
  owned and five unowned sessions with the unowned ones newest, then asks for
  `Take = 3`. A store that pages first and filters the page afterwards returns fewer
  than three rows — and the gaps let a caller count how many sessions other users
  hold. A row with a `null` owner matches no owner filter at all: an unowned session
  is nobody's, not everybody's.
- **A write that carries no owner does not clear one already stored.** A session is
  written more than once, and a later write can come from a background worker with no
  request behind it. The three shipped SQL stores `COALESCE` the column for exactly
  this reason. Without the rule, a session silently drops out of its owner's list on
  the second write while every first-write test stays green.

A store that ignores `OwnerId` still compiles and still runs — session ownership just
never works on it. Running `SessionStoreContract` is what makes that visible.

`IWorkflowDefinitionStore` keeps the [version history](/concepts/workflows/#versions-rollback-and-pinning-an-agent-step)
of a stored workflow, so it has three members beside the record-level ones:
`GetVersionAsync`, `ListVersionsAsync` and `RollbackAsync`. A store written against an
earlier preview does not compile until it adds them. `WorkflowDefinitionStoreContract`
runs the history scenarios, and three rules are easy to miss:

- **A version number is an identity.** A run records the version it was compiled from, so
  one number must never name two contents. The history outlives the workflow's row:
  deleting a workflow keeps its versions, and the next save continues from the highest
  number ever written.
- **A save writes the current row and its history entry together.** A failed history
  write must leave the current definition as it was. The contract proves this only for a
  store that overrides its raw-history hooks (`SupportsRawHistory`).
- **A rollback appends.** It writes the old content as a new version and never rewrites an
  entry; concurrent saves still get distinct numbers.

`IJobStore` carries one aggregate method alongside the record-level ones.
`GetQueueDepthAsync` counts outstanding jobs grouped by lane and status, the way
`IRunStore.GetStatisticsAsync` sits on the run store rather than in an interface of
its own. Three rules the contract checks, and that a custom store has to honor:

- Count **only** the open statuses — `Pending`, `Leased`, and `Running`. A terminal
  job is counted by `tracon.job.executions` when it finishes, so scanning for it
  here would tie the query's cost to the queue's whole history.
- Omit a lane/status pair with no open jobs rather than reporting it as zero.
- Take **no tenant argument and apply no tenant filter**. Like `LeaseAsync`, this is
  a question about the worker pool, which leases across every tenant. The shipped SQL
  stores answer it from the same partial index that backs leasing.

## Count rate limits somewhere else

`IRateLimitCounterStore` is the smallest store interface: one method that counts and one optional
method that removes. It is the counter behind
`Tracon:RateLimit:Scope = Deployment`, and each SQL provider already registers an implementation
that counts in its own database. Write your own when you want the counter elsewhere, in Redis for
example, or when the rate limit database write is too slow for your traffic.

```csharp
public sealed class RedisRateLimitCounterStore(IDatabase redis) : IRateLimitCounterStore
{
    // One hash for each partition holds the window (w) and the count (c). The script runs atomically, restarts the
    // count when the caller's window is later, counts in the stored window when it is earlier, and keeps the key for
    // a day: longer than any window you configure, so a key never expires inside a window.
    private const string Script = """
        local w = tonumber(redis.call('HGET', KEYS[1], 'w'))
        local c
        if w == nil or tonumber(ARGV[1]) > w then
          w = tonumber(ARGV[1])
          redis.call('HSET', KEYS[1], 'w', ARGV[1], 'c', 1)
          c = 1
        else
          c = redis.call('HINCRBY', KEYS[1], 'c', 1)
        end
        redis.call('PEXPIRE', KEYS[1], 86400000)
        return { w, c }
        """;

    public async ValueTask<RateLimitWindowCount> IncrementAsync(
        string partitionKey, DateTimeOffset windowStart, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();   // before the write, as for every store

        var result = (long[])(await redis.ScriptEvaluateAsync(
            Script,
            [(RedisKey)("tracon:rl:" + partitionKey)],
            [(RedisValue)windowStart.ToUnixTimeMilliseconds()]))!;

        return new RateLimitWindowCount { WindowStart = DateTimeOffset.FromUnixTimeMilliseconds(result[0]), Count = result[1] };
    }
}
```

Tracon owns the algorithm — it aligns the window, compares the count with `PermitLimit` and computes
`Retry-After` — so the store only counts. The rules the contract suite checks:

| Rule | Why |
|---|---|
| The count is atomic | Two instances that increment at the same moment must both be counted. A read followed by a write loses increments under load, and a limit that loses increments admits more than it promises. `RateLimitCounterStoreContract` increments one partition from 64 callers at once and requires 64 different counts |
| A later window restarts the count at one | The window Tracon passes moves forward every `Window`. The sketch above gets this from the key; a store that keeps one row for each partition must reset it |
| An earlier window is counted in the stored one | An instance with a slow clock passes a window that has ended. The store must not move back to it: return the stored window and its count. The contract checks it, so keep one record for each partition, as the sketch does, and not one key for each window |
| A record outlives its window | A record that expires inside a window restarts the count and lifts the limit for the rest of that window. Tracon does not pass the window length, so choose an expiry longer than the longest `Window` you configure (the inbound trigger limit uses one minute) |
| A store that keeps rows removes the ones that are over | A Redis key expires by itself, as the sketch above lets it. A store that keeps a row for each partition (a SQL table) implements `RemoveEndedWindowsAsync`: Tracon calls it about once per longest `Window`, with the moment before which no window can still be open, and the store deletes every counter whose stored window started **strictly before** it and returns how many. The partition key carries the tenant, and an installation that accepts any tenant identifier lets a caller make up partitions: without the removal the table keeps a row for each. The default removes nothing, so a store written before this method existed keeps working. The contract suite runs its removal scenarios when your test class overrides `RemovesEndedWindows` to `true` |
| The call has a limit of its own | Tracon waits for the store, with the request's token only. A store that can hang (a network call) must bound its own wait, so the instance falls back to its own limit instead of waiting for the client to leave |
| The partition key is opaque | Tracon builds it (`endpoint:tracon:tenant:acme`, `endpoint:agui:global`, `trigger:<id>`). Do not parse it, change it, cut it short or fold its letter case: two keys that differ only in case are two counters |
| A failure throws | Tracon catches it, counts it on `tracon.rate_limit.store_failures` and applies the instance's own limit for that request. Do not swallow it and return a count |

Register the store with `services.AddSingleton<IRateLimitCounterStore, RedisRateLimitCounterStore>()`
(your registration wins over the provider's), then prove it:

```csharp
public sealed class RedisRateLimitCounterStoreTests : RateLimitCounterStoreContract
{
    protected override ValueTask<IRateLimitCounterStore> CreateStoreAsync()
        => new(new RedisRateLimitCounterStore(/* your connection */));
}
```

## Read next

- [Persistence](/getting-started/persistence/) — the three shipped providers, for
  comparison
- [Runs and recording](/concepts/runs/) — what `IRunStore` records and why
- [Reference: every public type](/api/) — generated from the shipped XML documentation
