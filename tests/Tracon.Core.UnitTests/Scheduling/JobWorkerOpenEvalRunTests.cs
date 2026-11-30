using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// An eval job the worker ends for good closes its eval run when the run is still open.
/// </summary>
/// <remarks>
/// An attempt the worker retries leaves the eval run open, because the next attempt may complete it. Not every last
/// attempt reaches the handler that would close it: the worker fails a job whose attempts ran out without calling the
/// handler, and a handler can fail before its own close. A run left open there was polled for ever.
/// </remarks>
public sealed class JobWorkerOpenEvalRunTests
{
    private const string Tenant = "tenant-a";

    [Fact]
    public async Task A_last_attempt_that_fails_before_the_handler_closes_the_run_closes_it_failed()
    {
        var evals = new InMemoryEvalStore();
        var jobs = new InMemoryJobStore();
        using var host = Host(evals);
        var (jobId, runId) = await ArrangeAsync(jobs, evals, attempt: 0);
        var worker = CreateWorker(jobs, host);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        (await WaitForSettledAsync(jobs, jobId)).Status.ShouldBe(JobStatus.Failed);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        var run = (await evals.GetRunAsync(Tenant, runId)).ShouldNotBeNull();

        run.Status.ShouldBe(EvalRunStatus.Failed);
        run.CompletedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_job_failed_without_running_because_its_attempts_ran_out_closes_its_open_run()
    {
        var evals = new InMemoryEvalStore();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var jobs = new InMemoryJobStore(clock);
        using var host = Host(evals);
        var (jobId, runId) = await ArrangeAsync(jobs, evals, attempt: 0);

        // Attempt 1 is leased and its worker dies: once the lease runs out, the next lease is attempt 2, past the limit of 1.
        var crashed = (await jobs.LeaseAsync(
            new JobLeaseRequest { Owner = "worker-crashed", LeaseDuration = TimeSpan.FromMinutes(5) },
            TestContext.Current.CancellationToken)).ShouldNotBeNull();
        (await jobs.MarkRunningAsync(JobLease.Of(crashed), TestContext.Current.CancellationToken)).ShouldBeTrue();
        clock.Advance(TimeSpan.FromMinutes(6));

        var worker = CreateWorker(jobs, host);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        (await WaitForSettledAsync(jobs, jobId)).Status.ShouldBe(JobStatus.Failed);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        (await evals.GetRunAsync(Tenant, runId)).ShouldNotBeNull().Status.ShouldBe(EvalRunStatus.Failed);
        FailingEvalHandler.Calls.ShouldBe(0, "the worker never called the handler");
    }

    [Fact]
    public async Task A_job_cancelled_between_its_lease_and_its_start_closes_its_open_run_cancelled()
    {
        var evals = new InMemoryEvalStore();
        var inner = new InMemoryJobStore();
        using var host = Host(evals);
        var (jobId, runId) = await ArrangeAsync(inner, evals, attempt: 0);

        // The cancel lands after the lease and before the worker marks the job running, so the store refuses the mark.
        var jobs = FaultProxy<IJobStore>.Create(
            inner,
            new FaultPlan
            {
                OnCall = call =>
                {
                    if (string.Equals(call.Method, nameof(IJobStore.MarkRunningAsync), StringComparison.Ordinal))
                    {
                        inner.CancelAsync(Tenant, jobId).AsTask().GetAwaiter().GetResult().ShouldBeTrue();
                    }
                },
            });
        var worker = CreateWorker(jobs, host);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        (await WaitForSettledAsync(inner, jobId)).Status.ShouldBe(JobStatus.Cancelled);
        await WaitUntil.TrueAsync(
            async () => (await evals.GetRunAsync(Tenant, runId))?.Status == EvalRunStatus.Cancelled,
            "the worker to close the run it never started");
        await worker.StopAsync(TestContext.Current.CancellationToken);

        FailingEvalHandler.Calls.ShouldBe(0, "a job cancelled before its start is not run");
    }

    [Fact]
    public async Task A_job_cancelled_while_its_handler_fails_closes_its_open_run_cancelled()
    {
        var evals = new InMemoryEvalStore();
        var jobs = new InMemoryJobStore();
        CancellingEvalHandler.Jobs = jobs;
        using var host = TestJobHandlerHost.With(
            services => services.AddSingleton<IEvalStore>(evals),
            (JobHandlerKeys.Eval, typeof(CancellingEvalHandler)));
        var (jobId, runId) = await ArrangeAsync(jobs, evals, attempt: 0);
        var worker = CreateWorker(jobs, host);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        (await WaitForSettledAsync(jobs, jobId)).Status.ShouldBe(JobStatus.Cancelled);
        await WaitUntil.TrueAsync(
            async () => (await evals.GetRunAsync(Tenant, runId))?.Status == EvalRunStatus.Cancelled,
            "the worker to close the run of the cancelled job");
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    private static TestJobHandlerHost Host(InMemoryEvalStore evals)
    {
        FailingEvalHandler.Reset();

        return TestJobHandlerHost.With(
            services => services.AddSingleton<IEvalStore>(evals),
            (JobHandlerKeys.Eval, typeof(FailingEvalHandler)));
    }

    private static async Task<(Guid JobId, Guid RunId)> ArrangeAsync(InMemoryJobStore jobs, InMemoryEvalStore evals, int attempt)
    {
        var suite = await evals.SaveSuiteAsync(new EvalSuite
        {
            TenantId = Tenant,
            Name = "suite",
            AgentName = "agent",
            Checks = JsonDocument.Parse("[]").RootElement.Clone(),
        });

        var jobId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);

        var run = await evals.CreateRunAsync(new EvalRun
        {
            Id = Guid.Empty,
            TenantId = Tenant,
            SuiteId = suite.Id,
            JobId = jobId,
            Status = EvalRunStatus.Running,
            Total = 2,
            StartedAt = now,
        });

        await jobs.EnqueueAsync(
            new JobRecord
            {
                Id = jobId,
                TenantId = Tenant,
                HandlerKey = JobHandlerKeys.Eval,
                TargetName = "agent",
                Status = JobStatus.Pending,
                Attempt = attempt,
                ScheduledFor = now,
                CreatedAt = now,
            },
            [],
            TestContext.Current.CancellationToken);

        return (jobId, run.Id);
    }

    private static JobWorkerBackgroundService CreateWorker(IJobStore jobs, TestJobHandlerHost host)
        => new(
            jobs,
            new InMemoryJobScheduleStore(),
            host.Registry,
            host.Scopes,
            new StaticOptionsMonitor<TraconSchedulingOptions>(new TraconSchedulingOptions
            {
                MaxConcurrentJobs = 1,
                PollInterval = TimeSpan.FromMilliseconds(5),
                LeaseDuration = TimeSpan.FromMinutes(5),
                MaxAttempts = 1,
            }),
            new SchemaReadyGate([]),
            new NotDraining(),
            logger: NullLogger<JobWorkerBackgroundService>.Instance);

    private static async Task<JobRecord> WaitForSettledAsync(InMemoryJobStore jobs, Guid id)
        => (await WaitUntil.ValueAsync(
            async () => await jobs.GetAsync(Tenant, id, TestContext.Current.CancellationToken),
            static job => job is { Status: JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled },
            $"job {id} to settle"))!;

    private sealed class NotDraining : ITraconDrainState
    {
        public bool IsDraining => false;
    }

    /// <summary>Is cancelled while it runs and fails on its way out, before it closes anything.</summary>
    private sealed class CancellingEvalHandler : IJobHandler
    {
        public static InMemoryJobStore? Jobs { get; set; }

        public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            (await Jobs!.CancelAsync(context.Job.TenantId, context.Job.Id, CancellationToken.None)).ShouldBeTrue();

            throw new InvalidOperationException("The handler saw the cancel and stopped.");
        }
    }

    /// <summary>Fails before it closes anything, as a suite that is gone or a store that cannot be read does.</summary>
    private sealed class FailingEvalHandler : IJobHandler
    {
        private static int _calls;

        public static int Calls => Volatile.Read(ref _calls);

        public static void Reset() => Volatile.Write(ref _calls, 0);

        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            throw new InvalidOperationException("The suite is gone.");
        }
    }
}
