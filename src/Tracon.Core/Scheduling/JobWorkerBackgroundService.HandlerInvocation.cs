using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Tracon;

// Calls the registered handler under the attempt's time limit and watches
// the job row for a cancellation request while it runs.
internal sealed partial class JobWorkerBackgroundService
{
    private async Task ExecuteWithHandlerAsync(
        JobRecord job,
        IJobHandler handler,
        TraconSchedulingOptions options,
        long startedAt,
        long leaseRequestedAt,
        Activity? span,
        CancellationToken stoppingToken)
    {
        // 🚨 Nothing renews the lease until StartLeaseRenewal below, so a store call that never answers would hold this
        // worker's slot for ever while the job went back to another worker. Each call is given one lease, as the calls of
        // the finalization are (see CallWithinAsync).
        var callBudget = CallBudgetOf(options.LeaseDuration);

        if (!await CallWithinAsync(job, "mark running", ct => jobStore.MarkRunningAsync(LeaseOf(job), ct), callBudget, stoppingToken).ConfigureAwait(false))
        {
            // The job left Leased between the lease and here: it was cancelled,
            // or its lease went to another worker. Either way it is not this
            // worker's to run (the result used to be ignored, and a job
            // cancelled in that window ran anyway).
            var latest = await CallWithinAsync(job, "status read", ct => jobStore.GetAsync(job.TenantId, job.Id, ct), callBudget, stoppingToken).ConfigureAwait(false);

            if (latest?.Status == JobStatus.Cancelled)
            {
                JobSpan.End(span, JobSpan.Cancelled);
                RecordJobMetric(job, JobStatus.Cancelled, startedAt);
                await CloseOpenEvalRunAsync(job, EvalRunStatus.Cancelled).ConfigureAwait(false);
            }
            else
            {
                JobSpan.End(span, JobSpan.LeaseLost);

                if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning("Job {JobId} is no longer leased by this worker; it is not run.", job.Id);
                }
            }

            return;
        }

        var items = await CallWithinAsync(job, "item listing", ct => jobStore.ListItemsAsync(job.Id, ct), callBudget, stoppingToken).ConfigureAwait(false);

        // The renewal stays on until the outcome below is written, not only
        // while the handler runs: a store error is retried under a live lease.
        using var leaseRenewal = StartLeaseRenewal(job, options.LeaseDuration, leaseRequestedAt, stoppingToken);

