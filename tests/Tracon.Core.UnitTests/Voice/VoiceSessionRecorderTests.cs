using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Voice;

/// <summary>
/// The edges of how the observers of an ended voice conversation are called: together, each on its own, never failing the
/// caller, and never waited for past the budget.
/// </summary>
/// <remarks>
/// The path through a real socket is measured in <c>VoiceSessionObserverTests</c>; these are the cases a socket cannot cause on
/// demand (an observer that throws before it returns a task, one that ignores its token).
/// </remarks>
public sealed class VoiceSessionRecorderTests
{
    private static readonly VoiceSessionRecord Record = new()
    {
        Id = Guid.NewGuid(),
        TenantId = "default",
        SessionId = "session-1",
        AgentName = "agent",
        StartedAt = new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero),
        EndedAt = new DateTimeOffset(2026, 11, 29, 9, 5, 0, TimeSpan.Zero),
        EndReason = VoiceSessionEndReason.Client,
    };

    [Fact]
    public async Task With_no_observer_the_notice_costs_nothing()
    {
        var clock = new ManualClock();
        var recorder = Create(clock, new StubStore());

        await recorder.NotifyEndedAsync(Record, recordSaved: true);

        // No budget timer was armed for nobody.
        clock.Pending.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_observers_are_called_together_and_not_one_after_the_other()
    {
        var clock = new ManualClock();
        var first = new Gate();
        var second = new Gate();
        var recorder = Create(clock, new StubStore(), first, second);

        var notice = recorder.NotifyEndedAsync(Record, recordSaved: true).AsTask();

        // Both are running although the first has not returned: one slow observer does not queue the next one behind it.
        await first.Entered;
        await second.Entered;
        notice.IsCompleted.ShouldBeFalse();

        first.Release();
        second.Release();
        await notice;

        first.Told.ShouldHaveSingleItem().Record.ShouldBe(Record);
        second.Told.ShouldHaveSingleItem().RecordSaved.ShouldBeTrue();
    }

    [Fact]
    public async Task An_observer_that_throws_before_it_returns_a_task_does_not_stop_the_others()
    {
        var logger = new CollectingLogger();
        var healthy = new Gate();
        var recorder = Create(new ManualClock(), new StubStore(), logger, new ThrowingObserver(), healthy);

        healthy.Release();

        await recorder.NotifyEndedAsync(Record, recordSaved: false);

        healthy.Told.ShouldHaveSingleItem().RecordSaved.ShouldBeFalse();
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("ThrowingObserver");
    }

    [Fact]
    public async Task An_observer_that_returns_a_failed_task_is_logged_and_nothing_escapes()
    {
        var logger = new CollectingLogger();
        var failing = new Gate();
        var recorder = Create(new ManualClock(), new StubStore(), logger, failing);

        failing.Fail(new InvalidOperationException("the observer's task failed"));

        await recorder.NotifyEndedAsync(Record, recordSaved: true);

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("failed for session session-1");
    }

    [Fact]
    public async Task An_observer_that_ignores_its_token_is_left_behind_when_the_budget_is_spent()
    {
        var clock = new ManualClock();
        var logger = new CollectingLogger();
        var stubborn = new Gate { IgnoresToken = true };
        var recorder = Create(clock, new StubStore(), logger, stubborn);

        var notice = recorder.NotifyEndedAsync(Record, recordSaved: true).AsTask();

        await stubborn.Entered;
        clock.Pending.ShouldContain(VoiceSessionRecorder.ObserverBudget);

        clock.Advance(VoiceSessionRecorder.ObserverBudget);

        // The notice is over although the observer is not: it is not waited for any longer.
        await notice;
        stubborn.TokenWasCancelled.ShouldBeTrue();
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("did not return within");

        stubborn.Fail(new InvalidOperationException("it failed after it was left behind"));
    }

    [Fact]
    public async Task An_observer_that_blocks_before_it_returns_does_not_stop_the_others_and_is_left_behind_at_the_budget()
    {
        var clock = new ManualClock();
        var logger = new CollectingLogger();
        using var blocking = new BlockingObserver();
        var healthy = new Gate();
        var recorder = Create(clock, new StubStore(), logger, blocking, healthy);

        healthy.Release();

        try
        {
            // The notice is started on a pool thread of the test's own: a call that blocks the thread it is made on must not
            // take the test with it, whichever way the recorder starts its observers.
            var notice = Task.Run(() => recorder.NotifyEndedAsync(Record, recordSaved: true).AsTask(), TestContext.Current.CancellationToken);

            // The bound only turns an observer that holds the others back into a failure instead of a hang.
            await blocking.Entered.WaitAsync(Bound, TestContext.Current.CancellationToken);
            await healthy.Entered.WaitAsync(Bound, TestContext.Current.CancellationToken);

            // 🚨 Entered is set while the healthy call still runs on its pool thread: the clock moved before it returned
            // and the recorder counted it as late too. Wait until it has returned.
            await healthy.Returned.WaitAsync(Bound, TestContext.Current.CancellationToken);
            clock.Pending.ShouldContain(VoiceSessionRecorder.ObserverBudget);

            clock.Advance(VoiceSessionRecorder.ObserverBudget);

            await notice.WaitAsync(Bound, TestContext.Current.CancellationToken);

            healthy.Told.ShouldHaveSingleItem();
            logger.Warnings.ShouldHaveSingleItem().ShouldContain("did not return within");
        }
        finally
        {
            blocking.Release();
        }
    }

    [Fact]
    public async Task A_notice_queued_in_the_background_is_waited_for_by_the_drain_and_costs_the_budget_once()
    {
        var clock = new ManualClock();
        var hung = new Gate();
        var recorder = Create(clock, new StubStore(), hung);

        // Two sessions end together: two notices, each with the same observer hung.
        recorder.QueueEnded(Record, recordSaved: true);
        recorder.QueueEnded(Record, recordSaved: true);

        var drained = recorder.DrainQueuedAsync();

        await WaitUntil.TrueAsync(() => hung.Told.Count == 2, "both notices to reach the observer");
        drained.IsCompleted.ShouldBeFalse();

        // One budget ends both: the notices ran together.
        clock.Pending.Count(static due => due == VoiceSessionRecorder.ObserverBudget).ShouldBe(2);
        clock.Advance(VoiceSessionRecorder.ObserverBudget);

        await drained.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task The_budget_is_spent_once_for_all_the_observers_and_does_not_outlast_the_notice()
    {
        var clock = new ManualClock();
        var hungOne = new Gate();
        var hungTwo = new Gate();
        var recorder = Create(clock, new StubStore(), hungOne, hungTwo);

        var notice = recorder.NotifyEndedAsync(Record, recordSaved: true).AsTask();

        await hungOne.Entered;
        await hungTwo.Entered;

        // One timer for the whole notice, not one for each observer.
        clock.Pending.Count(static due => due == VoiceSessionRecorder.ObserverBudget).ShouldBe(1);

        clock.Advance(VoiceSessionRecorder.ObserverBudget);
        await notice;

        hungOne.TokenWasCancelled.ShouldBeTrue();
        hungTwo.TokenWasCancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task The_budget_timer_does_not_outlive_a_notice_that_finished_in_time()
    {
        var clock = new ManualClock();
        var observer = new Gate();
        var recorder = Create(clock, new StubStore(), observer);

        var notice = recorder.NotifyEndedAsync(Record, recordSaved: true).AsTask();

        await observer.Entered;
        clock.Pending.ShouldContain(VoiceSessionRecorder.ObserverBudget);

        observer.Release();
        await notice;

        clock.Pending.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_record_the_store_took_is_saved_and_one_it_refused_is_reported_as_not_saved()
    {
        var logger = new CollectingLogger();
        var taken = Create(new ManualClock(), new StubStore(), logger);
        var refused = Create(new ManualClock(), new StubStore { Throws = new IOException("the database is down") }, logger);

        (await taken.TrySaveAsync(Record)).ShouldBeTrue();
        logger.Warnings.ShouldBeEmpty();

        (await refused.TrySaveAsync(Record)).ShouldBeFalse();
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("could not be written");
    }

    /// <summary>The failure bound of a wait the test makes on a real thread; it turns a hang into a failure, it is not a budget.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static VoiceSessionRecorder Create(ManualClock clock, IVoiceSessionStore store, params IVoiceSessionObserver[] observers)
        => Create(clock, store, new CollectingLogger(), observers);

    private static VoiceSessionRecorder Create(
        ManualClock clock,
        IVoiceSessionStore store,
        CollectingLogger logger,
        params IVoiceSessionObserver[] observers)
        => new(store, observers, logger, clock);

    private sealed class StubStore : IVoiceSessionStore
    {
        public Exception? Throws { get; init; }

        public ValueTask SaveAsync(VoiceSessionRecord record, CancellationToken cancellationToken = default)
            => Throws is null ? ValueTask.CompletedTask : throw Throws;

        public ValueTask<IReadOnlyList<VoiceSessionRecord>> QueryAsync(
            string tenantId,
            VoiceSessionQuery query,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<VoiceSessionRecord>>([]);
    }

    /// <summary>An observer that holds the thread it is called on until the test lets it go, before it returns anything.</summary>
    private sealed class BlockingObserver : IVoiceSessionObserver, IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();

        public Task Entered => _entered.Task;

        public void Release() => _released.Set();

        public ValueTask OnEndedAsync(VoiceSessionEnded ended, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            _released.Wait(CancellationToken.None);

            return ValueTask.CompletedTask;
        }

        public void Dispose() => _released.Dispose();
    }

    private sealed class ThrowingObserver : IVoiceSessionObserver
    {
        public ValueTask OnEndedAsync(VoiceSessionEnded ended, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("thrown before a task exists");
    }

    /// <summary>An observer that runs until the test lets it go, fails it, or (when it cooperates) its token falls.</summary>
    private sealed class Gate : IVoiceSessionObserver
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IgnoresToken { get; init; }

        /// <summary>Completes when the call has returned, so a test advances the clock only after an observer is done.</summary>
        public Task Returned => _returned.Task;

        public bool TokenWasCancelled { get; private set; }

        public Task Entered => _entered.Task;

        public ConcurrentQueue<VoiceSessionEnded> Told { get; } = new();

        public void Release() => _released.TrySetResult();

        public void Fail(Exception exception) => _released.TrySetException(exception);

        public async ValueTask OnEndedAsync(VoiceSessionEnded ended, CancellationToken cancellationToken = default)
        {
            try
            {
                await OnEndedCoreAsync(ended, cancellationToken);
            }
            finally
            {
                _returned.TrySetResult();
            }
        }

        private async ValueTask OnEndedCoreAsync(VoiceSessionEnded ended, CancellationToken cancellationToken)
        {
            Told.Enqueue(ended);
            _entered.TrySetResult();

            using var registration = cancellationToken.Register(() => TokenWasCancelled = true);

            if (IgnoresToken)
            {
                await _released.Task;

                return;
            }

            using var cancellation = cancellationToken.Register(() => _released.TrySetCanceled(cancellationToken));

            await _released.Task;
        }
    }

    private sealed class CollectingLogger : ILogger<VoiceSessionRecorder>
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public IReadOnlyCollection<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _warnings.Enqueue($"{formatter(state, exception)} {exception}");
            }
        }
    }
}
