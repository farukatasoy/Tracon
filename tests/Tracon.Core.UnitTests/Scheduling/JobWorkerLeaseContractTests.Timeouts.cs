using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Scheduling;

// JobWorkerLeaseContractTests: retry delays and hanging store-call timeouts.
public sealed partial class JobWorkerLeaseContractTests
{
    /// <summary>
    /// A refused renewal whose status read comes back after the attempt ended is not a lost lease either.
    /// </summary>
    /// <remarks>
    /// The loop reads the job to tell a cancel from a lost lease. The read is held until the job has completed; it then
    /// finds a closed job, which is neither cancelled nor gone, and the loop took it for a job another worker finished.
    /// </remarks>
    [Fact]
    public async Task A_status_read_answered_after_the_attempt_ended_is_not_a_lost_lease()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock) { RefuseRenewalsAtOnce = true, HoldStatusReadAfterRefusal = true };
        var handler = new BlockingHandler();
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        // The cancel watch polls at the same interval, and it reads the job too: an hour keeps it silent while the test
        // runs, so the status read that is held is the renewal loop's.
        var hour = TimeSpan.FromHours(1);

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: hour, logger: logger);

        await StartAttemptAsync(worker, clock, handler.Started, hour);

        // The renewal is refused at once, and the status read the loop makes next is held.
        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.StatusReadHeld, "the loop to ask for the job's status");

        handler.Release();
        await WaitUntil.ValueAsync(
            () => jobs.PeekAsync(jobId).AsTask(),
            static job => job?.Status == JobStatus.Completed,
            "the job to complete");

        jobs.ReleaseStatusRead();

        await SettleAsync();
        await worker.StopAsync(TestContext.Current.CancellationToken);

        logger.Entries.ShouldNotContain(
            entry => entry.Level == LogLevel.Warning && entry.Message.Contains("no longer holds the lease", StringComparison.Ordinal),
            "the attempt had ended: the job read back is the one this worker closed");
    }

    /// <summary>
    /// A renewal refused between the moment the store commits the completion and the moment the worker has its answer is
    /// not a lost lease: the job it reads is the one this attempt just closed.
    /// </summary>
    /// <remarks>
    /// The renewal is stopped when the worker has the answer of its write, not when the store commits it. A renewal sent in
    /// between is refused because the job is closed; the loop read the job back, found it past this attempt's work and
    /// still gave the lease up. With an answer that was lost, the retry that follows then found the lease given up and
    /// returned without counting or publishing the outcome.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_renewal_refused_between_the_commit_of_the_completion_and_its_answer_is_not_a_lost_lease(bool answerLost)
    {
        var clock = new ManualClock();
        var jobs = new CommittedCompletionJobStore(clock) { AnswerLost = answerLost };
        var handler = new BlockingHandler();
        var logger = new CollectingLogger();
        var publisher = new RecordingPublisher();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        // An hour keeps the cancel watch silent, so the status read that is counted is the renewal loop's.
        var hour = TimeSpan.FromHours(1);

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: hour, publisher: publisher, logger: logger);

        await StartAttemptAsync(worker, clock, handler.Started, hour);

        // The store has committed the completion and the worker has no answer yet; the renewal comes due.
        handler.Release();
        await jobs.Committed.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.StatusReads >= 1, "the renewal loop to read the job after the refusal");
        await SettleAsync();

        jobs.ReleaseAnswer();

        await WaitUntil.TrueAsync(
            () =>
            {
                // A lost answer is tried again after a wait on the worker's clock.
                clock.Advance(TimeSpan.FromSeconds(1));

                return publisher.Published.Count > 0;
            },
            "the worker to publish the completed job");
        await worker.StopAsync(TestContext.Current.CancellationToken);

        (await jobs.PeekAsync(jobId))!.Status.ShouldBe(JobStatus.Completed);
        publisher.Published.ShouldBe(["job.completed"]);
        logger.Entries.ShouldNotContain(
            entry => entry.Level == LogLevel.Warning && entry.Message.Contains("no longer holds the lease", StringComparison.Ordinal),
            "the job the renewal found closed was closed by this attempt");
    }

    // ---- The delay a handler asks for ----

    /// <summary>
    /// A handler that asks for a retry delay the store cannot take does not leave the job running: the worker brings the
    /// delay into range, says so, and releases the job.
    /// </summary>
    /// <remarks>
    /// <see cref="JobRetryException.RetryAfter"/> reached the store as it was written. A delay of
    /// <see cref="TimeSpan.MaxValue"/> made the store throw, the release was retried until the lease window closed, and the
    /// job stayed Running for as long as its lease lasted.
    /// </remarks>
    [Fact]
    public async Task A_retry_delay_longer_than_the_store_accepts_is_brought_to_the_longest_one()
    {
        var jobs = new InMemoryJobStore();
        var handler = new RetryAfterHandler(TimeSpan.MaxValue);
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));
        var queuedAt = DateTimeOffset.UtcNow;

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, queuedAt);

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5), logger: logger);

        await worker.StartAsync(TestContext.Current.CancellationToken);

        var record = await WaitUntil.ValueAsync(
            () => jobs.GetAsync(TenantId, jobId, TestContext.Current.CancellationToken).AsTask(),
            static job => job is { Attempt: 1, Status: JobStatus.Pending },
            "the job to be released for another attempt");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.Calls.ShouldBe(1, "the job is not due for sixty-eight years");
        record!.ScheduledFor.ShouldBeGreaterThan(queuedAt + TimeSpan.FromDays(365 * 60));
        record.ScheduledFor.ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(2_147_483_647_000L));
        logger.Entries.ShouldContain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("outside the range", StringComparison.Ordinal));
    }

    /// <summary>A negative delay is not a wait: the worker takes it as "at once", says so, and the job runs again.</summary>
    [Fact]
    public async Task A_negative_retry_delay_is_taken_as_at_once()
    {
        var jobs = new InMemoryJobStore();
        var handler = new RetryAfterHandler(TimeSpan.FromHours(-1));
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, leaseDuration: TimeSpan.FromMinutes(5), logger: logger);

        await worker.StartAsync(TestContext.Current.CancellationToken);

        var record = await WaitUntil.ValueAsync(
            () => jobs.GetAsync(TenantId, jobId, TestContext.Current.CancellationToken).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the job to run again and finish");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.Calls.ShouldBe(2);
        record!.Status.ShouldBe(JobStatus.Completed);
        record.Attempt.ShouldBe(2);
        logger.Entries.ShouldContain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("outside the range", StringComparison.Ordinal));
    }

    /// <summary>
    /// A completion call that neither answers nor throws is given up when the lease the worker could prove has run out,
    /// and the job is left to lease expiry.
    /// </summary>
    /// <remarks>
    /// The retry loop stopped trying again at the end of its window, but the call it was waiting in had no limit of its
    /// own: a store that hung held the attempt, the worker's slot and the lease renewal for ever, and the job stayed
    /// Running.
    /// </remarks>
    [Fact]
    public async Task A_completion_call_that_never_returns_is_given_up_with_the_lease()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock) { HoldCall = 0, HoldCompletion = true };
        var handler = new BlockingHandler();
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll, logger: logger);

        await StartAttemptAsync(worker, clock, handler.Started);

        handler.Release();
        await WaitUntil.TrueAsync(() => jobs.CompleteCalls >= 1, "the completion to be sent");

        logger.Entries.ShouldNotContain(entry => entry.Level == LogLevel.Error, "the call has had no time yet");

        // A lease's worth of time on the clock: the call may take no longer than the lease it was made under.
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualLease), "the worker to start timing the call");
        clock.Advance(ManualLease);

        await WaitUntil.TrueAsync(
            () => logger.Entries.Any(entry => entry.Level == LogLevel.Error && entry.Message.Contains("could not complete it", StringComparison.Ordinal)),
            "the worker to give the completion call up");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        jobs.CompleteCalls.ShouldBe(1, "the window had closed: the worker does not send the completion again");

        var record = (await jobs.PeekAsync(jobId)).ShouldNotBeNull();

        record.Status.ShouldBe(JobStatus.Running, "the job is left to lease expiry, which leases it again and counts the attempt");
    }

    /// <summary>The release-for-retry call is bounded in the same way as the completion: a handler that failed is not held for ever either.</summary>
    [Fact]
    public async Task A_release_call_that_never_returns_is_given_up_with_the_lease()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock) { HoldCall = 0, HoldRelease = true };
        var handler = new FailingHandler(failures: 1);
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll, logger: logger);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualPoll), "the worker to arm its poll timer");
        clock.Advance(ManualPoll);

        await WaitUntil.TrueAsync(() => jobs.ReleaseCalls >= 1, "the release to be sent");

        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualLease), "the worker to start timing the call");
        clock.Advance(ManualLease);

        await WaitUntil.TrueAsync(
            () => logger.Entries.Any(entry => entry.Level == LogLevel.Error && entry.Message.Contains("could not release it", StringComparison.Ordinal)),
            "the worker to give the release call up");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        jobs.ReleaseCalls.ShouldBe(1);
    }

    /// <summary>
    /// A status read that neither answers nor throws, made while the finalization runs, does not hold the job either:
    /// the renewal goes on during the finalization, so a read that hung kept the lease alive and the job Running.
    /// </summary>
    [Fact]
    public async Task A_status_read_that_never_returns_does_not_hold_the_release_back()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock) { HoldCall = 0 };
        var handler = new FailingHandler(failures: 1, onCall: jobs.HoldStatusReads);
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll, logger: logger);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualPoll), "the worker to arm its poll timer");
        clock.Advance(ManualPoll);

        // The handler failed and the worker reads the job's status before it writes: that read does not answer.
        await WaitUntil.TrueAsync(() => handler.Calls >= 1, "the handler to fail");
        jobs.ReleaseCalls.ShouldBe(0, "the read has not been given up yet");

        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualLease), "the worker to start timing the call");
        clock.Advance(ManualLease);

        await WaitUntil.TrueAsync(() => jobs.ReleaseCalls >= 1, "the worker to give the read up and release the job");
        await worker.StopAsync(TestContext.Current.CancellationToken);

        logger.Entries.ShouldContain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("Could not read job", StringComparison.Ordinal));
    }

    /// <summary>A store that honors its token is stopped when the worker gives the call up, and a call that fails afterwards leaves nothing unobserved.</summary>
    [Fact]
    public async Task A_completion_call_the_worker_gave_up_is_cancelled_and_leaves_no_unobserved_exception()
    {
        var jobs = new StuckRenewalJobStore(new ManualClock()) { HoldCall = 0, HoldCompletion = true, HonorsToken = true };

        await GiveUpOnTheCompletionAsync(jobs);

        // The worker cancels the call it gave up with CancelAsync, which runs the callbacks of the token on a pool thread: the
        // flag is set a moment after the worker returns, and a runner that is slow to schedule that thread read it too early.
        await WaitUntil.TrueAsync(() => jobs.WriteTokenCancelled, "the abandoned call to be cancelled");

        jobs.FailWrite(new InvalidOperationException("the completion broke after the worker gave it up"));

        UnobservedTaskGuard.ForceCollection();

        UnobservedTaskGuard.Take(static e => e.Message.Contains("broke after the worker gave it up", StringComparison.Ordinal))
            .ShouldBeEmpty("the abandoned completion failed and nobody looked at it");
    }

    /// <summary>Runs a worker until it has given up on a completion, in a frame of its own so that nothing of it stays reachable.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task GiveUpOnTheCompletionAsync(StuckRenewalJobStore jobs)
    {
        var clock = jobs.Clock;
        var handler = new BlockingHandler();
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll, logger: logger);

        await StartAttemptAsync(worker, clock, handler.Started);

        handler.Release();
        await WaitUntil.TrueAsync(() => jobs.CompleteCalls >= 1, "the completion to be sent");

        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualLease), "the worker to start timing the call");
        clock.Advance(ManualLease);

        await WaitUntil.TrueAsync(
            () => logger.Entries.Any(entry => entry.Level == LogLevel.Error && entry.Message.Contains("could not complete it", StringComparison.Ordinal)),
            "the worker to give the completion call up");
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    // --- Store calls made before the lease renewal starts, and by the handler through its context ---
    //
    // A call that neither answers nor throws used to hold the worker's slot for ever: nothing renews the lease before the
    // handler starts, so the job comes back to another worker once the lease runs out, but this worker never took another
    // one. Every such call is now given one lease, as the calls of the finalization are.

    /// <summary>
    /// A <c>MarkRunningAsync</c> that never answers is given up after one lease, its token is cancelled, and the job is run
    /// by the next attempt.
    /// </summary>
    [Fact]
    public async Task A_mark_running_call_that_never_answers_does_not_hold_the_slot_beyond_one_lease()
    {
        var clock = new ManualClock();
        var jobs = new HangingStartJobStore(clock) { HoldFirstMarkRunning = true };
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualPoll), "the worker to arm its poll timer");
        clock.Advance(ManualPoll);

        await WaitUntil.TrueAsync(() => jobs.MarkRunningCalls >= 1, "the mark-running call to be sent");
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualLease), "the worker to start timing the call");
        clock.Advance(ManualLease);

        await WaitUntil.TrueAsync(() => jobs.HeldCallCancelled, "the worker to cancel the call it gave up on");
        await RunSecondAttemptAsync(jobs, clock, handler);

        handler.Release();
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The same for the read of the job's items that comes right after the job is marked running.</summary>
    [Fact]
    public async Task An_item_listing_that_never_answers_does_not_hold_the_slot_beyond_one_lease()
    {
        var clock = new ManualClock();
        var jobs = new HangingStartJobStore(clock) { HoldFirstItemListing = true };
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualPoll), "the worker to arm its poll timer");
        clock.Advance(ManualPoll);

        await WaitUntil.TrueAsync(() => jobs.ItemListingCalls >= 1, "the item listing to be sent");
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualLease), "the worker to start timing the call");
        clock.Advance(ManualLease);

        await WaitUntil.TrueAsync(() => jobs.HeldCallCancelled, "the worker to cancel the call it gave up on");
        await RunSecondAttemptAsync(jobs, clock, handler);

        handler.Release();
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The same for the write that closes a job whose handler is not registered, which runs without a renewal too.</summary>
    [Fact]
    public async Task A_completion_without_running_that_never_answers_does_not_hold_the_slot_beyond_one_lease()
    {
        var clock = new ManualClock();
        var jobs = new HangingStartJobStore(clock) { HoldFirstCompletion = true };

        // No handler is registered for the job's key, so the worker closes the job as Failed without running anything.
        using var host = TestJobHandlerHost.For();

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualPoll), "the worker to arm its poll timer");
        clock.Advance(ManualPoll);

        await WaitUntil.TrueAsync(() => jobs.CompletionCalls >= 1, "the completion to be sent");
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualLease), "the worker to start timing the call");
        clock.Advance(ManualLease);

        await WaitUntil.TrueAsync(() => jobs.HeldCallCancelled, "the worker to cancel the call it gave up on");

        // The slot is free again: the next attempt leases the job and closes it.
        var record = await WaitUntil.ValueAsync(
            () =>
            {
                clock.Advance(ManualPoll);

                return jobs.PeekAsync(jobId).AsTask();
            },
            static job => job?.Status == JobStatus.Failed,
            "the next attempt to close the job");

        record!.Status.ShouldBe(JobStatus.Failed);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The handler's own store call is given one lease too: an item report that never answers ends in a timeout the handler sees,
    /// where it used to keep the job Running with the lease renewed for as long as the process lived.
    /// </summary>
    [Fact]
    public async Task An_item_report_the_handler_makes_that_never_answers_ends_in_a_timeout_after_one_lease()
    {
        var clock = new ManualClock();
        var jobs = new HangingStartJobStore(clock) { HoldFirstItemReport = true };
        var handler = new ReportsOneItemHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualPoll), "the worker to arm its poll timer");
        clock.Advance(ManualPoll);

        await WaitUntil.TrueAsync(() => jobs.ItemReportCalls >= 1, "the item report to be sent");
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(ManualLease), "the worker to start timing the call");
        clock.Advance(ManualLease);

        var failure = await handler.Outcome.Task.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        failure.ShouldBeOfType<TimeoutException>();
        // The token is cancelled on the thread pool, a moment after the handler has seen the timeout.
        await WaitUntil.TrueAsync(() => jobs.HeldCallCancelled, "the worker to cancel the call it gave up on");

        // The attempt failed with the timeout and is retried: the job is not stuck Running.
        var record = await WaitUntil.ValueAsync(
            () =>
            {
                clock.Advance(ManualPoll);

                return jobs.PeekAsync(jobId).AsTask();
            },
            static job => job is { Status: JobStatus.Completed or JobStatus.Failed },
            "the job to be retried and finished");

        record!.Status.ShouldBe(JobStatus.Completed);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

}
