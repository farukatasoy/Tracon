using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Scheduling;

// JobWorkerLeaseContractTests: test helpers and core job-store doubles.
public sealed partial class JobWorkerLeaseContractTests
{
    /// <summary>
    /// Once the slot is free the poll leases the job again (the lease the hung call belonged to has run out) and the handler
    /// starts. The clock is advanced until it does, because a poll on a manual clock happens only when the clock moves.
    /// </summary>
    private static async Task RunSecondAttemptAsync(HangingStartJobStore jobs, ManualClock clock, StopsWhenCancelledHandler handler)
    {
        await WaitUntil.TrueAsync(
            () =>
            {
                clock.Advance(ManualPoll);

                return handler.Started.IsCompleted;
            },
            "the next attempt to start the handler");

        jobs.LeaseCalls.ShouldBeGreaterThanOrEqualTo(2);
    }

    /// <summary>Starts the worker on <paramref name="clock"/>, gives it its first tick, and waits until the handler is running.</summary>
    private static async Task StartAttemptAsync(JobWorkerBackgroundService worker, ManualClock clock, Task started, TimeSpan? poll = null)
    {
        var interval = poll ?? ManualPoll;

        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => clock.Pending.Contains(interval), "the worker to arm its poll timer");

        clock.Advance(interval);

        await started.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Waits until the worker has finished the attempt and asked the store for another job. On a manual clock a poll
    /// happens when the clock is advanced, and a poll that finds the slot taken asks for nothing, so the clock is advanced
    /// until one finds it free.
    /// </summary>
    /// <param name="jobs">The store that counts the lease calls.</param>
    /// <param name="clock">The worker's clock.</param>
    /// <param name="leaseCallsBefore">The lease calls counted before the attempt was let go.</param>
    private static Task AttemptEndedOnClockAsync(LeaseLossJobStore jobs, ManualClock clock, int leaseCallsBefore)
        => WaitUntil.TrueAsync(
            () =>
            {
                clock.Advance(ManualPoll);

                return jobs.LeaseCalls > leaseCallsBefore;
            },
            "the worker to finish the attempt and ask for another job");

