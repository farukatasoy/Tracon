using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;
using static Tracon.Core.UnitTests.Scheduling.JobAttemptProbes;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// The attempt limit a handler reads from <see cref="JobContext.MaxAttempts"/>: the limit the worker applies, whichever way
/// the job was queued.
/// </summary>
/// <remarks>
/// A job a schedule queues, a job queued over HTTP and a job written straight to the store carry no limit of their own
/// (<see cref="JobRecord.MaxAttempts"/> is null), so a handler that read the record could not tell its last attempt. A
/// handler that copied the default had a number that drifted from the setting. The worker already resolved the limit for
/// its own checks; the context now hands the same number to the handler.
/// </remarks>
public sealed class JobWorkerContextTests
{
    [Fact]
    public async Task A_job_with_no_limit_of_its_own_runs_under_the_default_of_the_setting()
    {
        var store = new InMemoryJobStore();
        var handler = new RecordingHandler();
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            await EnqueueAsync(store, "no-limit", maxAttempts: null);

            await worker.StartAsync(TestContext.Current.CancellationToken);
            await WaitUntil.TrueAsync(() => handler.Seen.Count == 1, "the handler to run");
            await worker.StopAsync(TestContext.Current.CancellationToken);

            var seen = handler.Seen.Single();

            seen.JobLimit.ShouldBeNull();
            seen.ContextLimit.ShouldBe(3, "the default of TraconSchedulingOptions.MaxAttempts");
        }
    }

    [Fact]
    public async Task A_job_with_no_limit_of_its_own_runs_under_the_limit_the_host_configured()
    {
        var store = new InMemoryJobStore();
        var handler = new RecordingHandler();
        var (worker, host) = Worker(store, handler, static options => options.MaxAttempts = 5);

        using (host)
        using (worker)
        {
            await EnqueueAsync(store, "no-limit", maxAttempts: null);

            await worker.StartAsync(TestContext.Current.CancellationToken);
            await WaitUntil.TrueAsync(() => handler.Seen.Count == 1, "the handler to run");
            await worker.StopAsync(TestContext.Current.CancellationToken);

            handler.Seen.Single().ContextLimit.ShouldBe(5);
        }
    }

    [Fact]
    public async Task A_job_that_carries_its_own_limit_gets_that_limit()
    {
        var store = new InMemoryJobStore();
        var handler = new RecordingHandler();
        var (worker, host) = Worker(store, handler, static options => options.MaxAttempts = 5);

        using (host)
        using (worker)
        {
            await EnqueueAsync(store, "own-limit", maxAttempts: 2);

            await worker.StartAsync(TestContext.Current.CancellationToken);
            await WaitUntil.TrueAsync(() => handler.Seen.Count == 1, "the handler to run");
            await worker.StopAsync(TestContext.Current.CancellationToken);

            var seen = handler.Seen.Single();

            seen.JobLimit.ShouldBe(2);
            seen.ContextLimit.ShouldBe(2);
        }
    }

    [Fact]
    public async Task The_attempt_that_reaches_the_limit_is_the_one_the_worker_fails_the_job_on()
    {
        // The handler's test for "no attempt is left" is the worker's own: the same number, on the same attempt.
        var store = new InMemoryJobStore();
        var handler = new RecordingHandler { Failure = static () => new InvalidOperationException("Not yet.") };
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = await EnqueueAsync(store, "no-limit", maxAttempts: null);

            await worker.StartAsync(TestContext.Current.CancellationToken);

            var job = await WaitForAsync(store, id, JobStatus.Failed);

            await worker.StopAsync(TestContext.Current.CancellationToken);

            handler.Seen.Select(static call => (call.Attempt, call.ContextLimit)).ShouldBe([(1, 3), (2, 3), (3, 3)]);
            handler.Seen.Select(static call => call.Attempt >= call.ContextLimit).ShouldBe([false, false, true]);
            job.Attempt.ShouldBe(3);
        }
    }

    [Fact]
    public async Task A_job_a_schedule_queues_runs_under_the_setting()
    {
        // The schedule dispatcher writes the job without a limit, as the HTTP trigger does.
        var jobs = new InMemoryJobStore();
        var schedules = new InMemoryJobScheduleStore();
        var handler = new RecordingHandler();
        var now = DateTimeOffset.UtcNow;

        await schedules.SaveAsync(
            new JobSchedule
            {
                TenantId = Tenant,
                Name = "every-five",
                HandlerKey = JobHandlerKeys.AgentBatch,
                TargetName = "scheduled",
                Cron = "*/5 * * * *",
                Enabled = true,
                NextRunAt = now.AddMinutes(-1),
                CreatedAt = now,
                UpdatedAt = now,
            },
            TestContext.Current.CancellationToken);

        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));
        using var worker = new JobWorkerBackgroundService(
            jobs,
            schedules,
            host.Registry,
            host.Scopes,
            new StaticOptionsMonitor<TraconSchedulingOptions>(new TraconSchedulingOptions
            {
                MaxConcurrentJobs = 1,
                PollInterval = Poll,
                MaxAttempts = 4,
            }),
            new SchemaReadyGate([]),
            new NotDraining(),
            logger: NullLogger<JobWorkerBackgroundService>.Instance);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => handler.Seen.Count == 1, "the scheduled job to run");
        await worker.StopAsync(TestContext.Current.CancellationToken);

        var seen = handler.Seen.Single();

        seen.JobLimit.ShouldBeNull("the schedule's job carries no limit");
        seen.ContextLimit.ShouldBe(4);
    }

    /// <summary>One call of the handler: what the record said and what the context said.</summary>
    private sealed record Call(int Attempt, int? JobLimit, int ContextLimit);

    private sealed class RecordingHandler : IJobHandler
    {
        public Func<Exception>? Failure { get; init; }

        public ConcurrentQueue<Call> Seen { get; } = new();

        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            Seen.Enqueue(new Call(context.Job.Attempt, context.Job.MaxAttempts, context.MaxAttempts));

            return Failure is { } failure ? throw failure() : ValueTask.CompletedTask;
        }
    }

    private sealed class NotDraining : ITraconDrainState
    {
        public bool IsDraining => false;
    }
}
