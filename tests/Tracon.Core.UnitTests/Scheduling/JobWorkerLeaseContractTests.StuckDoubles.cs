using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Scheduling;

// JobWorkerLeaseContractTests: hanging and observing job-store doubles.
public sealed partial class JobWorkerLeaseContractTests
{
    /// <summary>Reports one item through its context, records how the first report ended, and completes on any later attempt.</summary>
    private sealed class ReportsOneItemHandler : IJobHandler
    {
        private int _calls;

        public TaskCompletionSource<Exception?> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _calls);

            try
            {
                await context.ReportItemAsync(
                    new JobItemResult { JobId = context.Job.Id, Seq = 0, Status = JobItemStatus.Completed },
                    cancellationToken);

                _ = Outcome.TrySetResult(null);
            }
            catch (Exception exception) when (attempt == 1)
            {
                _ = Outcome.TrySetResult(exception);

                throw;
            }
        }
    }

    private sealed class StopsWhenCancelledHandler(bool returnsNormally = false) : IJobHandler
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        private int _cancellations;

        public int Calls => Volatile.Read(ref _calls);

        public Task Started => _started.Task;

        public Task Cancelled => _cancelled.Task;

        public bool WasCancelled => _cancelled.Task.IsCompleted;

        public JobStopReason ReasonWhenCancelled { get; private set; }

        public void Release() => _release.TrySetResult();

        public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            _started.TrySetResult();

            var stopped = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // delay: simulated

            if (await Task.WhenAny(stopped, _release.Task) == _release.Task)
            {
                // Released by the test: the handler finishes its work.
                return;
            }

            // The reason of the FIRST cancellation. An expired lease lets the worker take the job again, and
            // that second call sees the worker stopping; it must not overwrite what the first one saw.
            if (Interlocked.CompareExchange(ref _cancellations, 1, 0) == 0)
            {
                ReasonWhenCancelled = context.Signals!.Reason;
                _cancelled.TrySetResult();
            }

            if (!returnsNormally)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }
    }

    /// <summary>
    /// Counts the worker's lease-bound calls and answers its first renewal as a store that neither answers nor looks at its
    /// token would: the call returns a task that ends when the test says so. Every later renewal reaches the store.
    /// </summary>
    private sealed class StuckRenewalJobStore(ManualClock clock) : DelegatingJobStore(clock)
    {
        private readonly TaskCompletionSource _statusGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<bool>? _stuck;
        private int _renewCalls;
        private int _completeCalls;
        private int _releaseCalls;
        private int _tokenCancelled;
        private int _refused;
        private int _statusReadHeld;
        private int _writeHeld;
        private int _readsHeld;
        private int _writeTokenCancelled;
        private TaskCompletionSource<bool>? _stuckWrite;

        public ManualClock Clock { get; } = clock;

        /// <summary>Gets whether the stuck call ends with a cancellation when its token is cancelled.</summary>
        public bool HonorsToken { get; init; }

        /// <summary>Gets which renewal call is the one that does not answer; the first by default.</summary>
        public int HoldCall { get; init; } = 1;

        /// <summary>Gets whether the renewal calls before <see cref="HoldCall"/> throw, as a store that blips once does.</summary>
        public bool ThrowEarlierCalls { get; init; }

        /// <summary>Gets whether every renewal answers <see langword="false"/> at once.</summary>
        public bool RefuseRenewalsAtOnce { get; init; }

        /// <summary>Gets whether the first status read after a refused renewal waits for <see cref="ReleaseStatusRead"/>.</summary>
        public bool HoldStatusReadAfterRefusal { get; init; }

        /// <summary>Gets whether the first completion call neither answers nor throws, as a store that has hung does.</summary>
        public bool HoldCompletion { get; init; }

        /// <summary>Gets whether the first release-for-retry call neither answers nor throws.</summary>
        public bool HoldRelease { get; init; }

        public int RenewCalls => Volatile.Read(ref _renewCalls);

        public int CompleteCalls => Volatile.Read(ref _completeCalls);

        public int ReleaseCalls => Volatile.Read(ref _releaseCalls);

        public bool CallTokenCancelled => Volatile.Read(ref _tokenCancelled) == 1;

        public bool StatusReadHeld => Volatile.Read(ref _statusReadHeld) == 1;

        /// <summary>From now on, every status read neither answers nor throws and ignores its token.</summary>
        public void HoldStatusReads() => Volatile.Write(ref _readsHeld, 1);

        /// <summary>Gets whether the held completion or release call was cancelled through its token.</summary>
        public bool WriteTokenCancelled => Volatile.Read(ref _writeTokenCancelled) == 1;

        /// <summary>Fails the completion or release call that is held, and lets go of its task.</summary>
        public void FailWrite(Exception exception) => Interlocked.Exchange(ref _stuckWrite, null)?.TrySetException(exception);

        /// <summary>Answers the call that is stuck, and lets go of its task.</summary>
        public void Answer(bool renewed) => Interlocked.Exchange(ref _stuck, null)?.TrySetResult(renewed);

        /// <summary>Fails the call that is stuck, and lets go of its task.</summary>
        public void Fail(Exception exception) => Interlocked.Exchange(ref _stuck, null)?.TrySetException(exception);

        public void ReleaseStatusRead() => _statusGate.TrySetResult();

        public override ValueTask<bool> RenewLeaseAsync(JobLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _renewCalls);

            if (RefuseRenewalsAtOnce)
            {
                Volatile.Write(ref _refused, 1);

                return new ValueTask<bool>(false);
            }

            if (call < HoldCall && ThrowEarlierCalls)
            {
                throw new TimeoutException("The store did not answer in time.");
            }

            if (call != HoldCall)
            {
                return base.RenewLeaseAsync(lease, leaseDuration, cancellationToken);
            }

            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            Volatile.Write(ref _stuck, pending);

            if (HonorsToken)
            {
                cancellationToken.Register(
                    () =>
                    {
                        Volatile.Write(ref _tokenCancelled, 1);
                        pending.TrySetCanceled(cancellationToken);
                    });
            }

            return new ValueTask<bool>(pending.Task);
        }

        public override ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _completeCalls);

            return HoldCompletion && TryHoldWrite()
                ? HoldWriteAsync(cancellationToken)
                : base.CompleteAsync(lease, completion, cancellationToken);
        }

        public override ValueTask<bool> ReleaseForRetryAsync(JobLease lease, string errorMessage, TimeSpan? retryAfter = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _releaseCalls);

            return HoldRelease && TryHoldWrite()
                ? HoldWriteAsync(cancellationToken)
                : base.ReleaseForRetryAsync(lease, errorMessage, retryAfter, cancellationToken);
        }

        private bool TryHoldWrite() => Interlocked.CompareExchange(ref _writeHeld, 1, 0) == 0;

        private ValueTask<bool> HoldWriteAsync(CancellationToken cancellationToken)
        {
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            Volatile.Write(ref _stuckWrite, pending);

            if (HonorsToken)
            {
                cancellationToken.Register(
                    () =>
                    {
                        Volatile.Write(ref _writeTokenCancelled, 1);
                        pending.TrySetCanceled(cancellationToken);
                    });
            }

            return new ValueTask<bool>(pending.Task);
        }

        /// <summary>A store that does not look at the token a read is given: it answers once the attempt that asked is over.</summary>
        public override ValueTask<JobRecord?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _readsHeld) == 1)
            {
                return new ValueTask<JobRecord?>(new TaskCompletionSource<JobRecord?>().Task);
            }

            if (HoldStatusReadAfterRefusal
                && Volatile.Read(ref _refused) == 1
                && Interlocked.CompareExchange(ref _statusReadHeld, 1, 0) == 0)
            {
                return HoldAsync(tenantId, jobId);
            }

            return Inner.GetAsync(tenantId, jobId, CancellationToken.None);
        }

        private async ValueTask<JobRecord?> HoldAsync(string tenantId, Guid jobId)
        {
            await _statusGate.Task.ConfigureAwait(false);

            return await Inner.GetAsync(tenantId, jobId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Puts a callback on its token that throws, and records why the worker cancelled it.</summary>
    private sealed class ThrowingCallbackHandler(Func<Exception>? exception = null) : IJobHandler
    {
        private readonly Func<Exception> _exception = exception ?? (static () => new InvalidOperationException("the callback broke on the lost lease"));
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task Cancelled => _cancelled.Task;

        public JobStopReason ReasonWhenCancelled { get; private set; }

        public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            // A cancelled token runs its callbacks on the thread that cancelled it. The one that throws is the handler's
            // own bug; the other tells the test the token was cancelled. Neither registration is disposed: the delay below
            // ends this method the moment the token is cancelled, and a disposal on that path can remove a callback before
            // the cancelling thread has run it. The token's source drops them.
            _ = cancellationToken.Register(() => throw _exception());
            _ = cancellationToken.Register(
                () =>
                {
                    ReasonWhenCancelled = context.Signals!.Reason;
                    _cancelled.TrySetResult();
                });

            _started.TrySetResult();

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false); // delay: simulated
        }
    }

    /// <summary>Ignores its token and works until the test releases it; records the reason the worker would give at that point.</summary>
    private sealed class HoldsUntilReleasedHandler : IJobHandler
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public JobAttemptSignals? Signals { get; private set; }

        public JobStopReason ReasonWhenReleased { get; private set; }

        public void Release() => _release.TrySetResult();

        public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            Signals = context.Signals;
            _started.TrySetResult();

            await _release.Task.ConfigureAwait(false);

            ReasonWhenReleased = context.Signals!.Reason;
        }
    }

    /// <summary>Asks for a retry after <paramref name="retryAfter"/> on its first call, then succeeds.</summary>
    private sealed class RetryAfterHandler(TimeSpan retryAfter) : IJobHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _calls) == 1
                ? throw new JobRetryException("try again later") { RetryAfter = retryAfter }
                : ValueTask.CompletedTask;
    }

    private sealed class CollectingLogger : ILogger<JobWorkerBackgroundService>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private sealed class RecordingPublisher : IWebhookPublisher
    {
        private readonly List<string> _published = [];

        public IReadOnlyList<string> Published
        {
            get
            {
                lock (_published)
                {
                    return [.. _published];
                }
            }
        }

        public ValueTask<int> PublishAsync(string tenantId, string eventType, WebhookEventPayload payload, CancellationToken cancellationToken = default)
        {
            lock (_published)
            {
                _published.Add(eventType);
            }

            return new ValueTask<int>(1);
        }
    }

    /// <summary>
    /// Applies the first completion made after <see cref="Arm"/> and then throws: the write committed and only its
    /// answer was lost, the way a dropped connection loses it.
    /// </summary>
    private sealed class LostAnswerJobStore : DelegatingJobStore
    {
        private int _armed;
        private int _thrown;

        public bool Threw => Volatile.Read(ref _thrown) == 1;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override async ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
        {
            var applied = await base.CompleteAsync(lease, completion, cancellationToken);

            if (Volatile.Read(ref _armed) == 1 && Interlocked.CompareExchange(ref _thrown, 1, 0) == 0)
            {
                throw new TimeoutException("The store did not answer in time.");
            }

            return applied;
        }
    }

    /// <summary>
    /// Commits the completion, then holds its answer until the test lets it go, and either returns it or loses it as a
    /// dropped connection does. A renewal sent after the commit is refused, because the job is closed.
    /// </summary>
    private sealed class CommittedCompletionJobStore(ManualClock clock) : DelegatingJobStore(clock)
    {
        private readonly TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _held;
        private int _statusReads;

        /// <summary>Gets whether the held answer is lost: the call throws what a dropped connection throws.</summary>
        public bool AnswerLost { get; init; }

        /// <summary>Completes when the store has committed the first completion and holds its answer.</summary>
        public Task Committed => _committed.Task;

        public int StatusReads => Volatile.Read(ref _statusReads);

        public void ReleaseAnswer() => _answer.TrySetResult();

        public override async ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
        {
            var applied = await base.CompleteAsync(lease, completion, cancellationToken);

            if (Interlocked.CompareExchange(ref _held, 1, 0) != 0)
            {
                return applied;
            }

            _committed.TrySetResult();
            await _answer.Task;

            return AnswerLost ? throw new TimeoutException("The store did not answer in time.") : applied;
        }

        public override ValueTask<bool> RenewLeaseAsync(JobLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => _committed.Task.IsCompleted
                ? new ValueTask<bool>(false)
                : base.RenewLeaseAsync(lease, leaseDuration, cancellationToken);

        public override ValueTask<JobRecord?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _statusReads);

            return base.GetAsync(tenantId, jobId, cancellationToken);
        }
    }

    /// <summary>
    /// Records the worker's store calls around the moments the cases care about.
    /// Each signal fires AFTER the call it reports has reached the inner store.
    /// </summary>
    private sealed class ObservingJobStore : DelegatingJobStore
    {
        private readonly TaskCompletionSource _readAfterMarkRunning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _markedRunning;

        /// <summary>Cancels the job just before the worker marks it running.</summary>
        public bool CancelBeforeMarkRunning { get; init; }

        /// <summary>The worker's first read after marking the job running failed.</summary>
        public Task ReadAfterMarkRunning => _readAfterMarkRunning.Task;

        public override async ValueTask<bool> MarkRunningAsync(JobLease lease, CancellationToken cancellationToken = default)
        {
            if (CancelBeforeMarkRunning)
            {
                await Inner.CancelAsync(TenantId, lease.JobId, cancellationToken);
            }

            var marked = await base.MarkRunningAsync(lease, cancellationToken);

            _markedRunning = true;

            return marked;
        }

        public override async ValueTask<JobRecord?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
        {
            var record = await base.GetAsync(tenantId, jobId, cancellationToken);

            if (_markedRunning)
            {
                _readAfterMarkRunning.TrySetResult();
            }

            return record;
        }
    }
}