    /// <summary>A short wait for work that has no signal to wait on: a step that must NOT have an effect.</summary>
    private static Task SettleAsync()
        => Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken); // delay: negative

    /// <summary>
    /// The attempt is over once the worker asks for another job: a worker with one slot leases only while
    /// the slot is free. Stopping the worker earlier would let the shutdown decide the outcome.
    /// </summary>
    private static async Task AttemptEndedAsync(LeaseLossJobStore jobs)
    {
        var calls = jobs.LeaseCalls;

        await WaitUntil.TrueAsync(() => jobs.LeaseCalls > calls, "the worker to finish the attempt and ask for another job");
    }

    /// <summary>The store operation a <see cref="ThrowOnceJobStore"/> fails.</summary>
    public enum StoreCall
    {
        /// <summary><see cref="IJobStore.ListItemsAsync"/>.</summary>
        ListItems,

        /// <summary><see cref="IJobStore.CompleteAsync"/>.</summary>
        Complete,

        /// <summary><see cref="IJobStore.ReleaseForRetryAsync"/>.</summary>
        ReleaseForRetry,
    }

    private static JobWorkerBackgroundService CreateWorker(
        IJobStore jobs,
        TestJobHandlerHost host,
        TimeSpan leaseDuration,
        TimeProvider? clock = null,
        TraconMetrics? metrics = null,
        IWebhookPublisher? publisher = null,
        TimeSpan? pollInterval = null,
        ILogger<JobWorkerBackgroundService>? logger = null)
        => new(
            jobs,
            new InMemoryJobScheduleStore(),
            host.Registry,
            host.Scopes,
            new StaticOptionsMonitor<TraconSchedulingOptions>(new TraconSchedulingOptions
            {
                MaxConcurrentJobs = 1,
                PollInterval = pollInterval ?? TimeSpan.FromMilliseconds(5),
                LeaseDuration = leaseDuration,
                MaxAttempts = 3,
            }),
            new SchemaReadyGate([]),
            new NotDraining(),
            timeProvider: clock,
            metrics: metrics,
            webhookPublisher: publisher,
            logger: logger ?? NullLogger<JobWorkerBackgroundService>.Instance);

    private static async Task<Guid> EnqueueAsync(IJobStore jobs, int maxAttempts, DateTimeOffset now)
    {
        var id = Guid.NewGuid();

        await jobs.EnqueueAsync(
            new JobRecord
            {
                Id = id,
                TenantId = TenantId,
                HandlerKey = JobHandlerKeys.AgentBatch,
                TargetName = "lease-contract",
                Status = JobStatus.Pending,
                MaxAttempts = maxAttempts,
                ScheduledFor = now,
                CreatedAt = now,
            },
            [],
            TestContext.Current.CancellationToken);

        return id;
    }

    private sealed class NotDraining : ITraconDrainState
    {
        public bool IsDraining => false;
    }

    private sealed class BlockingHandler : IJobHandler
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Release() => _release.TrySetResult();

        public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await _release.Task.ConfigureAwait(false);
        }
    }

    /// <summary>Counts its calls and succeeds; <paramref name="onCall"/> runs inside each call.</summary>
    private sealed class CountingHandler(Action? onCall = null) : IJobHandler
    {
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task Called => _called.Task;

        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            onCall?.Invoke();
            _called.TrySetResult();

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Throws on its first <paramref name="failures"/> calls, then succeeds.</summary>
    private sealed class FailingHandler(int failures, Action? onCall = null) : IJobHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            onCall?.Invoke();

            return call <= failures
                ? throw new InvalidOperationException("The handler failed on purpose.")
                : ValueTask.CompletedTask;
        }
    }

    /// <summary>Did its work, then could not record it: what a queued turn throws when its session never saves.</summary>
    private sealed class NonRetryableHandler : IJobHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            throw new NonRetryableJobException(
                QueuedTurn.SessionSaveFailedCode,
                "abcd1234",
                new TimeoutException("The session store did not answer in time."));
        }
    }

    /// <summary>Cancels its own job, as an operator would mid-run, then fails on its way out.</summary>
    /// <param name="jobs">The store the handler cancels its job in.</param>
    /// <param name="waitForTheWatch">
    /// Throws only after the worker's cancel watch has read the cancel and stopped the
    /// handler's token. Without the wait the order is a race between the throw and the
    /// watch's next tick, and the worker writes nothing after the throw when the watch wins.
    /// </param>
    private sealed class CancelThenThrowHandler(ObservingJobStore jobs, bool waitForTheWatch) : IJobHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            (await jobs.CancelAsync(context.Job.TenantId, context.Job.Id, cancellationToken)).ShouldBeTrue();
            (await context.IsCancelledAsync(cancellationToken)).ShouldBeTrue();

            if (waitForTheWatch)
            {
                await Should.ThrowAsync<OperationCanceledException>(
                    () => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)); // delay: simulated
            }

            throw new InvalidOperationException("The handler stopped because its job was cancelled.");
        }
    }

    private abstract class DelegatingJobStore(TimeProvider? clock = null) : IJobStore
    {
        protected InMemoryJobStore Inner { get; } = new(clock);

        /// <summary>Reads a job past any fault the derived store injects.</summary>
        public ValueTask<JobRecord?> PeekAsync(Guid jobId)
            => Inner.GetAsync(TenantId, jobId, TestContext.Current.CancellationToken);

        public ValueTask<JobRecord> EnqueueAsync(JobRecord job, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
            => Inner.EnqueueAsync(job, items, cancellationToken);

        public virtual ValueTask<JobRecord?> LeaseAsync(JobLeaseRequest request, CancellationToken cancellationToken = default)
            => Inner.LeaseAsync(request, cancellationToken);

        public virtual ValueTask<bool> RenewLeaseAsync(JobLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Inner.RenewLeaseAsync(lease, leaseDuration, cancellationToken);

        public virtual ValueTask<bool> MarkRunningAsync(JobLease lease, CancellationToken cancellationToken = default)
            => Inner.MarkRunningAsync(lease, cancellationToken);

        public virtual ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
            => Inner.CompleteAsync(lease, completion, cancellationToken);

        public virtual ValueTask<bool> ReleaseForRetryAsync(JobLease lease, string errorMessage, TimeSpan? retryAfter = null, CancellationToken cancellationToken = default)
            => Inner.ReleaseForRetryAsync(lease, errorMessage, retryAfter, cancellationToken);

        public virtual ValueTask<bool> ReleaseInterruptedAsync(JobLease lease, CancellationToken cancellationToken = default)
            => Inner.ReleaseInterruptedAsync(lease, cancellationToken);

        public ValueTask<bool> CancelAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
            => Inner.CancelAsync(tenantId, jobId, cancellationToken);

        public virtual ValueTask<JobRecord?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
            => Inner.GetAsync(tenantId, jobId, cancellationToken);

        public ValueTask<IReadOnlyList<JobRecord>> QueryAsync(JobQuery query, CancellationToken cancellationToken = default)
            => Inner.QueryAsync(query, cancellationToken);

        public virtual ValueTask<IReadOnlyList<JobItemRecord>> ListItemsAsync(Guid jobId, CancellationToken cancellationToken = default)
            => Inner.ListItemsAsync(jobId, cancellationToken);

        public virtual ValueTask ReportItemAsync(JobItemResult item, CancellationToken cancellationToken = default)
            => Inner.ReportItemAsync(item, cancellationToken);

        public ValueTask<IReadOnlyList<JobQueueDepth>> GetQueueDepthAsync(CancellationToken cancellationToken = default)
            => Inner.GetQueueDepthAsync(cancellationToken);
    }

    /// <summary>Throws on the first renewal, the way a store that blips once does.</summary>
    private sealed class FailFirstRenewalJobStore(TimeProvider? clock = null) : DelegatingJobStore(clock)
    {
        private int _renewCalls;

        public int RenewCalls => Volatile.Read(ref _renewCalls);

        public override ValueTask<bool> RenewLeaseAsync(JobLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _renewCalls) == 1
                ? throw new TimeoutException("The store did not answer in time.")
                : base.RenewLeaseAsync(lease, leaseDuration, cancellationToken);
    }

    /// <summary>
    /// Fails the first call of one operation made after <see cref="Arm"/>, the
    /// way a store that blips once does. Every other call reaches the store.
    /// </summary>
    private sealed class ThrowOnceJobStore(StoreCall failing) : DelegatingJobStore
    {
        private int _armed;
        private int _thrown;

        public bool Threw => Volatile.Read(ref _thrown) == 1;

        /// <summary>Called by the handler, so only the worker's calls after it can fail.</summary>
        public void Arm() => Volatile.Write(ref _armed, 1);

        public override ValueTask<IReadOnlyList<JobItemRecord>> ListItemsAsync(Guid jobId, CancellationToken cancellationToken = default)
        {
            ThrowOnce(StoreCall.ListItems);
            return base.ListItemsAsync(jobId, cancellationToken);
        }

        public override ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
        {
            ThrowOnce(StoreCall.Complete);
            return base.CompleteAsync(lease, completion, cancellationToken);
        }

        public override ValueTask<bool> ReleaseForRetryAsync(JobLease lease, string errorMessage, TimeSpan? retryAfter = null, CancellationToken cancellationToken = default)
        {
            ThrowOnce(StoreCall.ReleaseForRetry);
            return base.ReleaseForRetryAsync(lease, errorMessage, retryAfter, cancellationToken);
        }

        private void ThrowOnce(StoreCall call)
        {
            if (call == failing
                && Volatile.Read(ref _armed) == 1
                && Interlocked.CompareExchange(ref _thrown, 1, 0) == 0)
            {
                throw new TimeoutException("The store did not answer in time.");
            }
        }
    }

    /// <summary>
    /// Refuses every <see cref="JobStatus.Completed"/> completion made after
    /// <see cref="Arm"/>; a <see cref="JobStatus.Failed"/> one goes through.
    /// </summary>
    private sealed class RefusingCompletionJobStore(TimeProvider? clock = null) : DelegatingJobStore(clock)
    {
        private int _armed;
        private int _refused;

        public int RefusedCompletions => Volatile.Read(ref _refused);

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
        {
            if (completion.Status == JobStatus.Completed && Volatile.Read(ref _armed) == 1)
            {
                Interlocked.Increment(ref _refused);
                throw new TimeoutException("The store did not answer in time.");
            }

            return base.CompleteAsync(lease, completion, cancellationToken);
        }
    }

    /// <summary>How <see cref="LeaseLossJobStore"/> answers a renewal.</summary>
    private enum RenewalAnswer
    {
        /// <summary>Reaches the store.</summary>
        Pass,

        /// <summary>Answers <see langword="false"/>: the lease is not this worker's.</summary>
        Refuse,

        /// <summary>Throws every time, the way a store that is down does.</summary>
        Throw,

        /// <summary>Throws the first call, then reaches the store.</summary>
        ThrowOnce,
    }

    /// <summary>Counts the worker's lease-bound calls and answers its renewals, and optionally its writes, as a store that lost the lease would.</summary>
    private sealed class LeaseLossJobStore(TimeProvider? clock = null) : DelegatingJobStore(clock)
    {
        private int _renewCalls;
        private int _refusedRenewals;
        private int _completeCalls;
        private int _releaseCalls;
        private int _leaseCalls;

        public RenewalAnswer Renewal { get; init; } = RenewalAnswer.Pass;

        /// <summary>Gets whether completion and release answer <see langword="false"/> without writing.</summary>
        public bool RefuseWrites { get; init; }

        /// <summary>Gets whether every status read throws, the way a store that is down does.</summary>
        public bool GetFails { get; init; }

        public int RenewCalls => Volatile.Read(ref _renewCalls);

        public int RefusedRenewals => Volatile.Read(ref _refusedRenewals);

        public int CompleteCalls => Volatile.Read(ref _completeCalls);

        public int ReleaseCalls => Volatile.Read(ref _releaseCalls);

        public int LeaseCalls => Volatile.Read(ref _leaseCalls);

        public override ValueTask<JobRecord?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
            => GetFails
                ? throw new TimeoutException("The store did not answer in time.")
                : base.GetAsync(tenantId, jobId, cancellationToken);

        public ValueTask<bool> CancelInnerAsync(Guid jobId)
            => Inner.CancelAsync(TenantId, jobId, TestContext.Current.CancellationToken);

        public override ValueTask<JobRecord?> LeaseAsync(JobLeaseRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _leaseCalls);

            return base.LeaseAsync(request, cancellationToken);
        }

        public override async ValueTask<bool> RenewLeaseAsync(JobLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _renewCalls);

            if (Renewal == RenewalAnswer.Throw || (Renewal == RenewalAnswer.ThrowOnce && call == 1))
            {
                throw new TimeoutException("The store did not answer in time.");
            }

            var renewed = Renewal != RenewalAnswer.Refuse
                && await base.RenewLeaseAsync(lease, leaseDuration, cancellationToken);

            if (!renewed)
            {
                Interlocked.Increment(ref _refusedRenewals);
            }

            return renewed;
        }

        public override ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _completeCalls);

            return RefuseWrites ? new ValueTask<bool>(false) : base.CompleteAsync(lease, completion, cancellationToken);
        }

        public override ValueTask<bool> ReleaseForRetryAsync(JobLease lease, string errorMessage, TimeSpan? retryAfter = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _releaseCalls);

            return RefuseWrites ? new ValueTask<bool>(false) : base.ReleaseForRetryAsync(lease, errorMessage, retryAfter, cancellationToken);
        }
    }

    /// <summary>Waits until its token is cancelled (or it is released) and records why the worker cancelled it.</summary>
    /// <param name="returnsNormally">Returns when cancelled, as a handler that swallows the cancellation does; throws otherwise.</param>
    /// <summary>
    /// Answers the calls a worker makes before it renews a lease as a store that has hung would: the first call of the kind the
    /// test names neither answers nor throws and never ends, and a cancellation of its token is recorded. Every other call
    /// reaches the store.
    /// </summary>
    private sealed class HangingStartJobStore(ManualClock clock) : DelegatingJobStore(clock)
    {
        private int _leaseCalls;
        private int _markRunningCalls;
        private int _itemListingCalls;
        private int _completionCalls;
        private int _itemReportCalls;
        private int _heldCallCancelled;

        public bool HoldFirstMarkRunning { get; init; }

        public bool HoldFirstItemListing { get; init; }

        public bool HoldFirstCompletion { get; init; }

        public bool HoldFirstItemReport { get; init; }

        public int LeaseCalls => Volatile.Read(ref _leaseCalls);

        public int MarkRunningCalls => Volatile.Read(ref _markRunningCalls);

        public int ItemListingCalls => Volatile.Read(ref _itemListingCalls);

        public int CompletionCalls => Volatile.Read(ref _completionCalls);

        public int ItemReportCalls => Volatile.Read(ref _itemReportCalls);

        public bool HeldCallCancelled => Volatile.Read(ref _heldCallCancelled) == 1;

        public override ValueTask<JobRecord?> LeaseAsync(JobLeaseRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _leaseCalls);

            return base.LeaseAsync(request, cancellationToken);
        }

        public override ValueTask<bool> MarkRunningAsync(JobLease lease, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _markRunningCalls) == 1 && HoldFirstMarkRunning
                ? Hold<bool>(cancellationToken)
                : base.MarkRunningAsync(lease, cancellationToken);

        public override ValueTask<IReadOnlyList<JobItemRecord>> ListItemsAsync(Guid jobId, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _itemListingCalls) == 1 && HoldFirstItemListing
                ? Hold<IReadOnlyList<JobItemRecord>>(cancellationToken)
                : base.ListItemsAsync(jobId, cancellationToken);

        public override ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _completionCalls) == 1 && HoldFirstCompletion
                ? Hold<bool>(cancellationToken)
                : base.CompleteAsync(lease, completion, cancellationToken);

        public override ValueTask ReportItemAsync(JobItemResult item, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _itemReportCalls) == 1 && HoldFirstItemReport
                ? new ValueTask(Hold<bool>(cancellationToken).AsTask())
                : base.ReportItemAsync(item, cancellationToken);

        private ValueTask<T> Hold<T>(CancellationToken cancellationToken)
        {
            // A store that has hung does not look at its token; the test only needs to know it was cancelled.
            cancellationToken.Register(() => Volatile.Write(ref _heldCallCancelled, 1));

            return new ValueTask<T>(new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        }
    }

}