        // The handler's token has FOUR sources, kept apart so the
        // outcome below can say which one fired: the worker stopping, the
        // job cancelled (read every PollInterval by the watch below), the
        // lease lost (the renewal above says so), and the attempt's time limit.
        // Before, only the first existed: a cancel reached the handler only if it
        // asked between items, and nothing bounded a job.
        var maxDuration = ResolveMaxDuration(job, options);
        using var cancelled = new CancellationTokenSource();
        using var deadline = maxDuration is { } limit
            ? new CancellationTokenSource(limit, _clock)
            : new CancellationTokenSource();
        using var handlerToken = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            cancelled.Token,
            deadline.Token,
            leaseRenewal.LostToken);
        var signals = new JobAttemptSignals(maxDuration, stoppingToken, cancelled.Token, deadline.Token, leaseRenewal.LostToken);

        // The limit the failure path below applies too, so a handler's view of "the last attempt" is the worker's.
        var maxAttempts = EffectiveMaxAttempts(job, options);

        var context = new JobContext
        {
            Job = job,
            MaxAttempts = maxAttempts,
            Items = items,

            // The handler's own store calls are bounded the same way: the renewal keeps the lease alive for as long as the
            // handler runs, so a call that never answered would keep the job Running with no end, and the handler's time
            // limit could not reach it (it cancels a token the hung call does not read).
            ReportItemAsync = async (result, ct) =>
            {
                _ = await CallWithinAsync(
                    job,
                    "item report",
                    async token =>
                    {
                        await jobStore.ReportItemAsync(result, token).ConfigureAwait(false);

                        return true;
                    },
                    callBudget,
                    ct).ConfigureAwait(false);
            },
            IsCancelledAsync = async ct =>
            {
                var current = await CallWithinAsync(job, "cancel check", token => jobStore.GetAsync(job.TenantId, job.Id, token), callBudget, ct).ConfigureAwait(false);
                return current is null || current.Status == JobStatus.Cancelled;
            },

            // A built-in handler tries a write that belongs to finished
            // work again (a queued run's session) only while this lease holds.
            ProvableLeaseRemaining = () => leaseRenewal.ProvableRemaining,
            Signals = signals,
        };

        Exception? failure = null;

        // Awaited below, never left behind: it cancels a source this method
        // disposes.
        using var watchStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var watch = WatchForCancellationAsync(job, options.PollInterval, CallBudgetOf(options.LeaseDuration), cancelled, watchStop.Token);

        // 🚨 Opened in THIS method's body, around the handler call: an AsyncLocal
        // written in a helper does not flow back to its caller. A workflow run the
        // handler starts reads it when it closes, to name the time limit.
        using (AmbientJobAttempt.Begin(signals))
        {
            // ONLY the handler sits in this try. The store calls that
            // write its outcome used to sit in it too, so a store error after a
            // handler that had succeeded counted as the handler's failure: with
            // attempts left the job was released and the handler ran again (a
            // second model call, repeated tool side effects); on its last attempt
            // the job became Failed while its work had finished. The handler's
            // outcome is decided here; the store calls below only write it.
            try
            {
                await handler.ExecuteAsync(context, handlerToken.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
            {
                failure = exception;
            }
            finally
            {
                await watchStop.CancelAsync().ConfigureAwait(false);
                await watch.ConfigureAwait(false);
            }
        }

        // Read once, now that the handler has returned: which source fired decides
        // the outcome, not the exception the handler happened to throw.
        var reason = signals.Reason;
        var window = new FinalizationWindow(_clock, leaseRenewal);

        if (reason == JobStopReason.LeaseLost)
        {
            // 🚨 The job is another worker's now, and the log entry written when the lease
            // was lost said why. Nothing is written for this attempt and nothing counted:
            // a Completed or a Pending from here would close or requeue the attempt of the
            // worker that holds the job. That worker counts and publishes the outcome.
            JobSpan.End(span, JobSpan.LeaseLost);

            return;
        }

        if (failure is null)
        {
            // A handler that returns normally completes its job, even past its time
            // limit: it finished the work. One that returns while the worker is stopping
            // finished it too: the write is made under a token the stop did not cancel,
            // or the job would run again for work that was done (see FinalizeSucceededAsync).
            await FinalizeSucceededAsync(job, span, window, startedAt, stoppingToken, stopping: reason == JobStopReason.WorkerStopping).ConfigureAwait(false);
        }
        else if (failure is JobInterruptedException interrupted && reason == JobStopReason.WorkerStopping)
        {
            // The handler said, while the host was stopping, that it had not begun its work: the attempt the lease
            // counted is given back. Only the handler's word does that, and only now; see GiveAttemptBackAsync.
            await GiveAttemptBackAsync(job, span, interrupted, window).ConfigureAwait(false);
        }
        else if (reason == JobStopReason.Cancelled)
        {
            // The watch found the job cancelled or gone: the store keeps a cancelled
            // job as it is, and a job that is gone has nothing to write.
            JobSpan.End(span, JobSpan.Cancelled);
            RecordJobMetric(job, JobStatus.Cancelled, startedAt);
            await CloseOpenEvalRunAsync(job, EvalRunStatus.Cancelled).ConfigureAwait(false);
        }
        else
        {
            await FinalizeFailedAsync(
                job,
                span,
                failure,
                maxAttempts,
                options,
                window,
                startedAt,
                reason == JobStopReason.MaxDurationExceeded ? maxDuration : null,
                stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resolves the attempt limit a job runs under: the job's own, else the setting's.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="options">The worker's settings.</param>
    /// <returns>The limit.</returns>
    /// <remarks>
    /// A job may carry its own limit (webhook delivery uses a different ladder than the global setting). The lease check,
    /// the failure path and the <see cref="JobContext.MaxAttempts"/> a handler reads all come from here, so they cannot
    /// disagree.
    /// </remarks>
    private static int EffectiveMaxAttempts(JobRecord job, TraconSchedulingOptions options) => job.MaxAttempts ?? options.MaxAttempts;

    /// <summary>
    /// Resolves an attempt's time limit: the job's own, else the one its key is mapped
    /// to, else none.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="options">The worker's settings.</param>
    /// <returns>The limit; <see langword="null"/> when the job has none.</returns>
    /// <remarks>
    /// The dispatcher and the options validator refuse a value a timer cannot arm. A
    /// job written by another path (another store, a direct write) may still carry one;
    /// arming it would throw here, with the job marked running and no outcome to write.
    /// The bad value is logged and skipped: the limit the key is mapped to applies, as it
    /// does to a job with no limit of its own, and with no mapped limit the job runs
    /// without one, as it would have before the field existed. A bad stored value must
    /// not switch off the operator's limit.
    /// </remarks>
    private TimeSpan? ResolveMaxDuration(JobRecord job, TraconSchedulingOptions options)
    {
        TimeSpan? mapped = options.MaxDurationByHandlerKey.TryGetValue(job.HandlerKey, out var value) && TimerPeriod.IsValid(value)
            ? value
            : null;

        if (job.MaxDuration is not { } own)
        {
            return mapped;
        }

        if (TimerPeriod.IsValid(own))
        {
            return own;
        }

        if (logger is not null && logger.IsEnabled(LogLevel.Error))
        {
            if (mapped is { } fallback)
            {
                logger.LogError(
                    "Job {JobId} carries a time limit of {MaxDuration}, which a timer cannot arm (1 ms to about 49.7 days); it runs under the limit 'Tracon:Scheduling:MaxDurationByHandlerKey' maps its key to ({Mapped}).",
                    job.Id,
                    own,
                    fallback);
            }
            else
            {
                logger.LogError(
                    "Job {JobId} carries a time limit of {MaxDuration}, which a timer cannot arm (1 ms to about 49.7 days); it runs without a limit.",
                    job.Id,
                    own);
            }
        }

        return mapped;
    }

    /// <summary>
    /// Reads a running job's status every <paramref name="interval"/> and cancels
    /// <paramref name="cancelled"/> when it finds the job cancelled or gone.
    /// </summary>
    /// <param name="job">The running job.</param>
    /// <param name="interval">The worker's poll interval.</param>
    /// <param name="budget">How long one read may take; see <see cref="CallWithinAsync{T}"/>.</param>
    /// <param name="cancelled">The source behind the handler's token that a cancel cancels.</param>
    /// <param name="token">Cancelled when the handler has returned, or the worker stops.</param>
    /// <returns>A task that completes when the watch ends; it never throws.</returns>
    /// <remarks>
    /// <para>
    /// The cancel endpoint only writes the store, and the lease renewal does not read
    /// the status, so without this a cancel reached a running handler only if the
    /// handler asked (<see cref="JobContext.IsCancelledAsync"/>), between items. One
    /// read per running job per <c>PollInterval</c>: the same interval the worker
    /// already polls for work, ten seconds by default.
    /// </para>
    /// <para>
    /// A store error is caught PER TICK, as the renewal does: one failed read
    /// must not end the watch, and must not touch the handler either. A read that does not
    /// answer within <paramref name="budget"/> is such an error. The handler's return waits for
    /// the watch, so a read that hung held the attempt, the worker's slot and the lease renewal
    /// for ever; the handler's return also ends a read still waiting.
    /// </para>
    /// </remarks>
    private async Task WatchForCancellationAsync(
        JobRecord job,
        TimeSpan interval,
        TimeSpan budget,
        CancellationTokenSource cancelled,
        CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(interval, _clock);

            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    var current = await CallWithinAsync(job, "cancel watch", ct => jobStore.GetAsync(job.TenantId, job.Id, ct), budget, token).ConfigureAwait(false);

                    if (current is null || current.Status == JobStatus.Cancelled)
                    {
                        await cancelled.CancelAsync().ConfigureAwait(false);

                        return;
                    }
                }
                catch (Exception exception) when (OperationCancellation.IsFailure(exception, token))
                {
                    if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                    {
                        logger.LogWarning(exception, "Could not read job {JobId} to see whether it was cancelled. The next tick tries again.", job.Id);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The handler returned, or the worker is stopping. Only then: a store's
            // own timeout is a failed read and is logged above.
        }
    }
}
