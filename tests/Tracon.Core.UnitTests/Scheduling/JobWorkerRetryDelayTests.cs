using Microsoft.Extensions.Logging;
using static Tracon.Core.UnitTests.Scheduling.JobAttemptProbes;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// The wait a failed attempt gives its job before the next attempt, written to the store by the real worker: growing with
/// each failure when <see cref="TraconSchedulingOptions.RetryDelay"/> is set, absent when it is not, and never longer or
/// shorter than a delay the handler asked for.
/// </summary>
/// <remarks>
/// <para>
/// An exception a handler did not classify used to leave its job leasable at the next poll, so a failure that lasts a minute
/// (a database restart) spent every attempt within seconds. The wait is written as the job's <c>ScheduledFor</c>, which
/// every store already filters on, so what is pinned here is the time the worker computes; that a store holds a job back
/// until then is the job store contract.
/// </para>
/// <para>
/// The worker and the store share one clock that moves only when the test advances it, so the expected time is exact: each
/// advance fires the worker's poll once, and the job is leased if its time has come.
/// </para>
/// </remarks>
public sealed class JobWorkerRetryDelayTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_wait_doubles_with_each_failed_attempt_and_stops_at_the_ceiling()
    {
        var clock = new ManualClock(Start);
        var store = new InMemoryJobStore(clock);
        var handler = new FailingHandler(static _ => new InvalidOperationException("The database is restarting."));
        var (worker, host) = Worker(
            store,
            handler,
            static options =>
            {
                options.RetryDelay = TimeSpan.FromSeconds(2);
                options.MaxRetryDelay = TimeSpan.FromSeconds(5);
            },
            clock: clock);

        using (host)
        using (worker)
        {
            var id = await EnqueueAtAsync(store, clock, maxAttempts: 4);

            await StartOnClockAsync(worker, clock);

            // After attempts 1, 2 and 3: 2 seconds, 4, and 8 cut to the ceiling of 5.
            foreach (var (attempt, wait) in new[] { (1, 2), (2, 4), (3, 5) })
            {
                var released = await WaitForReleaseAsync(store, id, attempt);

                released.ScheduledFor.ShouldBe(clock.GetUtcNow() + TimeSpan.FromSeconds(wait), $"the wait after attempt {attempt}");

                clock.Advance(TimeSpan.FromSeconds(wait));
            }

            var job = await WaitForAsync(store, id, JobStatus.Failed);

            await worker.StopAsync(TestContext.Current.CancellationToken);

            job.Attempt.ShouldBe(4, "the last attempt fails the job and is not released with a wait");
            handler.Calls.ShouldBe(4);
        }
    }

    [Fact]
    public async Task A_delay_the_handler_asks_for_wins_over_the_setting()
    {
        var clock = new ManualClock(Start);
        var store = new InMemoryJobStore(clock);
        var handler = new FailingHandler(static _ => new JobRetryException("Try again.") { RetryAfter = TimeSpan.FromSeconds(3) });
        var (worker, host) = Worker(store, handler, static options => options.RetryDelay = TimeSpan.FromSeconds(2), clock: clock);

        using (host)
        using (worker)
        {
            var id = await EnqueueAtAsync(store, clock, maxAttempts: 3);

            await StartOnClockAsync(worker, clock);

            var released = await WaitForReleaseAsync(store, id, attempt: 1);

            await worker.StopAsync(TestContext.Current.CancellationToken);

            released.ScheduledFor.ShouldBe(clock.GetUtcNow() + TimeSpan.FromSeconds(3), "the handler's own 3 seconds, not the setting's 2");
        }
    }

    [Fact]
    public async Task A_retry_request_that_names_no_delay_waits_as_the_setting_says()
    {
        var clock = new ManualClock(Start);
        var store = new InMemoryJobStore(clock);
        var handler = new FailingHandler(static _ => new JobRetryException("Try again."));
        var (worker, host) = Worker(store, handler, static options => options.RetryDelay = TimeSpan.FromSeconds(2), clock: clock);

        using (host)
        using (worker)
        {
            var id = await EnqueueAtAsync(store, clock, maxAttempts: 3);

            await StartOnClockAsync(worker, clock);

            var released = await WaitForReleaseAsync(store, id, attempt: 1);

            await worker.StopAsync(TestContext.Current.CancellationToken);

            released.ScheduledFor.ShouldBe(clock.GetUtcNow() + TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task A_handler_that_asks_for_no_wait_is_not_given_the_settings()
    {
        // Zero is a delay too. The test moves the clock one poll at a time, so a job that was given the setting's hour
        // would stay Pending after its first attempt for the whole run.
        var clock = new ManualClock(Start);
        var store = new InMemoryJobStore(clock);
        var handler = new FailingHandler(static _ => new JobRetryException("Try again.") { RetryAfter = TimeSpan.Zero });
        var (worker, host) = Worker(store, handler, static options => options.RetryDelay = TimeSpan.FromHours(1), clock: clock);

        using (host)
        using (worker)
        {
            var id = await EnqueueAtAsync(store, clock, maxAttempts: 3);

            await StartOnClockAsync(worker, clock);

            var job = await WaitForEndByPollingAsync(store, clock, id);

            await worker.StopAsync(TestContext.Current.CancellationToken);

            job.Attempt.ShouldBe(3);
            job.ScheduledFor.ShouldBe(Start);
            handler.Calls.ShouldBe(3);
        }
    }

    [Fact]
    public async Task With_the_setting_off_a_failed_attempt_is_leased_again_at_the_next_poll()
    {
        var clock = new ManualClock(Start);
        var store = new InMemoryJobStore(clock);
        var handler = new FailingHandler(static _ => new InvalidOperationException("The database is restarting."));
        var (worker, host) = Worker(store, handler, clock: clock);

        using (host)
        using (worker)
        {
            var id = await EnqueueAtAsync(store, clock, maxAttempts: 3);

            await StartOnClockAsync(worker, clock);

            var job = await WaitForEndByPollingAsync(store, clock, id);

            await worker.StopAsync(TestContext.Current.CancellationToken);

            job.Attempt.ShouldBe(3);
            job.ScheduledFor.ShouldBe(Start, "no wait was written to the job");
            handler.Calls.ShouldBe(3);
        }
    }

    /// <summary>
    /// A wait shorter than the poll interval is rounded up to it: the job is leased at the first poll after its wait. The worker
    /// says so once at start, as a warning, because the setting does what it says and a longer poll may be on purpose.
    /// </summary>
    [Fact]
    public async Task A_retry_delay_below_the_poll_interval_is_warned_about_once_at_start()
    {
        var logs = new WorkerLogCollector();
        var clock = new ManualClock(Start);
        var (worker, host) = Worker(
            new InMemoryJobStore(clock),
            new FailingHandler(static _ => new InvalidOperationException("unused")),
            static options =>
            {
                options.PollInterval = TimeSpan.FromSeconds(10);
                options.RetryDelay = TimeSpan.FromSeconds(2);
            },
            logger: logs,
            clock: clock);

        using (host)
        using (worker)
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            await WaitUntil.TrueAsync(
                () => logs.Entries.Any(static entry => entry.Message.Contains("The job worker runs in this process", StringComparison.Ordinal)),
                "the worker to say it started");
            await worker.StopAsync(TestContext.Current.CancellationToken);

            var warnings = logs.Entries.Where(static entry => entry.Level == LogLevel.Warning).ToList();
            var warning = warnings.ShouldHaveSingleItem();

            warning.Message.ShouldContain("RetryDelay is 00:00:02", Case.Sensitive);
            warning.Message.ShouldContain("poll interval of 00:00:10", Case.Sensitive);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(10)]
    [InlineData(30)]
    public async Task No_warning_is_written_when_the_retry_delay_is_off_or_not_below_the_poll_interval(int? retryDelaySeconds)
    {
        var logs = new WorkerLogCollector();
        var clock = new ManualClock(Start);
        var (worker, host) = Worker(
            new InMemoryJobStore(clock),
            new FailingHandler(static _ => new InvalidOperationException("unused")),
            options =>
            {
                options.PollInterval = TimeSpan.FromSeconds(10);
                options.RetryDelay = retryDelaySeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
                options.MaxRetryDelay = TimeSpan.FromMinutes(5);
            },
            logger: logs,
            clock: clock);

        using (host)
        using (worker)
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);

            // The warning is written before the start line, so the start line says the decision was made.
            await WaitUntil.TrueAsync(
                () => logs.Entries.Any(static entry => entry.Message.Contains("The job worker runs in this process", StringComparison.Ordinal)),
                "the worker to say it started");
            await worker.StopAsync(TestContext.Current.CancellationToken);

            logs.Entries.ShouldNotContain(static entry => entry.Level == LogLevel.Warning);
        }
    }

    private static async Task<Guid> EnqueueAtAsync(InMemoryJobStore store, TimeProvider clock, int maxAttempts)
    {
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();

        await store.EnqueueAsync(
            new JobRecord
            {
                Id = id,
                TenantId = Tenant,
                HandlerKey = JobHandlerKeys.AgentBatch,
                TargetName = "retry-delay",
                Status = JobStatus.Pending,
                MaxAttempts = maxAttempts,
                ScheduledFor = now,
                CreatedAt = now,
            },
            [],
            TestContext.Current.CancellationToken);

        return id;
    }

    /// <summary>Waits for the job to be back in the queue after failed attempt <paramref name="attempt"/>.</summary>
    private static async Task<JobRecord> WaitForReleaseAsync(InMemoryJobStore store, Guid id, int attempt)
        => (await WaitUntil.ValueAsync(
            () => store.GetAsync(Tenant, id, TestContext.Current.CancellationToken).AsTask(),
            job => job is { Status: JobStatus.Pending, ErrorMessage: not null } && job.Attempt == attempt,
            $"job {id} to be released after attempt {attempt}"))!;

    /// <summary>Gives the worker one poll after another until the job has failed its last attempt.</summary>
    private static async Task<JobRecord> WaitForEndByPollingAsync(InMemoryJobStore store, ManualClock clock, Guid id)
    {
        await WaitUntil.TrueAsync(
            async () =>
            {
                clock.Advance(Poll);

                return await store.GetAsync(Tenant, id, TestContext.Current.CancellationToken) is { Status: JobStatus.Failed };
            },
            $"job {id} to fail its last attempt");

        return (await store.GetAsync(Tenant, id, TestContext.Current.CancellationToken))!;
    }

    /// <summary>Throws what <paramref name="failure"/> builds on every call.</summary>
    private sealed class FailingHandler(Func<int, Exception> failure) : IJobHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
            => throw failure(Interlocked.Increment(ref _calls));
    }
}
