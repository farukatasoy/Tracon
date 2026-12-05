using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Evaluation;

/// <summary>
/// The close of a job's open eval run, shared by the worker and the job cancel endpoint, writes only an open run.
/// </summary>
public sealed class EvalRunClosingTests
{
    private const string Tenant = "tenant-a";

    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(EvalRunStatus.Pending, EvalRunStatus.Cancelled)]
    [InlineData(EvalRunStatus.Running, EvalRunStatus.Cancelled)]
    [InlineData(EvalRunStatus.Running, EvalRunStatus.Failed)]
    public async Task An_open_run_is_closed_with_the_given_status(EvalRunStatus open, EvalRunStatus status)
    {
        var evals = new InMemoryEvalStore();
        var (jobId, runId) = await OpenAsync(evals, open);

        (await EvalRunClosing.CloseOpenAsync(evals, Tenant, jobId, status, new ManualClock(Now), NullLogger.Instance)).ShouldBeTrue();

        var closed = (await evals.GetRunAsync(Tenant, runId)).ShouldNotBeNull();

        closed.Status.ShouldBe(status);
        closed.Total.ShouldBe(2);
        closed.Passed.ShouldBe(0);
        closed.Failed.ShouldBe(status == EvalRunStatus.Failed ? 2 : 0);
        closed.CompletedAt.ShouldBe(Now);
    }

    /// <summary>
    /// The read and the close are two calls: a writer that closes the run between them (the handler's own close, the
    /// worker's) keeps its outcome, and this close reports that it wrote nothing.
    /// </summary>
    [Fact]
    public async Task A_closed_run_is_left_as_it_is()
    {
        var inner = new InMemoryEvalStore();
        var (jobId, runId) = await OpenAsync(inner, EvalRunStatus.Running);

        // The handler's Completed close lands between this close's read and its write.
        var evals = FaultProxy<IEvalStore>.Create(
            inner,
            new FaultPlan
            {
                OnCall = call =>
                {
                    if (string.Equals(call.Method, nameof(IEvalStore.CompleteRunAsync), StringComparison.Ordinal) && call.MethodIndex == 1)
                    {
                        inner.CompleteRunAsync(new EvalRunCompletion
                        {
                            EvalRunId = runId,
                            Status = EvalRunStatus.Completed,
                            CompletedAt = Now.AddMinutes(-1),
                            Total = 2,
                            Passed = 2,
                            Failed = 0,
                        }).AsTask().GetAwaiter().GetResult().ShouldBeTrue();
                    }
                },
            });

        (await EvalRunClosing.CloseOpenAsync(evals, Tenant, jobId, EvalRunStatus.Cancelled, new ManualClock(Now), NullLogger.Instance)).ShouldBeFalse();

        var stored = (await inner.GetRunAsync(Tenant, runId)).ShouldNotBeNull();

        stored.Status.ShouldBe(EvalRunStatus.Completed);
        stored.Passed.ShouldBe(2);
    }

    [Fact]
    public async Task A_job_with_no_eval_run_writes_nothing()
        => (await EvalRunClosing.CloseOpenAsync(new InMemoryEvalStore(), Tenant, Guid.NewGuid(), EvalRunStatus.Cancelled, new ManualClock(Now), NullLogger.Instance))
            .ShouldBeFalse();

    private static async Task<(Guid JobId, Guid RunId)> OpenAsync(InMemoryEvalStore evals, EvalRunStatus status)
    {
        var jobId = Guid.NewGuid();
        var run = await evals.CreateRunAsync(new EvalRun
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            SuiteId = Guid.NewGuid(),
            JobId = jobId,
            Status = EvalRunStatus.Pending,
            Total = 2,
            StartedAt = Now,
        });

        if (status == EvalRunStatus.Running)
        {
            await evals.MarkRunRunningAsync(run.Id, agentVersion: null, modelId: null);
        }

        return (jobId, run.Id);
    }
}
