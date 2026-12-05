using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Scheduling;

// JobWorkerLeaseContractTests: lease renewal timing and lost-lease handling.
public sealed partial class JobWorkerLeaseContractTests
{
    /// <summary>A refused completion whose status read fails counts and publishes nothing, and says why.</summary>
    [Fact]
    public async Task A_refused_write_whose_status_read_fails_is_not_counted()
    {
        var jobs = new LeaseLossJobStore { RefuseWrites = true, GetFails = true };
        var handler = new CountingHandler();
        var publisher = new RecordingPublisher();
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters.Meter);
        using var metrics = new TraconMetrics(meters, TenantTaggedMetricsOptions.Create());

        await EnqueueAsync(jobs, maxAttempts: 3, DateTimeOffset.UtcNow);

        using var worker = CreateWorker(jobs, host, TimeSpan.FromMinutes(5), metrics: metrics, publisher: publisher, logger: logger);

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => jobs.CompleteCalls >= 1, "the worker to try to complete the job");
        await AttemptEndedAsync(jobs);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        collector.Tags(TraconDiagnostics.JobCounterName).ShouldBeEmpty();
        publisher.Published.ShouldBeEmpty();
        logger.Entries.ShouldContain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("no longer holds the lease", StringComparison.Ordinal));
    }

    // ---- A renewal that never answers, and the lease it leaves unproven ----

    private static readonly TimeSpan ManualPoll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ManualLease = TimeSpan.FromSeconds(30);

    /// <summary>One third of <see cref="ManualLease"/>: the renewal interval, and the margin kept on the proven lease.</summary>
    private static readonly TimeSpan ManualInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A renewal call that never returns, to a store that ignores its token, costs the worker the lease at the moment it
    /// could no longer prove it, and the handler is told.
    /// </summary>
    /// <remarks>
    /// The renewal loop awaited the call without a time limit, and read how much of the lease it could still prove only
    /// when a call threw. A call that neither returned nor threw held the loop for ever: the handler kept running past the
    /// end of its lease while another worker took the job.
    /// </remarks>
    [Fact]
    public async Task A_renewal_call_that_never_returns_loses_the_lease()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock);
        var handler = new StopsWhenCancelledHandler();
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll, logger: logger);

        await StartAttemptAsync(worker, clock, handler.Started);

        // The first renewal tick: the call is made and does not answer.
        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");

        handler.WasCancelled.ShouldBeFalse("the lease is still provable: the call has had no time yet");

        // The tick came a third of the way in, so a third of the lease was left to prove: the call has that long.
        clock.Advance(ManualInterval);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.LeaseLost);
        jobs.RenewCalls.ShouldBe(1, "the loop does not send another renewal after it gave the lease up");
        jobs.CompleteCalls.ShouldBe(0, "a worker that lost its lease would close the attempt of the worker that holds it");
        jobs.ReleaseCalls.ShouldBe(0, "a worker that lost its lease would requeue the attempt of the worker that holds it");
        logger.Entries.ShouldContain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("no longer holds the lease", StringComparison.Ordinal));

        var record = (await jobs.PeekAsync(jobId)).ShouldNotBeNull();

        record.Status.ShouldBe(JobStatus.Running);
        record.Attempt.ShouldBe(1);
    }

    /// <summary>
    /// A store that honors its token is stopped when the worker gives the call up: the call is cancelled, and it ends with
    /// a cancellation nobody has to look at.
    /// </summary>
    [Fact]
    public async Task A_renewal_call_the_worker_gave_up_is_cancelled()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock) { HonorsToken = true };
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await StartAttemptAsync(worker, clock, handler.Started);

        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");

        jobs.CallTokenCancelled.ShouldBeFalse("the call was cancelled before its time was up");

        clock.Advance(ManualInterval);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => jobs.CallTokenCancelled, "the abandoned renewal call to be cancelled");
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The call the worker gave up fails later, and nobody awaits it: the worker has to have looked at it, or the failure
    /// surfaces as an unobserved task exception that fails the whole test run.
    /// </summary>
    [Fact]
    public async Task A_renewal_call_the_worker_gave_up_leaves_no_unobserved_exception_when_it_fails()
    {
        var jobs = new StuckRenewalJobStore(new ManualClock());

        await GiveUpOnTheRenewalAsync(jobs);

        jobs.Fail(new InvalidOperationException("the renewal broke after the worker gave it up"));

        UnobservedTaskGuard.ForceCollection();

        UnobservedTaskGuard.Take(static e => e.Message.Contains("broke after the worker gave it up", StringComparison.Ordinal))
            .ShouldBeEmpty("the abandoned renewal failed and nobody looked at it");
    }

    /// <summary>Runs a worker until it has given up on a renewal, in a frame of its own so that nothing of it stays reachable.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task GiveUpOnTheRenewalAsync(StuckRenewalJobStore jobs)
    {
        var clock = jobs.Clock;
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await StartAttemptAsync(worker, clock, handler.Started);

        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");

        clock.Advance(ManualInterval);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// An answer that comes after the worker gave the lease up does not give it back: the attempt stays lost, nothing is
    /// written for it, and the answer is not an error.
    /// </summary>
    [Fact]
    public async Task A_late_answer_to_a_renewal_does_not_undo_a_lost_lease()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock);
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await StartAttemptAsync(worker, clock, handler.Started);

        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");

        clock.Advance(ManualInterval);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        // The store answers "extended" a long time after the proof ran out.
        jobs.Answer(renewed: true);

        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.LeaseLost);
        jobs.CompleteCalls.ShouldBe(0);
        jobs.ReleaseCalls.ShouldBe(0);
        (await jobs.PeekAsync(jobId))!.Status.ShouldBe(JobStatus.Running);
    }

    /// <summary>
    /// A renewal that is slow but answers within the time the lease can still be proven is not a lost lease: the worker
    /// counts the answer, and the handler is not touched.
    /// </summary>
    [Fact]
    public async Task A_slow_renewal_that_answers_in_time_does_not_lose_the_lease()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock);
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await StartAttemptAsync(worker, clock, handler.Started);

        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");

        // One millisecond short of what the call is given. The call's own time is a timer on the clock: it is gone once
        // the loop has taken the answer, and only then does the clock move on to where the timer would have fired.
        clock.Advance(ManualInterval - TimeSpan.FromMilliseconds(1));

        var timers = clock.Pending.Count;

        jobs.Answer(renewed: true);
        await WaitUntil.TrueAsync(() => clock.Pending.Count < timers, "the loop to take the answer");

        // The answer was counted: the next tick comes a third after the one the call was sent at, and its renewal is
        // sent and answered by the store itself.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 2, "the next renewal to be sent");

        handler.WasCancelled.ShouldBeFalse("a renewal that answered in time lost the lease");

        handler.Release();

        var record = await WaitUntil.ValueAsync(
            () => jobs.PeekAsync(jobId).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the job to finish");

        await worker.StopAsync(TestContext.Current.CancellationToken);

        record!.Status.ShouldBe(JobStatus.Completed);
    }

    /// <summary>
    /// A renewal that comes after a missed one finds the point where the proof ends already reached, and is given half a
    /// margin: a store that answers within it keeps the lease.
    /// </summary>
    [Fact]
    public async Task A_renewal_after_a_missed_one_that_answers_within_half_the_margin_keeps_the_lease()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock) { HoldCall = 2, ThrowEarlierCalls = true };
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await StartAttemptAsync(worker, clock, handler.Started);

        // The first renewal throws: a miss, inside the margin. The second is sent exactly where the proof ends.
        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");
        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 2, "the second renewal to be sent");

        // One millisecond short of half the margin. The call's own time is a timer on the clock: it is gone once the loop
        // has taken the answer, and only then does the clock move to where the timer would have fired.
        clock.Advance((ManualInterval / 2) - TimeSpan.FromMilliseconds(1));

        var timers = clock.Pending.Count;

        jobs.Answer(renewed: true);
        await WaitUntil.TrueAsync(() => clock.Pending.Count < timers, "the loop to take the answer");

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await SettleAsync();

        handler.WasCancelled.ShouldBeFalse("a store that answered within half the margin lost the lease");

        handler.Release();
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A renewal that comes after a missed one and does not answer in half a margin loses the lease.</summary>
    [Fact]
    public async Task A_renewal_after_a_missed_one_that_does_not_answer_in_half_the_margin_loses_the_lease()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock) { HoldCall = 2, ThrowEarlierCalls = true };
        var handler = new StopsWhenCancelledHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await StartAttemptAsync(worker, clock, handler.Started);

        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");
        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 2, "the second renewal to be sent");

        // Half the margin less a millisecond is not enough to give the call up; the last millisecond is.
        clock.Advance((ManualInterval / 2) - TimeSpan.FromMilliseconds(1));
        await SettleAsync();

        handler.WasCancelled.ShouldBeFalse("the call was given up before its half margin was over");

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.LeaseLost);
        jobs.CompleteCalls.ShouldBe(0);
        jobs.ReleaseCalls.ShouldBe(0);
    }

    // ---- What happens when the lease is lost ----

    /// <summary>
    /// A callback the handler put on its own token that throws when the lease is lost does not end the renewal loop with
    /// an exception nobody sees: the failure is logged, and the handler is stopped all the same.
    /// </summary>
    /// <remarks>
    /// The handler's token is linked to the one the loop cancels, and a cancelled token runs its callbacks on the thread
    /// that cancelled it. The loop made that call from inside a catch block, so a callback that threw left the loop with
    /// the exception, and the task the loop runs as was dropped.
    /// </remarks>
    [Fact]
    public async Task A_callback_that_throws_when_the_lease_is_lost_does_not_end_the_loop_with_an_unseen_exception()
    {
        var clock = new ManualClock();
        var jobs = new LeaseLossJobStore(clock) { Renewal = RenewalAnswer.Throw };
        var handler = new ThrowingCallbackHandler();
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll, logger: logger);

        await StartAttemptAsync(worker, clock, handler.Started);

        // The renewals throw: the first tick is inside the margin, the second is where the lease can no longer be proven.
        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");
        clock.Advance(ManualInterval);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.LeaseLost);

        // The failure is logged, not lost: a callback that throws is the handler's own bug and must be findable.
        // The callback signals from inside the cancellation, and the worker logs what it threw once the cancellation
        // returns: the entry is awaited, not read at the moment the signal arrives.
        await WaitUntil.TrueAsync(
            () => logger.Entries.Any(
                static entry => entry.Level == LogLevel.Warning
                    && entry.Message.Contains("a callback on the handler's token threw", StringComparison.Ordinal)),
            "the warning about the callback that threw (the exception the callback threw was swallowed without a trace)");

        UnobservedTaskGuard.ForceCollection();

        UnobservedTaskGuard.Take(static e => e.Message.Contains("callback broke on the lost lease", StringComparison.Ordinal))
            .ShouldBeEmpty("the exception the callback threw left the renewal loop and nobody observed it");
    }

    /// <summary>
    /// A callback of the handler that throws <see cref="ObjectDisposedException"/> is the handler's bug as much as any other
    /// exception, and is logged: only the disposal of the renewal's own token source means "nobody is left to tell".
    /// </summary>
    /// <remarks>
    /// <para>
    /// The announcement catches <see cref="ObjectDisposedException"/> as "the attempt ended while the loop was answering".
    /// That catch reads like a net that also takes a callback's own <see cref="ObjectDisposedException"/>, but it does not:
    /// cancelling a source wraps what its callbacks throw in an <see cref="AggregateException"/>, and the only bare
    /// <see cref="ObjectDisposedException"/> is the one the disposed source itself throws. This test pins the half that
    /// matters for a handler's bug: a change that lets the callbacks' exceptions arrive bare turns it red instead of
    /// silencing them.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task A_callback_that_throws_an_ObjectDisposedException_when_the_lease_is_lost_is_logged_like_any_other()
    {
        var clock = new ManualClock();
        var jobs = new LeaseLossJobStore(clock) { Renewal = RenewalAnswer.Throw };
        var handler = new ThrowingCallbackHandler(static () => new ObjectDisposedException("the callback used a closed connection"));
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll, logger: logger);

        await StartAttemptAsync(worker, clock, handler.Started);

        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");
        clock.Advance(ManualInterval);
        await handler.Cancelled.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.ReasonWhenCancelled.ShouldBe(JobStopReason.LeaseLost);
        await WaitUntil.TrueAsync(
            () => logger.Entries.Any(
                static entry => entry.Level == LogLevel.Warning
                    && entry.Message.Contains("a callback on the handler's token threw", StringComparison.Ordinal)),
            "the warning about the callback that threw (an ObjectDisposedException the callback threw was swallowed as if the attempt had ended)");
    }

    /// <summary>
    /// The lease is lost and the time limit passes while the handler is still running: the lease wins, and nothing is
    /// written for the attempt, whatever the handler returns.
    /// </summary>
    /// <remarks>
    /// Both signals cancel the handler's token, and a handler that returns normally after both looks like a finished job.
    /// The reason the worker reads decides the outcome: a lost lease says the job is another worker's, a time limit says
    /// the attempt is this worker's to close. Only the first is allowed to write nothing.
    /// </remarks>
    [Fact]
    public async Task A_lease_lost_before_the_time_limit_passes_writes_nothing_for_the_attempt()
    {
        var clock = new ManualClock();
        var jobs = new LeaseLossJobStore(clock) { Renewal = RenewalAnswer.Refuse };
        var handler = new HoldsUntilReleasedHandler();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var now = clock.GetUtcNow();
        var jobId = Guid.NewGuid();

        await jobs.EnqueueAsync(
            new JobRecord
            {
                Id = jobId,
                TenantId = TenantId,
                HandlerKey = JobHandlerKeys.AgentBatch,
                TargetName = "lease-contract",
                Status = JobStatus.Pending,
                MaxAttempts = 3,
                MaxDuration = TimeSpan.FromSeconds(15),
                ScheduledFor = now,
                CreatedAt = now,
            },
            [],
            TestContext.Current.CancellationToken);

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll);

        await StartAttemptAsync(worker, clock, handler.Started);

        // The renewal at ten seconds is refused: the lease is lost, and the handler, which ignores its token, goes on.
        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RefusedRenewals >= 1, "the store to refuse the renewal");
        await WaitUntil.TrueAsync(() => handler.Signals!.Reason == JobStopReason.LeaseLost, "the worker to tell the handler the lease is lost");

        // The time limit passes too: sixteen seconds in, the limit of fifteen was counted from the start of the attempt. The
        // timer's callback runs on the thread that advances the clock, so the source is cancelled when this returns.
        clock.Advance(TimeSpan.FromSeconds(6));

        // The attempt is over once a poll finds the slot free and asks for another job: counted from before the handler is let go.
        var leaseCalls = jobs.LeaseCalls;

        handler.Release();

        await AttemptEndedOnClockAsync(jobs, clock, leaseCalls);
        await worker.StopAsync(TestContext.Current.CancellationToken);

        handler.ReasonWhenReleased.ShouldBe(JobStopReason.LeaseLost, "both signals fired and the lease outranks the time limit");
        jobs.CompleteCalls.ShouldBe(0, "a worker that lost its lease would close the attempt of the worker that holds it");
        jobs.ReleaseCalls.ShouldBe(0, "a worker that lost its lease would requeue the attempt of the worker that holds it");
        (await jobs.PeekAsync(jobId))!.Status.ShouldBe(JobStatus.Running);
    }

    /// <summary>
    /// A renewal that was in flight when the attempt ended and comes back refused is not a lost lease: the attempt wrote
    /// its outcome, and the refusal only says the job is closed.
    /// </summary>
    /// <remarks>
    /// The renewal call is held until the job has completed. The answer is "refused" because the job is closed, and
    /// treating it as a lost lease wrote a warning that this worker no longer holds a lease it had just used.
    /// </remarks>
    [Fact]
    public async Task A_renewal_answered_after_the_attempt_ended_is_not_a_lost_lease()
    {
        var clock = new ManualClock();
        var jobs = new StuckRenewalJobStore(clock);
        var handler = new BlockingHandler();
        var logger = new CollectingLogger();
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));

        var jobId = await EnqueueAsync(jobs, maxAttempts: 3, clock.GetUtcNow());

        using var worker = CreateWorker(jobs, host, ManualLease, clock, pollInterval: ManualPoll, logger: logger);

        await StartAttemptAsync(worker, clock, handler.Started);

        clock.Advance(ManualInterval);
        await WaitUntil.TrueAsync(() => jobs.RenewCalls >= 1, "the first renewal to be sent");

        // The handler finishes and the job completes while the renewal is still out.
        handler.Release();
        await WaitUntil.ValueAsync(
            () => jobs.PeekAsync(jobId).AsTask(),
            static job => job?.Status == JobStatus.Completed,
            "the job to complete");

        // The store answers the renewal: the job is closed, so it is refused.
        jobs.Answer(renewed: false);

        await SettleAsync();
        await worker.StopAsync(TestContext.Current.CancellationToken);

        logger.Entries.ShouldNotContain(
            entry => entry.Level == LogLevel.Warning && entry.Message.Contains("no longer holds the lease", StringComparison.Ordinal),
            "the attempt had ended: a refusal then is the job being closed");
    }

}
