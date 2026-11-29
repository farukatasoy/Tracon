---
title: Write your own job handler
description: Implement a safe IJobHandler for the durable job queue and verify it with Tracon's executable contract suite.
---

:::note[Preview packages]
Tracon is published as `1.0.0-preview.12`. Use `--prerelease` for discovery or
pin the exact version for reproducible builds.
:::

`IJobHandler` executes a durable job under one **handler key** — a stable
string such as `contoso.nightly-report`. The key is the job's identity: it is
both how the job is classified and how the background worker picks the handler
that runs it. Tracon's own handlers live under the reserved `tracon.`
prefix; you pick a prefix of your own.

```csharp
public sealed class NightlyReportJobHandler(ILogger<NightlyReportJobHandler>? logger = null) : IJobHandler
{
    public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        foreach (var item in context.Items)
        {
            // context.Items is UNFILTERED: a retry hands back items an
            // earlier, now-dead attempt already finished. Skip them.
            if (item.Status != JobItemStatus.Pending)
            {
                continue;
            }

            if (await context.IsCancelledAsync(cancellationToken))
            {
                break;
            }

            logger?.LogInformation("Nightly report generated for '{Subject}'.", item.Input);

            await context.ReportItemAsync(
                new JobItemResult { JobId = context.Job.Id, Seq = item.Seq, Status = JobItemStatus.Completed },
                cancellationToken);
        }
    }
}
```

Register it with the key it answers to:

```csharp
tracon.AddJobHandler<NightlyReportJobHandler>("contoso.nightly-report");
```

`tracon` is the chain `builder.AddTracon()` returns. The worker looks the key up by exact
match, so **the order of the calls on the chain** never decides which handler
runs, and no handler can shadow another. The handler is registered *scoped*
and resolved from a fresh scope for every execution, so it may take scoped
dependencies in its constructor: two jobs running in parallel, and two attempts
of the same job, never share an instance.

```mermaid
flowchart TD
    accTitle: How a job finds its handler
    accDescr: A registration adds a key and a handler type to the registry, which rejects a duplicate key, a reserved key and a malformed key at host start. When the worker leases a job it looks the job's handler key up in that registry; an unregistered key fails the job with a stable error code, and a registered one opens a fresh dependency-injection scope, resolves the handler from it and runs it.
    REG["AddJobHandler&lt;T&gt;(&quot;contoso.nightly-report&quot;)"] --> MAP["Handler registry:<br/>key to type"]
    MAP --> CHECK{"Duplicate, reserved,<br/>or malformed key?"}
    CHECK -- yes --> STOP["Host does not start"]
    CHECK -- no --> READY["Ready"]
    READY --> LEASE["Worker leases a job"]
    LEASE --> LOOK{"Is job.handlerKey<br/>in the registry?"}
    LOOK -- no --> FAIL["Job fails with<br/>UnknownHandlerKey"]
    LOOK -- yes --> SCOPE["New DI scope per execution"]
    SCOPE --> RUN["ExecuteAsync"]
    RUN --> DISPOSE["Scope disposed"]
```

Three mistakes stop the host from starting rather than failing quietly later:

- **Two handlers under one key.** A key identifies exactly one handler.
- **A key inside the `tracon.` namespace.** That prefix is reserved.
- **A malformed key.** 1-128 characters: lowercase ASCII letters, digits,
  `.`, `_`, or `-`, starting with a letter or digit. Uppercase is rejected
  rather than normalized, so one key can never become two.

## Queue work for your handler

`IJobDispatcher` is the supported way to create a job from your own code. It
fills in the identifier, status and timestamps, and refuses a key no handler
serves:

```csharp
public sealed class ReportScheduler(IJobDispatcher jobs)
{
    public ValueTask<JobRecord> QueueNightlyAsync(string tenantId, IReadOnlyList<string> customers)
        => jobs.EnqueueAsync(new JobRequest
        {
            TenantId = tenantId,
            HandlerKey = "contoso.nightly-report",
            TargetName = "nightly-report",
            Items = customers,
            MaxDuration = TimeSpan.FromMinutes(30), // optional: each attempt's time limit
        });
}
```

