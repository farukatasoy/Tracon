using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// The lease, attempt and cancel contract <see cref="IJobHandler"/> and
/// <see cref="TraconSchedulingOptions.MaxAttempts"/> promise, held by
/// <see cref="JobWorkerBackgroundService"/>.
/// </summary>
/// <remarks>
/// All three broke on the worker, not in a store. Renewal stopped for
/// good on its first failure, a job whose lease ran out was run again with no
/// attempt limit, and a cancelled job whose handler threw was retried or failed.
/// </remarks>
public sealed partial class JobWorkerLeaseContractTests
{
    private const string TenantId = "tenant-a";

    [Fact]
    public async Task Lease_renewal_continues_after_a_failed_renewal()
    {
        // 🚨 The clock is never advanced, for the reason given in A_transient_store_error_in_renewal_does_not_lose_the_lease:
        // on the real clock a 300 ms lease leaves a margin of 100 ms, and a tick that a loaded machine delayed by that much
        // made the worker give the lease up on purpose, the renewals stopped at two and the wait below ran out its 30 s. The
        // renewal timer still ticks in real time; only the time a lease may go unproven is read from this clock.
        var clock = ManualClock.WithSystemTimers(systemTimestamp: false);
        var jobs = new FailFirstRenewalJobStore(clock);
        var handler = new BlockingHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 1, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMilliseconds(300), clock);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await handler.Started.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        // The first renewal throws. A loop that stops there never calls again,
        // and the lease runs out under a handler that is still working.
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 3, "the lease to be renewed after the failed renewal");

        handler.Release();
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_job_whose_lease_ran_out_is_not_run_past_its_attempt_limit()
    {
        var clock = ManualClock.WithSystemTimers(systemTimestamp: false);
        var jobs = new InMemoryJobStore(clock);
        var handler = new CountingHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 1, clock.GetUtcNow());

        // A worker leased the job (attempt 1) and died without renewing it.
        (await jobs.LeaseAsync(new JobLeaseRequest { Owner = "dead-worker", LeaseDuration = TimeSpan.FromMinutes(1) }, TestContext.Current.CancellationToken))
            .ShouldNotBeNull();
        clock.Advance(TimeSpan.FromMinutes(2));

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5), clock);

        await worker.StartAsync(TestContext.Current.CancellationToken);

        var record = await WaitUntil.ValueAsync(
            () => jobs.GetAsync(TenantId, jobId, TestContext.Current.CancellationToken).AsTask(),
            static job => job?.Status is JobStatus.Failed or JobStatus.Completed,
            "the re-leased job to finish");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.Calls.ShouldBe(0, "a job limited to one attempt ran a second time");
        record!.Status.ShouldBe(JobStatus.Failed);
        record.Attempt.ShouldBe(2);
        record.ErrorMessage.ShouldNotBeNull();
        record.ErrorMessage.ShouldStartWith(JobErrorCodes.AttemptsExhausted);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public async Task A_cancelled_job_whose_handler_throws_stays_cancelled(int maxAttempts, bool throwsAfterTheWatchSawTheCancel)
    {
        var jobs = new ObservingJobStore();
        var handler = new CancelThenThrowHandler(jobs, throwsAfterTheWatchSawTheCancel);
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters.Meter);
        using var metrics = new TraconMetrics(meters, TenantTaggedMetricsOptions.Create());

        var jobId = await EnqueueAsync(jobs, maxAttempts, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5), metrics: metrics);

        await worker.StartAsync(TestContext.Current.CancellationToken);

        // The attempt's job metric is the one signal both orders share. A
        // handler that throws before the watch reads the cancel goes through the
        // failure path, which reads the status back; when the watch reads it first,
        // the worker writes and reads nothing more. Waiting for that read hung the
        // second order for 30 s, and a busy machine made it the order that ran.
        await WaitUntil.TrueAsync(
            () => collector.Tags(TraconDiagnostics.JobCounterName).Count > 0,
            "the worker to record the attempt's outcome");

        var record = await jobs.GetAsync(TenantId, jobId, TestContext.Current.CancellationToken);

        await worker.StopAsync(TestContext.Current.CancellationToken);

        record!.Status.ShouldBe(JobStatus.Cancelled);
        collector.Tags(TraconDiagnostics.JobCounterName).ShouldHaveSingleItem()[TraconDiagnostics.Tags.JobStatus]
            .ShouldBe(nameof(JobStatus.Cancelled));
        handler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_job_cancelled_between_lease_and_start_is_not_run()
    {
        var jobs = new ObservingJobStore { CancelBeforeMarkRunning = true };
        var handler = new CountingHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 1, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5));

        await worker.StartAsync(TestContext.Current.CancellationToken);

        // Either the handler runs, or the worker reads the job back and stops.
        await Task.WhenAny(handler.Called, jobs.ReadAfterMarkRunning)
            .WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        await worker.StopAsync(TestContext.Current.CancellationToken);

        var record = await jobs.GetAsync(TenantId, jobId, TestContext.Current.CancellationToken);

        handler.Calls.ShouldBe(0);
        record!.Status.ShouldBe(JobStatus.Cancelled);
    }

    /// <summary>
    /// The store calls that write a successful handler's outcome sat in
    /// the handler's own <c>try</c>. One store error there was taken for a
    /// handler failure: under one attempt the job became Failed while its work
    /// had finished; under three the handler ran a second time.
    /// </summary>
    [Theory]
    [InlineData(StoreCall.ListItems, 1)]
    [InlineData(StoreCall.ListItems, 3)]
    [InlineData(StoreCall.Complete, 1)]
    [InlineData(StoreCall.Complete, 3)]
    public async Task A_store_error_after_the_handler_succeeded_neither_fails_nor_reruns_the_job(StoreCall failing, int maxAttempts)
    {
        var jobs = new ThrowOnceJobStore(failing);
        var handler = new CountingHandler(jobs.Arm);
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5));

        await worker.StartAsync(TestContext.Current.CancellationToken);

        var record = await WaitUntil.ValueAsync(
            () => jobs.PeekAsync(jobId).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the job to finish");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        jobs.Threw.ShouldBeTrue("the store error was never raised, so the case proves nothing");
        handler.Calls.ShouldBe(1, "a handler that succeeded ran again because the store failed once");
        record!.Status.ShouldBe(JobStatus.Completed);
        record.Attempt.ShouldBe(1);
    }

    /// <summary>
    /// A handler whose work is done but whose last write kept failing
    /// throws <see cref="NonRetryableJobException"/>. Releasing that job ran
    /// the work again (a second model call for a queued run).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task A_handler_whose_finished_work_could_not_be_recorded_fails_at_once_and_does_not_run_again(int maxAttempts)
    {
        var jobs = new InMemoryJobStore();
        var handler = new NonRetryableHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5));

        await worker.StartAsync(TestContext.Current.CancellationToken);

        var record = await WaitUntil.ValueAsync(
            () => jobs.GetAsync(TenantId, jobId, TestContext.Current.CancellationToken).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the job to finish");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.Calls.ShouldBe(1, "a handler whose work was done ran again");
        record!.Status.ShouldBe(JobStatus.Failed);
        record.Attempt.ShouldBe(1);
        record.ErrorMessage.ShouldBe(JobErrorCodes.Format(QueuedTurn.SessionSaveFailedCode, "abcd1234"));
    }

    [Fact]
    public async Task A_store_error_while_releasing_a_failed_attempt_still_releases_the_job()
    {
        var jobs = new ThrowOnceJobStore(StoreCall.ReleaseForRetry);
        var handler = new FailingHandler(failures: 1, jobs.Arm);
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5));

        await worker.StartAsync(TestContext.Current.CancellationToken);

        // A release that escaped left the job Running under a five-minute lease.
        var record = await WaitUntil.ValueAsync(
            () => jobs.PeekAsync(jobId).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the released job to run again and finish");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        jobs.Threw.ShouldBeTrue();
        handler.Calls.ShouldBe(2);
        record!.Status.ShouldBe(JobStatus.Completed);
        record.Attempt.ShouldBe(2);
    }

    [Fact]
    public async Task A_store_error_while_failing_the_last_attempt_still_fails_the_job()
    {
        var jobs = new ThrowOnceJobStore(StoreCall.Complete);
        var handler = new FailingHandler(failures: int.MaxValue, jobs.Arm);
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 1, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5));

        await worker.StartAsync(TestContext.Current.CancellationToken);

        var record = await WaitUntil.ValueAsync(
            () => jobs.PeekAsync(jobId).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the failed job to be closed");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        jobs.Threw.ShouldBeTrue();
        handler.Calls.ShouldBe(1);
        record!.Status.ShouldBe(JobStatus.Failed);
        record.Attempt.ShouldBe(1);
        record.ErrorMessage.ShouldNotBeNull();
        record.ErrorMessage.ShouldNotStartWith(JobErrorCodes.AttemptsExhausted);
    }

    /// <summary>
    /// The completion retry stops where this worker can no longer prove its
    /// lease: past that point another worker may own the job, and a store
    /// write carries no owner check. The job then takes the lease-expiry path.
    /// </summary>
    [Fact]
    public async Task A_completion_the_store_keeps_refusing_is_left_to_lease_expiry()
    {
        var clock = ManualClock.WithSystemTimers(systemTimestamp: false);
        var jobs = new RefusingCompletionJobStore(clock);
        var handler = new CountingHandler(jobs.Arm);
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 1, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5), clock);

        await worker.StartAsync(TestContext.Current.CancellationToken);

        await WaitUntil.TrueAsync(() => jobs.RefusedCompletions >= 2, "the worker to retry the refused completion");

        // The lease runs out on the store's clock and on the worker's.
        clock.Advance(TimeSpan.FromMinutes(6));

        var record = await WaitUntil.ValueAsync(
            () => jobs.PeekAsync(jobId).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the expired job to be re-leased and closed");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.Calls.ShouldBe(1);
        record!.Status.ShouldBe(JobStatus.Failed);
        record.Attempt.ShouldBe(2);
        record.ErrorMessage.ShouldNotBeNull();
        record.ErrorMessage.ShouldStartWith(JobErrorCodes.AttemptsExhausted);
    }

    [Fact]
    public async Task Stopping_the_worker_ends_the_completion_retries()
    {
        var jobs = new RefusingCompletionJobStore();
        var handler = new CountingHandler(jobs.Arm);
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 1, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5));

        await worker.StartAsync(TestContext.Current.CancellationToken);

        await WaitUntil.TrueAsync(() => jobs.RefusedCompletions >= 2, "the worker to retry the refused completion");

        using var stopBound = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stopBound.CancelAfter(WaitUntil.DefaultTimeout); // cancel: bound

        await worker.StopAsync(stopBound.Token);

        (worker.ExecuteTask?.IsCompleted ?? false).ShouldBeTrue("a retry loop that ignores shutdown holds the host open");

        var record = await jobs.PeekAsync(jobId);

        handler.Calls.ShouldBe(1);
        record!.Status.ShouldBe(JobStatus.Running);
    }

    /// <summary>
    /// A worker whose renewal the store refuses has lost the job: it tells the handler, writes
    /// nothing, counts nothing and publishes nothing. The worker that took the job over does all four.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handler_is_cancelled_when_a_renewal_is_refused(bool handlerReturnsNormally)
    {
        // 🚨 The store's clock is frozen. The store answers "refused" to the renewal but still shows the attempt as running,
        // and it hands a running job whose lease has run out to the next poll. On the real clock that made the assertion
        // below a race between the worker letting go and the lease running out, and a loaded machine lost it; a lease that
        // cannot run out leaves the worker as the only thing that decides whether the job is run again.
        var clock = ManualClock.WithSystemTimers(systemTimestamp: false);
        var jobs = new LeaseLossJobStore(clock) { Renewal = RenewalAnswer.Refuse };
        var handler = new StopsWhenCancelledHandler(handlerReturnsNormally);
        var publisher = new RecordingPublisher();
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters.Meter);
        using var metrics = new TraconMetrics(meters, TenantTaggedMetricsOptions.Create());

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, TimeSpan.FromMilliseconds(300), clock, metrics: metrics, publisher: publisher, logger: logger);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await AttemptEndedAsync(jobs);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.LeaseLost);
        handler.Calls.ShouldBe(1, "the lost attempt must not be run again by its own worker");

        // One warning says why; the handler's cancellation is not reported as a failed job.
        logger.Entries.ShouldContain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("no longer holds the lease", StringComparison.Ordinal));
        logger.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Error);
        jobs.CompleteCalls.ShouldBe(0, "a worker that lost its lease would close the attempt of the worker that holds it");
        jobs.ReleaseCalls.ShouldBe(0, "a worker that lost its lease would requeue the attempt of the worker that holds it");
        collector.Tags(TraconDiagnostics.JobCounterName).ShouldBeEmpty("the worker that holds the job counts it");
        publisher.Published.ShouldBeEmpty("the worker that holds the job publishes its outcome");

        // Nothing was written: the store still shows the attempt this worker started.
        var record = (await jobs.PeekAsync(jobId)).ShouldNotBeNull();

        record.Status.ShouldBe(JobStatus.Running);
        record.Attempt.ShouldBe(1);
    }

    /// <summary>
    /// The other half of the rule above: a worker that gave a lease up does not run the job again, and the store does hand
    /// the job out again once the lease runs out on the store's own clock, as a new attempt.
    /// </summary>
    [Fact]
    public async Task A_lost_lease_is_handed_out_again_once_it_lapses_on_the_stores_clock()
    {
        var lease = TimeSpan.FromMilliseconds(300);
        var clock = ManualClock.WithSystemTimers(systemTimestamp: false);
        var jobs = new LeaseLossJobStore(clock) { Renewal = RenewalAnswer.Refuse };
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, lease, clock);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await AttemptEndedAsync(jobs);

        // The lease is whole on the store's clock, so the lost attempt is still the job's.
        handler.Calls.ShouldBe(1);

        clock.Advance(lease + TimeSpan.FromMilliseconds(1));

        await WaitUntil.TrueAsync(() => handler.Calls == 2, "the job whose lease ran out to be handed out again");
        await AttemptEndedAsync(jobs);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // The second attempt lost its lease the same way (the store refused its renewal too), on a clock that has not moved
        // since: nothing handed it out a third time.
        handler.Calls.ShouldBe(2);
        jobs.RefusedRenewals.ShouldBe(2);
        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.LeaseLost);

        var record = (await jobs.PeekAsync(jobId)).ShouldNotBeNull();

        record.Status.ShouldBe(JobStatus.Running);
        record.Attempt.ShouldBe(2);
    }

    /// <summary>
    /// Renewals that fail past the point the lease can be proven leave the worker unable to say
    /// whether another worker holds the job. It stops the handler rather than guess.
    /// </summary>
    [Fact]
    public async Task Handler_is_cancelled_when_the_lease_cannot_be_proven()
    {
        // 🚨 Two clocks. The worker runs on the real one, so the time it can prove its lease runs out. The store's clock
        // never moves, so the lease the worker gave up is still whole there: on the real clock it lapsed 300 ms after it
        // was taken, and a loaded machine that took longer than that to reach StopAsync let the worker's next poll lease
        // the job again, which then read Leased instead of Running.
        var storeClock = new ManualClock();
        var jobs = new LeaseLossJobStore(storeClock) { Renewal = RenewalAnswer.Throw };
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, storeClock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, TimeSpan.FromMilliseconds(300));

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await AttemptEndedAsync(jobs);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.LeaseLost);
        jobs.RenewCalls.ShouldBeGreaterThanOrEqualTo(1, "the worker tried before it gave the lease up");
        jobs.CompleteCalls.ShouldBe(0);
        jobs.ReleaseCalls.ShouldBe(0);
        (await jobs.PeekAsync(jobId))!.Status.ShouldBe(JobStatus.Running);
    }

    /// <summary>One missed renewal is inside the margin a third of the lease leaves; it is not a lost lease.</summary>
    [Fact]
    public async Task A_transient_store_error_in_renewal_does_not_lose_the_lease()
    {
        // 🚨 The clock is never advanced. The renewal timer still ticks in real time (a TimeProvider that does not
        // override CreateTimer uses the system timer), but the time a lease may go unproven is read from this clock.
        // On the real clock the margin was one renewal interval, 300 ms: a tick that a loaded machine delayed by that
        // much made the worker drop a healthy lease, the renewals stopped at one, and the wait below ran out its 30 s.
        var clock = ManualClock.WithSystemTimers(systemTimestamp: false);
        var jobs = new LeaseLossJobStore(clock) { Renewal = RenewalAnswer.ThrowOnce };
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 1, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, TimeSpan.FromMilliseconds(900), clock);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await handler.Started.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        // The first renewal throws, the second succeeds: three calls mean the lease survived the miss.
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 3, "the lease to be renewed after the missed renewal");

        handler.WasCancelled.ShouldBeFalse("a single missed renewal stopped a healthy handler");

        handler.Release();

        var record = await WaitUntil.ValueAsync(
            () => jobs.PeekAsync(jobId).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the job to finish");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        record!.Status.ShouldBe(JobStatus.Completed);
    }

    /// <summary>
    /// A cancelled job refuses a renewal too (cancelling clears the lease). That is the cancel watch's case:
    /// telling the handler its lease was lost would leave a cancelled job's checkpoints behind, and the job
    /// would not be counted as cancelled.
    /// </summary>
    [Fact]
    public async Task A_renewal_refused_because_the_job_was_cancelled_is_not_a_lost_lease()
    {
        // On a manual clock the renewal tick (every 100 ms) is the only timer that comes due before the cancel watch (every
        // 1.5 s) does. With real timers a stall of a second and a half in the test process let the watch cancel the
        // handler first, the renewal was never refused, and the test waited its whole bound for it.
        var clock = new ManualClock();
        var jobs = new LeaseLossJobStore(clock);
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters.Meter);
        using var metrics = new TraconMetrics(meters, TenantTaggedMetricsOptions.Create());

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());
        var watch = TimeSpan.FromMilliseconds(1500);

        using var worker = CreateWorker(jobs, host, TimeSpan.FromMilliseconds(300), clock, metrics: metrics, pollInterval: watch);

        await StartAttemptAsync(worker, clock, handler.Started, watch);

        (await jobs.CancelInnerAsync(jobId)).ShouldBeTrue();

        clock.Advance(TimeSpan.FromMilliseconds(100));
        await WaitUntil.TrueAsync(() => jobs.RefusedRenewals >= 1, "the store to refuse the cancelled job's renewal");

        // The refusal does not stop the handler: the cancel watch does, at its next tick.
        clock.Advance(watch);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.Cancelled, "the job was cancelled; its lease was not lost");

        await AttemptEndedOnClockAsync(jobs, clock, jobs.LeaseCalls);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        (await jobs.PeekAsync(jobId))!.Status.ShouldBe(JobStatus.Cancelled);
        collector.Tags(TraconDiagnostics.JobCounterName).ShouldHaveSingleItem()[TraconDiagnostics.Tags.JobStatus]
            .ShouldBe(nameof(JobStatus.Cancelled));
    }

    /// <summary>
    /// The renewal said the lease was fine and the write lost the race (the lease moved in between). The refusal is an answer:
    /// no retry, no metric, no outcome.
    /// </summary>
    [Fact]
    public async Task A_lost_lease_publishes_no_outcome_and_counts_no_job()
    {
        var jobs = new LeaseLossJobStore { RefuseWrites = true };
        var handler = new CountingHandler();
        var publisher = new RecordingPublisher();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters.Meter);
        using var metrics = new TraconMetrics(meters, TenantTaggedMetricsOptions.Create());

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, TimeSpan.FromMinutes(5), metrics: metrics, publisher: publisher);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => jobs.CompleteCalls >= 1, "the worker to try to complete the job");
        await AttemptEndedAsync(jobs);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        jobs.CompleteCalls.ShouldBe(1, "a refusal is an answer: the same call would be refused again");
        handler.Calls.ShouldBe(1);
        collector.Tags(TraconDiagnostics.JobCounterName).ShouldBeEmpty();
        publisher.Published.ShouldBeEmpty();
        (await jobs.PeekAsync(jobId))!.Status.ShouldBe(JobStatus.Running);
    }

    /// <summary>A failed attempt whose release is refused is not released again and does not run again.</summary>
    [Fact]
    public async Task A_release_the_store_refuses_is_not_tried_again()
    {
        var jobs = new LeaseLossJobStore { RefuseWrites = true };
        var handler = new FailingHandler(failures: int.MaxValue);
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, TimeSpan.FromMinutes(5));

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => jobs.ReleaseCalls >= 1, "the worker to try to release the job");
        await AttemptEndedAsync(jobs);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        jobs.ReleaseCalls.ShouldBe(1);
        handler.Calls.ShouldBe(1);
    }

    /// <summary>
    /// The store committed the completion and only its answer was lost. The next try finds the job closed and the
    /// store answers <see langword="false"/> (the lease is gone), which must not read as another worker's job:
    /// the outcome is counted and published once.
    /// </summary>
    [Fact]
    public async Task A_completion_whose_answer_was_lost_is_still_counted_and_published()
    {
        var jobs = new LostAnswerJobStore();
        var handler = new CountingHandler(jobs.Arm);
        var publisher = new RecordingPublisher();
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters.Meter);
        using var metrics = new TraconMetrics(meters, TenantTaggedMetricsOptions.Create());

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, TimeSpan.FromMinutes(5), metrics: metrics, publisher: publisher, logger: logger);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => publisher.Published.Count > 0, "the worker to publish the completed job");
        await worker.StopAsync(TestContext.Current.CancellationToken);

        jobs.Threw.ShouldBeTrue("the lost answer was never raised, so the case proves nothing");
        (await jobs.PeekAsync(jobId))!.Status.ShouldBe(JobStatus.Completed);
        collector.Tags(TraconDiagnostics.JobCounterName).ShouldHaveSingleItem()[TraconDiagnostics.Tags.JobStatus]
            .ShouldBe(nameof(JobStatus.Completed));
        publisher.Published.ShouldBe(["job.completed"]);
        logger.Entries.ShouldNotContain(entry => entry.Message.Contains("no longer holds the lease", StringComparison.Ordinal));
    }

    /// <summary>
    /// A refused renewal whose status read fails cannot be told apart from a cancelled job, so the lease is given up
    /// only when it can no longer be proven. The handler is stopped then, as it is for renewals that fail.
    /// </summary>
    [Fact]
    public async Task A_refused_renewal_whose_status_read_fails_is_a_lost_lease_once_the_lease_cannot_be_proven()
    {
        // The store's clock never moves, as in Handler_is_cancelled_when_the_lease_cannot_be_proven: the given-up lease
        // stays whole there, so the worker does not lease the job a second time before StopAsync.
        var storeClock = new ManualClock();
        var jobs = new LeaseLossJobStore(storeClock) { Renewal = RenewalAnswer.Refuse, GetFails = true };
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, storeClock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, TimeSpan.FromMilliseconds(300));

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await AttemptEndedAsync(jobs);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.LeaseLost);
        jobs.RefusedRenewals.ShouldBeGreaterThanOrEqualTo(1, "the worker asked before it gave the lease up");
        jobs.CompleteCalls.ShouldBe(0);
        jobs.ReleaseCalls.ShouldBe(0);
    }

}
