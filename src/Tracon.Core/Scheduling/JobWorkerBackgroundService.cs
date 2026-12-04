using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Drops due schedules into the job queue, and picks up leasable jobs to
/// dispatch to registered <see cref="IJobHandler"/> implementations.
/// </summary>
/// <remarks>
/// <para>
/// If <see cref="TraconSchedulingOptions.RunWorker"/> is <see langword="false"/>,
/// <see cref="ExecuteAsync"/> returns immediately and sets up no timer — the
/// same "an idle setup makes no background calls" rule as
/// <c>ModelProviderHealthBackgroundService</c>. The job and schedule stores
/// keep working regardless; only this process leases no jobs.
/// </para>
/// <para>
/// If a tick fails, the error is logged and the next tick runs normally —
/// the "observability must not break functionality / background errors must
/// not break functionality" rule applies here too.
/// </para>
/// </remarks>
internal sealed partial class JobWorkerBackgroundService(
    IJobStore jobStore,
    IJobScheduleStore scheduleStore,
    JobHandlerRegistry registry,
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<TraconSchedulingOptions> optionsMonitor,
    SchemaReadyGate schemaReadyGate,
    ITraconDrainState drainState,
    TimeProvider? timeProvider = null,
    ILogger<JobWorkerBackgroundService>? logger = null,
    TraconMetrics? metrics = null,
    IWebhookPublisher? webhookPublisher = null,
    JobTenantBindings? tenancy = null) : BackgroundService, ISwitchedLoop
{
    /// <summary>
    /// The handler-key metric tag published for a job whose key no handler is
    /// registered for. A constant, so arbitrary text on a job row cannot give
    /// <c>tracon.job.executions</c> unbounded cardinality.
    /// </summary>
    internal const string UnregisteredHandlerKeyTag = "unregistered";

    private static readonly ActivitySource ActivitySource = new(TraconDiagnostics.ActivitySourceName);

    /// <summary>The pause before a failed finalization store call is tried again.</summary>
    private static readonly TimeSpan FinalizationRetryFirstDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>The longest pause between two finalization tries; the pause doubles up to it.</summary>
    private static readonly TimeSpan FinalizationRetryMaxDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest one store call of a finalization that runs while the worker is stopping may take.
    /// </summary>
    /// <remarks>
    /// A call under a running worker is given one lease duration (five minutes by default). The host that is stopping does
    /// not wait that long: its shutdown timeout is thirty seconds unless the application changed it, and the stop of this
    /// worker is only one of the things it waits for. A stopping worker makes at most five calls one after another (the
    /// items, the completion, the read that tells whether the write applied, the read of the outcome, the webhook), so
    /// four seconds each keeps the worst case at twenty seconds, inside the default and with room left for the rest of the
    /// host. A call that has not answered by then is let go of, as any call of the finalization is, and the job is left
    /// to its lease.
    /// </remarks>
    private static readonly TimeSpan StopCallBudget = TimeSpan.FromSeconds(4);

    private readonly string _ownerId = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly TickOptions<TraconSchedulingOptions> _tickOptions = new(optionsMonitor, logger, "job worker");
    private readonly ConcurrentDictionary<Guid, Task> _runningJobs = new();
    private int _inFlightJobs;

    /// <summary>
    /// Gets how many leased jobs this worker has not finished with: the ones running, and the ones leased that wait for their
    /// previous attempt to end. A reading for the drain on shutdown, not a reservation.
    /// </summary>
    internal int RunningJobs => Volatile.Read(ref _inFlightJobs);

    /// <summary>Reads, from the application services, whether this loop runs.</summary>
    /// <param name="services">The application services.</param>
    /// <returns><see langword="true"/> when the loop runs.</returns>
    public static bool IsEnabled(IServiceProvider services)
        => IsSwitchedOn(services.GetRequiredService<IOptionsMonitor<TraconSchedulingOptions>>().CurrentValue);

    /// <summary>The rule both the gate and the loop itself read.</summary>
    internal static bool IsSwitchedOn(TraconSchedulingOptions options) => options.Enabled && options.RunWorker && options.PollInterval > TimeSpan.Zero;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = optionsMonitor.CurrentValue;

        if (!IsSwitchedOn(options))
        {
            return;
        }

        // 🚨 Wait for the schema to be ready BEFORE the first SQL attempt.
        // PeriodicTimer gives one tick of delay, but that is NOT a guarantee:
        // with a short PollInterval, the migration may not have finished yet.
        try
        {
            await schemaReadyGate.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.PollInterval, _clock);
        var slots = new JobWorkerSlots(options.MaxConcurrentJobs);

        WarnWhenRetryDelayIsBelowPollInterval(options);
        LogStarted(options);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await TickAsync(slots, stoppingToken).ConfigureAwait(false);
                FollowPollInterval(timer);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            // TickAsync leases jobs as concurrent work, and every leased job holds a slot from
            // the moment it is leased: one that waits for its previous attempt to finish is not
            // in _runningJobs yet. The pools therefore say when the work is over, and each one
            // disposes its semaphore with its last returned slot, not before.
            slots.Close();
            await slots.WaitForDrainedAsync().ConfigureAwait(false);
            await WaitForRunningJobsAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Says once that this process joined the job queue. The worker is on by default, so a host that connects to a
    /// shared SQL database without a <c>Tracon:Scheduling</c> section leases that database's jobs without having
    /// asked for it: this line is where an operator reads it.
    /// </summary>
    /// <param name="options">The settings the worker started with.</param>
    private void LogStarted(TraconSchedulingOptions options)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        logger.LogInformation(
            "The job worker runs in this process: it leases jobs of every tenant from {Lanes}, and looks for work every {PollInterval}. " +
            "Set Tracon:Scheduling:RunWorker to false to keep this process out of the job queue.",
            DescribeLanes(options),
            options.PollInterval);
    }

    /// <summary>
    /// Says once that a retry wait shorter than the poll interval is rounded up to it. A job whose wait has passed is leased at
    /// the next poll, so the wait is a floor and the poll interval is the grain: a host that sets
    /// <see cref="TraconSchedulingOptions.RetryDelay"/> below it gets the poll interval for the first attempts.
    /// </summary>
    /// <param name="options">The settings the worker started with.</param>
    /// <remarks>
    /// A warning and not a startup error: the setting does what it says, the wait is only coarser than written, and a host
    /// may set the poll interval higher on purpose.
    /// </remarks>
    private void WarnWhenRetryDelayIsBelowPollInterval(TraconSchedulingOptions options)
    {
        if (logger is null
            || options.RetryDelay is not { } retryDelay
            || retryDelay <= TimeSpan.Zero
            || retryDelay >= options.PollInterval
            || !logger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        logger.LogWarning(
            "Tracon:Scheduling:RetryDelay is {RetryDelay}, which is shorter than the poll interval of {PollInterval}. A failed job is " +
            "leased again at the first poll after its wait, so the wait is rounded up to the poll interval. Lower " +
            "Tracon:Scheduling:PollInterval for a finer wait.",
            retryDelay,
            options.PollInterval);
    }

    /// <summary>
    /// Says which lanes the worker leases from and how many jobs at a time, by the same rule a tick applies: the
    /// shared pool of <see cref="TraconSchedulingOptions.MaxConcurrentJobs"/> for the lanes without a budget of their
    /// own, and one budget for each lane listed in <see cref="TraconSchedulingOptions.MaxConcurrentJobsPerLane"/>.
    /// </summary>
    /// <param name="options">The settings the worker started with.</param>
    /// <returns>The sentence part that names the lanes.</returns>
    private static string DescribeLanes(TraconSchedulingOptions options)
    {
        var shared = ComputeSharedLanes(options);
        var parts = new List<string>
        {
            shared switch
            {
                null => $"every lane, at most {options.MaxConcurrentJobs} at a time",
                { Length: 0 } => "no shared lane",
                _ => $"the lanes {string.Join(", ", shared)}, at most {options.MaxConcurrentJobs} at a time",
            },
        };

        foreach (var (lane, max) in options.MaxConcurrentJobsPerLane.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (options.Lanes is not { } subscribed || subscribed.Contains(lane, StringComparer.Ordinal))
            {
                parts.Add($"the lane {lane}, at most {max} at a time");
            }
        }

        return string.Join("; ", parts);
    }

    /// <summary>
    /// Gives the poll timer the interval the options hold now, so a change of <c>PollInterval</c> applies from the
    /// next tick and not from the next start. A value a timer cannot take, or options that cannot be read (a reload
    /// that failed validation), leave the period the timer already has.
    /// </summary>
    /// <param name="timer">The poll timer.</param>
    private void FollowPollInterval(PeriodicTimer timer)
    {
        if (!_tickOptions.TryRead(out var options))
        {
            return;
        }

        var configured = options.PollInterval;

        // Only a change is written: setting the period restarts the wait, and a restart on every tick would
        // push the next tick out by the time the tick itself took.
        if (configured != timer.Period && TimerPeriod.IsValid(configured))
        {
            timer.Period = configured;
        }
    }

    private async Task TickAsync(JobWorkerSlots slots, CancellationToken stoppingToken)
    {
        // While the process is draining, no NEW work starts --
        // neither a schedule-dispatched job nor a leased one. Jobs already
        // running (RunJobAsync, fire-and-forget) are untouched here; they
        // finish on their own, and TraconDrainService's StopAsync is what
        // actually waits for them.
        if (drainState.IsDraining)
        {
            return;
        }

        try
        {
            await DispatchDueSchedulesAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "The schedule-dispatch tick failed.");
            }
        }

        // Read once for the tick: the jobs it leases run on this view as well, so one tick sees one set of options. A tick
        // that cannot read them is skipped, and the loop keeps its timer.
        if (!_tickOptions.TryRead(out var options))
        {
            return;
        }

        // A lane listed in MaxConcurrentJobsPerLane gets its OWN lease pass,
        // scoped to exactly that lane, so a full lane never blocks another
        // lane's slot (the starvation guarantee) and never gets leased
        // beyond its own budget by the shared pass below.
        foreach (var (lane, max) in options.MaxConcurrentJobsPerLane)
        {
            if (options.Lanes is { } subscribed && !subscribed.Contains(lane, StringComparer.Ordinal))
            {
                continue;
            }

            var slotPool = slots.ForLane(lane, max);
            await LeaseLoopAsync(slotPool, [lane], options, stoppingToken).ConfigureAwait(false);
        }

        var sharedLanes = ComputeSharedLanes(options);

        // A non-null, empty list means every subscribed lane already has its
        // own dedicated pass above; there is nothing left for the shared pool.
        if (sharedLanes is null || sharedLanes.Length > 0)
        {
            await LeaseLoopAsync(slots.Shared, sharedLanes, options, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Computes the lane filter for the shared-pool lease pass — every
    /// subscribed lane MINUS the ones already covered by their own dedicated
    /// pass in <see cref="TickAsync"/>.
    /// </summary>
    /// <remarks>
    /// If <see cref="TraconSchedulingOptions.Lanes"/> is <see langword="null"/>
    /// (unrestricted) and no per-lane budget is configured, this returns
    /// <see langword="null"/> too — the exact pre-lane behavior. Once a
    /// per-lane budget exists, an unrestricted worker's shared pass narrows to
    /// <see cref="JobLanes.Default"/>: a plain include-list filter (the only
    /// kind <c>IJobStore.LeaseAsync</c> supports) cannot express "every lane
    /// except these", so an open-ended subscription combined with a per-lane
    /// budget stops covering an arbitrary third lane nobody budgeted for. See
    /// the XML remarks on <see cref="TraconSchedulingOptions.MaxConcurrentJobsPerLane"/>.
    /// </remarks>
    private static string[]? ComputeSharedLanes(TraconSchedulingOptions options)
    {
        var named = options.MaxConcurrentJobsPerLane;

        if (options.Lanes is { } subscribed)
        {
            return subscribed.Where(lane => !named.ContainsKey(lane)).ToArray();
        }

        return named.Count == 0 ? null : [JobLanes.Default];
    }

    private async Task LeaseLoopAsync(
        SlotPool slotPool,
        IReadOnlyList<string>? lanes,
        TraconSchedulingOptions options,
        CancellationToken stoppingToken)
    {
        while (await slotPool.TryAcquireAsync(stoppingToken).ConfigureAwait(false))
        {
            JobRecord? job = null;

            // Taken BEFORE the call: the store starts the lease at or after
            // this moment, so the lease this worker counts on never outlasts
            // the store's.
            var leaseRequestedAt = _clock.GetTimestamp();

            try
            {
                // Bounded: a lease call that never answers held this loop, and every job behind it, for as long as the
                // store took. One lease duration is the longest a call under the worker's care may take. A lease the
                // store grants after the worker gave up on the call belongs to nobody; it ends with its duration and
                // the job is leased again then (its attempt count has grown by one).
                job = await CallWithinAsync(
                    job: null,
                    "lease",
                    ct => jobStore.LeaseAsync(
                        new JobLeaseRequest
                        {
                            Owner = _ownerId,
                            LeaseDuration = options.LeaseDuration,
                            Lanes = lanes,
                            TenantCaps = tenancy?.CapSource?.Current,
                        },
                        ct),
                    CallBudgetOf(options.LeaseDuration),
                    stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
            {
                if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(exception, "Job leasing failed.");
                }
            }
            finally
            {
                // The slot goes back on every way out of the lease that did not produce a job: the
                // queue is empty, the store failed, or a stop cancelled the call.
                if (job is null)
                {
                    slotPool.Release();
                }
            }

            if (job is null)
            {
                break;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Counted from the lease until RunJobAsync ends, whichever of the two paths below starts the job: the drain on
            // shutdown asks how many of them are left.
            Interlocked.Increment(ref _inFlightJobs);

            if (!_runningJobs.TryAdd(job.Id, completion.Task))
            {
                // A job released for another attempt is leasable at once, so
                // this loop can lease it again while the attempt that released it is
                // still finishing here. The store has already counted the new attempt
                // and set its lease; dropping it left the job Leased until the lease
                // ran out, and then failed it as out of attempts without running the
                // attempt. The new lease waits for the previous attempt instead, and
                // MarkRunningAsync still refuses it if that attempt finished the job.
                _ = RunAfterPreviousAttemptAsync(job, options, leaseRequestedAt, slotPool, completion, stoppingToken);

                continue;
            }

            _ = RunJobAsync(job, options, leaseRequestedAt, slotPool, completion, stoppingToken);
        }
    }

    private async Task RunAfterPreviousAttemptAsync(
        JobRecord job,
        TraconSchedulingOptions options,
        long leaseRequestedAt,
        SlotPool slotPool,
        TaskCompletionSource completion,
        CancellationToken stoppingToken)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Job {JobId} was leased for attempt {Attempt} while its previous attempt was still finishing on this worker; it runs once that attempt ends.",
                job.Id,
                job.Attempt);
        }

        // The previous entry's task never faults: RunJobAsync completes it with TrySetResult.
        while (!_runningJobs.TryAdd(job.Id, completion.Task))
        {
            if (_runningJobs.TryGetValue(job.Id, out var previous))
            {
                await previous.ConfigureAwait(false);
            }
        }

        await RunJobAsync(job, options, leaseRequestedAt, slotPool, completion, stoppingToken).ConfigureAwait(false);
    }

    private async Task RunJobAsync(
        JobRecord job,
        TraconSchedulingOptions options,
        long leaseRequestedAt,
        SlotPool slotPool,
        TaskCompletionSource completion,
        CancellationToken stoppingToken)
    {
        try
        {
            await ExecuteAttemptAsync(job, options, leaseRequestedAt, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Job execution failed unexpectedly: {JobId}.", job.Id);
            }
        }
        finally
        {
            slotPool.Release();

            // Removes this attempt's own entry only: a lease that waited for it adds the next one.
            _runningJobs.TryRemove(KeyValuePair.Create(job.Id, completion.Task));
            completion.TrySetResult();
            Interlocked.Decrement(ref _inFlightJobs);
        }
    }

    private async Task WaitForRunningJobsAsync()
    {
        while (!_runningJobs.IsEmpty)
        {
            await Task.WhenAll(_runningJobs.Values).ConfigureAwait(false);
        }
    }
}
