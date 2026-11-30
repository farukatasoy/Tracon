using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Evaluation;

/// <summary>
/// The enqueue behind an eval run whose row is already open closes the row only when no job was stored.
/// </summary>
public sealed class EvalRunPlaceholderTests
{
    private const string Tenant = "tenant-a";

    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_queue_that_refuses_the_job_closes_the_open_row_as_failed()
    {
        var evals = new InMemoryEvalStore();
        var inner = new InMemoryJobStore(new ManualClock(Now));
        var run = await OpenAsync(evals);
        var jobs = FaultProxy<IJobStore>.Create(inner, RefuseEnqueue());

        await Should.ThrowAsync<InvalidOperationException>(
            () => EvalRunPlaceholder.EnqueueAsync(jobs, evals, Job(run), ["case-1", "case-2"], run, new ManualClock(Now), NullLogger.Instance, CancellationToken.None).AsTask());

        var closed = (await evals.GetRunAsync(Tenant, run.Id)).ShouldNotBeNull();

        closed.Status.ShouldBe(EvalRunStatus.Failed);
        closed.Passed.ShouldBe(0);
        closed.Failed.ShouldBe(2);
        closed.CompletedAt.ShouldBe(Now);
    }

    [Fact]
    public async Task A_job_the_queue_wrote_before_it_threw_keeps_its_open_row()
    {
        var evals = new InMemoryEvalStore();
        var inner = new InMemoryJobStore(new ManualClock(Now));
        var run = await OpenAsync(evals);
        var job = Job(run);

        // The write landed and the call failed after it, the way a connection that drops on the reply does.
        _ = await inner.EnqueueAsync(job, ["case-1", "case-2"]);
        var jobs = FaultProxy<IJobStore>.Create(inner, RefuseEnqueue());

        var stored = await EvalRunPlaceholder.EnqueueAsync(jobs, evals, job, ["case-1", "case-2"], run, new ManualClock(Now), NullLogger.Instance, CancellationToken.None);

        stored.Id.ShouldBe(job.Id);
        (await evals.GetRunAsync(Tenant, run.Id)).ShouldNotBeNull().Status.ShouldBe(EvalRunStatus.Pending, "the stored job owns the row and closes it");
    }

    [Fact]
    public async Task A_close_that_fails_does_not_hide_the_queues_exception()
    {
        var inner = new InMemoryEvalStore();
        var run = await OpenAsync(inner);
        var evals = FaultProxy<IEvalStore>.Create(
            inner,
            new FaultPlan
            {
                Fail = static call => string.Equals(call.Method, nameof(IEvalStore.CompleteRunAsync), StringComparison.Ordinal)
                    ? new TimeoutException("the eval store is down too")
                    : null,
            });
        var jobs = FaultProxy<IJobStore>.Create(new InMemoryJobStore(new ManualClock(Now)), RefuseEnqueue());

        var thrown = await Should.ThrowAsync<InvalidOperationException>(
            () => EvalRunPlaceholder.EnqueueAsync(jobs, evals, Job(run), ["case-1"], run, new ManualClock(Now), NullLogger.Instance, CancellationToken.None).AsTask());

        thrown.Message.ShouldBe("the queue is down");
        (await inner.GetRunAsync(Tenant, run.Id)).ShouldNotBeNull().Status.ShouldBe(EvalRunStatus.Pending);
    }

    private static FaultPlan RefuseEnqueue() => new()
    {
        Fail = static call => string.Equals(call.Method, nameof(IJobStore.EnqueueAsync), StringComparison.Ordinal)
            ? new InvalidOperationException("the queue is down")
            : null,
    };

    private static ValueTask<EvalRun> OpenAsync(InMemoryEvalStore evals)
        => evals.CreateRunAsync(new EvalRun
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            SuiteId = Guid.NewGuid(),
            JobId = Guid.NewGuid(),
            Status = EvalRunStatus.Pending,
            Total = 2,
            StartedAt = Now,
        });

    private static JobRecord Job(EvalRun run) => new()
    {
        Id = run.JobId!.Value,
        TenantId = Tenant,
        HandlerKey = JobHandlerKeys.Eval,
        TargetName = "agent",
        Status = JobStatus.Pending,
        Payload = JsonSerializer.SerializeToElement(new { suite = "suite" }),
        ScheduledFor = Now,
        CreatedAt = Now,
    };
}