If a job is somehow queued for a key nobody registered — a stale row, a
mistyped key — the worker fails that job with the stable code
`JobErrorCodes.UnknownHandlerKey` instead of leaving it in the queue forever.
The raw key is written to the log, not to the job's `errorMessage`: that field
is read back over HTTP, and an unregistered key may have come from an
untrusted source.

:::note[Scheduling from outside is opt-in]
`PUT /api/schedules/{name}` accepts only the keys listed in
`TraconSchedulingOptions.HttpSchedulableHandlerKeys`, which defaults to
Tracon's own built-in keys. A handler key is a dispatch identity, so an
unrestricted endpoint would turn every registered handler — including internal
ones you registered for your own background work — into an externally callable
surface. Name your key there only when you want it schedulable over HTTP.

A non-empty list **replaces** that default rather than extending it, so an
allow-list can also narrow the surface. To keep the built-in keys as well, name
them alongside your own:

```csharp
tracon.UseScheduling(options =>
{
    foreach (var key in JobHandlerKeys.BuiltIn)
    {
        options.HttpSchedulableHandlerKeys.Add(key);
    }

    options.HttpSchedulableHandlerKeys.Add("contoso.nightly-report");
});
```
:::

## Runtime contract

**Execution is at-least-once, not exactly-once.** The same job — the same
`JobContext.Job`, with the SAME item list — can reach `ExecuteAsync` more than
once: a thrown exception is retried up to the job's attempt limit
(`JobRetryException.RetryAfter` controls the delay, from zero to a little over 68 years: the
worker brings a negative delay to "at once" and a longer one to the maximum, and writes a
warning to the log; an exception that names no delay waits as
[`Scheduling:RetryDelay`](#wait-before-the-next-attempt) says), and a worker that
crashes, or whose lease lapses, lets another worker (or the same one, on its
next poll) re-lease the job and call `ExecuteAsync` again from scratch.
Neither path resets item progress. A store error after `ExecuteAsync` has
returned is not a handler failure: the worker tries the write of the outcome
again while it still holds the lease, and does not call the handler again for
it.

**A running handler is never interrupted by its lease running out.** The worker
renews the lease on a timer for as long as `ExecuteAsync` has not returned; only a
lease the store takes away stops the handler (see the table below). A job is
bounded only by a time limit you give it: `JobRequest.MaxDuration` for one job,
or `Tracon:Scheduling:MaxDurationByHandlerKey` for every job of a handler key
(the job's own value wins; no value means no limit). The limit applies to each
attempt.

**The `CancellationToken` you receive is cancelled for four reasons**, and the
worker decides the outcome from the reason, not from the exception your
handler throws:

| Reason | When | Outcome |
|---|---|---|
| The worker stops | Host shutdown | The job is left to its lease and is leased again when the lease runs out, and that lease counts as an attempt. A handler that returns normally completes the job; one that throws `JobInterruptedException` hands its attempt back ([below](#stop-with-the-host)) |
| The job is cancelled | `POST /api/jobs/{id}/cancel`, read every `PollInterval` (10 seconds by default) | The job stays `Cancelled`, with no error |
| The worker loses the lease | The store refused a renewal because another worker leased the job after the lease lapsed, or renewals kept failing, or one renewal did not answer, until the worker could no longer prove it holds the lease | Nothing is written for this attempt, whatever the handler does next: the job belongs to the worker that took it over, and that worker completes it or returns it to the queue |
| The time limit passes | The attempt ran longer than its limit | The attempt fails with `tracon.job.max-duration-exceeded`; the job is leased again while attempts are left |

A handler that returns normally after its token was cancelled (except for a
lost lease, above) completes the job: the work it did stands. A lost lease
stops the record from changing, not the handler from having run: a call the
handler already made to an external system is not undone, so keep side effects
idempotent. A handler that ignores its token is waited for,
and keeps its worker slot (which counts against `MaxConcurrentJobs`, default 2)
until it returns. Pass the token to every call the handler makes.

`JobContext.Items` reflects that: it carries **every** item, not only the
`Pending` ones. On a retry, items already `Completed` or `Failed` from an
earlier attempt are present too. A handler with a side effect (an email, a
payment, a call to an external system) must therefore either be idempotent on
its own, or — the pattern every built-in handler uses, shown above — check
`JobItemRecord.Status` and skip anything that is not `Pending`.

`IsCancelledAsync` reflects a `POST /api/jobs/{id}/cancel` request at the moment
you ask; check it between items so a canceled job stops before its next item
even when the token has not fallen yet. `ReportItemAsync` must be called for every item the
handler actually processes — it updates the item's persisted status and the
job's `doneItems`/`failedItems` counters, which the job list and detail
endpoints read.

A handler that throws is retried by the worker itself; there is no need to
catch and report a job-level failure by hand. Report per-item failures with
`JobItemStatus.Failed` and continue the loop instead, if a single bad input
should not stop the rest of the batch — a batch with both successful and
failed items still completes as `Completed`, and only a batch where every
item failed completes as `Failed`. Keep the `ReportItemAsync` call outside the
`try` that guards the item's own work: inside it, a store error while reporting
a finished item is caught as that item's failure, and work that succeeded is
recorded as `Failed`.

## Stop with the host

A host that stops is not a crash, and the three things a handler can do when its token falls for that
reason end three ways:

| The handler | The job |
|---|---|
| Returns normally (it finished, or it ignored the token and ran to the end) | `Completed`. The worker writes the completion even though the stop already cancelled the token. Each store call of that write is given at most four seconds and is tried once (the worker makes at most five such calls), so a store that does not answer delays the stop by at most about twenty seconds, inside the host's default shutdown timeout of thirty. A write that fails leaves the job `Running` to its lease. **Returning claims the work is done**: a handler that catches `OperationCanceledException` and returns because it could not finish completes its job, where it used to leave the job to run again. If you could not finish, rethrow the cancellation or throw `JobInterruptedException` |
| Throws `JobInterruptedException` | Back in the queue as `Pending`, with the attempt its lease counted given back: the next worker leases it with the same `attempt`. Use it when you know you had not begun the work, for example the token was already cancelled before your first call out |
| Throws anything else, including `OperationCanceledException` | Left `Running` to its lease. The lease that runs out counts as an attempt, because you may have done work with a side effect |

```csharp
public sealed class ChargeJobHandler(IPaymentGateway payments) : IJobHandler
{
    public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping and this attempt has paid for nothing yet.
            throw new JobInterruptedException();
        }

        await payments.ChargeAsync(context.Job.TargetName, cancellationToken);
    }
}

// Your own service: the call out that cannot be taken back.
public interface IPaymentGateway
{
    ValueTask ChargeAsync(string orderId, CancellationToken cancellationToken);
}
```

The worker never gives an attempt back on its own. A job limited to one attempt (a paid or side-effecting
job: `MaxAttempts` of `1`) is never run twice after a crash, and the worker cannot tell a handler that had
begun its work from one that had not. Only the handler knows, so only its `JobInterruptedException` gives
the attempt back, and only while the worker is stopping: thrown at any other time it is an ordinary failed
attempt and the worker writes a warning to the log. If the store cannot be reached when the worker tries to
give the attempt back, the job stays `Running` and the old rule applies.

A stop that lands between the lease and the call of your handler (while the worker marks the job
running, reads its items, opens the tenant scope or builds your handler) is not covered: the handler
never ran and had no chance to say so, and the attempt is kept.

A stop that comes through `Tracon:Drain` is gentler still. The drain waits for the jobs the worker is
running, yours included, while their tokens are live, so a handler that finishes in time completes its job
without any of the above. See [Wait for in-flight runs and running jobs before the process stops](/guides/reliability/#wait-for-in-flight-runs-and-running-jobs-before-the-process-stops).

## End the job for good when another attempt cannot succeed

Whatever your handler throws counts as a failed attempt, and the worker leases the job again until its
attempts are spent. That is right for a network error and wrong for a rule of your own that cannot
change between attempts: the order the job is about does not exist, the input is malformed. Each repeat
pays for the work in front of that check again. Throw `JobPermanentFailureException` there:

```csharp
public sealed class OrderJobHandler(IOrderLookup orders) : IJobHandler
{
    public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        if (!await orders.ExistsAsync(context.Job.TargetName, cancellationToken))
        {
            // The order will not exist on the next attempt either.
            throw new JobPermanentFailureException(
                "order.not-found",
                reason: $"Order {context.Job.TargetName} is not in the database.");
        }

        // ...
    }
}

// Your own service: the lookup the handler's rule rests on.
public interface IOrderLookup
{
    ValueTask<bool> ExistsAsync(string orderId, CancellationToken cancellationToken);
}
```

- **The job ends `Failed` on the attempt that threw.** `attempt` stays at that number, whatever
  `MaxAttempts` is, and the `job.failed` event is published as for any other failure.
- **The stored message is the code and a reference**, `order.not-found (ref: 1f3a9c2e)`. A job's
  `errorMessage` is stored, returned over HTTP and shown in the console, so no free text enters it. The
  code is 1 to 64 characters: lowercase ASCII letters, digits, `.`, `_` or `-`. Any other value throws
  `ArgumentException` where you build the exception.
- **`reason` and the inner exception go to the log**, once, under the same reference. Put the order
  number or the customer there, not in the code.
- **It ends this one job.** A workflow's node retry and an online evaluation read Tracon's own failure
  identities and do not treat it as a failure that repeats. A job that was cancelled stays `Cancelled`.
- **The time limit decides first.** A permanent failure thrown after the attempt hit its time limit does
  not override the time limit: the attempt fails with `tracon.job.max-duration-exceeded`, the job is leased
  again while attempts are left, and the log says the code was set aside. Do not wrap every exception into
  a `JobPermanentFailureException`: a timeout caught that way is still a timeout.

`JobRetryException` is the opposite request (try again, after a delay), and an ordinary exception stays
what it was: retried until the attempt limit.

## Wait before the next attempt

When an attempt fails and the handler said nothing about timing, what happens next depends on one
setting:

| `Scheduling:RetryDelay` | The next attempt |
|---|---|
| Not set (the default) | The job is leased again at the worker's next poll, `PollInterval` later (ten seconds by default). There is no wait |
| Set, for example `00:00:30` | The job cannot be leased until `RetryDelay` times `2^(n-1)` has passed after failed attempt `n`, at most `Scheduling:MaxRetryDelay` (5 minutes by default): 30 seconds, 60, 120 and so on. It is leased at the first poll after that time, so the real wait is the time plus up to one `PollInterval`. There is no jitter |

The time is a floor. With the default poll of ten seconds, a `RetryDelay` of 2 seconds retries about ten seconds after the failure, not two: no poll falls in between. Keep `RetryDelay` well above `PollInterval`, or lower `PollInterval`. The same floor applies to a delay your handler asks for with `RetryAfter`.

A failure that lasts a minute, such as a database restart, spends every attempt of a job within
seconds when there is no wait. Set `RetryDelay` for the whole host, or throw `JobRetryException` where you
know how long to wait. The delay your handler asks for always wins over the setting, and a delay of zero
is a delay too:

```csharp
public sealed class ReportJobHandler(IReportClient reports) : IJobHandler
{
    public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await reports.SendAsync(context.Job.TargetName, cancellationToken);
        }
        catch (TimeoutException) when (context.Job.Attempt >= context.MaxAttempts)
        {
            // No attempt is left after this one: tell the owner before the job fails.
            await reports.AlertAsync(context.Job.TargetName, cancellationToken);

            throw;
        }
        catch (TimeoutException exception)
        {
            throw new JobRetryException("The report service is unavailable.", exception) { RetryAfter = TimeSpan.FromMinutes(1) };
        }
    }
}

// Your own service.
public interface IReportClient
{
    ValueTask SendAsync(string reportName, CancellationToken cancellationToken);

    ValueTask AlertAsync(string reportName, CancellationToken cancellationToken);
}
```

- **Read the attempt limit from `JobContext.MaxAttempts`.** `JobRecord.MaxAttempts` is `null` for a job
  nobody gave a limit: one a schedule queues, one queued over HTTP without `maxAttempts`, one written
  straight to the store. `JobContext.MaxAttempts` is the limit the worker applies to this job, the job's own
  or `Scheduling:MaxAttempts`, so `context.Job.Attempt >= context.MaxAttempts` is true on the last attempt. Do
  not copy the default of `3` into your handler: it moves with the setting.
- **A `JobContext` you build in a unit test must set `MaxAttempts`.** The property is `required`, so a test
  that does not choose a limit does not compile.
- **A job whose lease ran out does not wait.** A worker that died leaves its job to the lease, and the job
  is leased again once the lease has lapsed; that lease counts as an attempt.
- **The last attempt is not released.** A job that reached its limit becomes `Failed`, so no wait is written.
- **`RetryDelay` must be greater than zero, and `MaxRetryDelay` at least as long.** A `RetryDelay` above 5
  minutes needs a `MaxRetryDelay` of its own. Either mistake stops the host at startup and names the
  setting.

## Keep one tenant from taking every slot

The worker leases the oldest ready job. When one tenant queues a burst of your jobs, its first few fill
every slot of the lane, and another tenant's job waits until one of them ends. To let a tenant hold at
most a few slots of one handler, name the handler key and the ceiling:

```json
{
  "Tracon": {
    "Scheduling": {
      "TenantCaps": [
        { "HandlerKeys": [ "contoso.nightly-report" ], "MaxLeasedPerTenant": 2 }
      ]
    }
  }
}
```

A tenant at the ceiling has its jobs of those keys skipped, and the oldest job that is still eligible is
leased instead. Its held-back jobs stay `Pending` and run as its other jobs end. The setting is off by
default. Each entry is one ceiling over its own set of keys, and the entries are counted apart: add a second
entry for a second kind of work and a tenant at one ceiling is still served under the other. Every key must
belong to a registered handler, the key sets must not overlap, and each ceiling must be at least `1`: anything
else stops the host at startup. The ceiling is soft and shared by every process that uses the same store;
[Keep one tenant from filling a lane](/guides/background-work/#keep-one-tenant-from-filling-a-lane)
says how exact it is and how it relates to the workflow engine's own limit.

## Verify your implementation

Add the contract package to your test project:

```bash
dotnet add package Tracon.Testing.Contracts.Xunit --prerelease
```

```csharp
using Tracon.Testing.Contracts.Scheduling;

public sealed class NightlyReportJobHandlerTests : JobHandlerContract
{
    protected override string HandlerKey => "contoso.nightly-report";

    protected override ValueTask<IJobHandler> CreateHandlerAsync()
        => ValueTask.FromResult<IJobHandler>(new NightlyReportJobHandler());

    protected override JobItemRecord CreateItem(int sequence, JobItemStatus status)
        => new() { Id = Guid.NewGuid(), JobId = JobId, Seq = sequence, Input = $"customer-{sequence}", Status = status };
}
```

The inherited tests verify that a `Completed` item is not processed again,
that a retry with mixed item statuses only processes the `Pending` ones, and
that cancellation is observed between items. They do not test the queue
itself — leasing, retry scheduling, or persistence; see
[Reliable runs](/guides/reliability/) for that.
`samples/Tracon.Samples.CustomJobHandler` in the repository runs this same
contract as a package consumer, and also boots a real host to prove the sample
handler actually receives a queued job.

## Read next

- [Jobs, schedules, and queues](/guides/background-work/) — leasing, retries, cancellation, and multi-instance behavior
- [Reliable runs](/guides/reliability/) — what happens to a queued run when a worker dies during execution
- [Testing](/guides/testing/) — test package guidance
