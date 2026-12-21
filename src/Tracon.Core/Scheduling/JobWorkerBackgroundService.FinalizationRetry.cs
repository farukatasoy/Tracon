using Microsoft.Extensions.Logging;

namespace Tracon;

// Retries a finalization write within the lease, bounds each store call by a
// budget, and reads the job row back to tell whether a write was applied.
internal sealed partial class JobWorkerBackgroundService
{
    /// <summary>
    /// Runs one store call that finalizes a job whose handler has already
    /// returned, and tries it again after a store error, with a pause that
    /// doubles each time.
    /// </summary>
    /// <param name="job">The job being finalized.</param>
    /// <param name="step">What the call does, for the log.</param>
    /// <param name="call">The store call.</param>
    /// <param name="appliedStatus">
    /// The status the call leaves the job in when it applies; <see langword="null"/> for a call that
    /// writes nothing. It lets a try that follows an error recognise a write the earlier try had already
    /// made.
    /// </param>
    /// <param name="window">How long the tries may go on.</param>
    /// <param name="stoppingToken">The worker's shutdown token.</param>
    /// <param name="singleTry">
    /// Makes one try: a store error ends the step as <see cref="FinalizationResult.GaveUp"/> instead of waiting and trying
    /// again, and a call is given <see cref="StopCallBudget"/>. The finalization of a worker that is stopping asks for it.
    /// </param>
    /// <param name="lastTryOnStop">
    /// Makes one more try, as <see cref="TryOnceAfterStopAsync"/> does, when the worker's stop cancels the step. The
    /// completion of a handler that returned asks for it: the stop can land between the moment the worker read that it
    /// was not stopping and the write.
    /// </param>
    /// <param name="earlierTryMayHaveApplied">
    /// Whether an earlier try, which this one follows, may have applied the write before it ended: a refusal is then read
    /// back, as after a store error.
    /// </param>
    /// <returns>
    /// <see cref="FinalizationResult.Written"/> once the call applied;
    /// <see cref="FinalizationResult.Refused"/> when the store answered that the write
    /// did not apply (the lease is another attempt's, or the job is closed), or when this
    /// worker already knows the lease is lost; <see cref="FinalizationResult.GaveUp"/>
    /// when the window ran out first. The job is then left to the lease-expiry
    /// path: it is leased again once its lease runs out, and that lease counts
    /// as an attempt.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The handler never runs again from here: a store error belongs to the
    /// store, not to the handler. Repeating a call is safe because the store
    /// leaves a terminal job unchanged.
    /// </para>
    /// <para>
    /// A refusal is an answer, not an error, and is not tried again: the store
    /// fences the completion and release calls by the lease, so the same call would be
    /// refused again.
    /// </para>
    /// <para>
    /// The tries stop at the window's end even though the store fences the write: once
    /// the lease this worker can prove has run out, the job may belong to another worker
    /// already, and a write that is sent anyway only has the fence to stop it. The window
    /// closes at once when the renewal reports the lease lost. Shutdown ends the tries
    /// too; its cancellation propagates like that of any other store call.
    /// </para>
    /// <para>
    /// A call that neither answers nor throws is a failed try after one lease duration
    /// (<see cref="FinalizationWindow.CallBudget"/>); see <see cref="CallWithinAsync{T}"/>.
    /// The window cannot end such a call, so without the limit a store that hung held the
    /// attempt, the worker's slot and the lease renewal for ever.
    /// </para>
    /// </remarks>
    private async Task<FinalizationResult> RetryFinalizationAsync(
        JobRecord job,
        string step,
        Func<CancellationToken, ValueTask<bool>> call,
        JobStatus? appliedStatus,
        FinalizationWindow window,
        CancellationToken stoppingToken,
        bool singleTry = false,
        bool lastTryOnStop = false,
        bool earlierTryMayHaveApplied = false)
    {
        var delay = FinalizationRetryFirstDelay;
        var failedBefore = earlierTryMayHaveApplied;

        // A step that makes one try is a stopping worker's: each call is given the stop's budget, not a lease duration.
        var budget = singleTry ? StopBudgetOf(window.CallBudget) : window.CallBudget;

        while (true)
        {
            if (window.LeaseLost)
            {
                return FinalizationResult.Refused;
            }

            try
            {
                if (await CallWithinAsync(job, step, call, budget, stoppingToken).ConfigureAwait(false))
                {
                    return FinalizationResult.Written;
                }

                // 🚨 A refusal after an error is not yet a lost lease: the earlier try may have
                // committed and only its answer been lost (a dropped connection). The second try
                // then finds the job already closed, and the store answers false because the
                // lease is gone, which a write that applied also clears.
                return failedBefore
                    && appliedStatus is { } expected
                    && await AppliedByThisAttemptAsync(job, expected, budget, stoppingToken).ConfigureAwait(false)
                        ? FinalizationResult.Written
                        : FinalizationResult.Refused;
            }
            catch (OperationCanceledException) when (lastTryOnStop && stoppingToken.IsCancellationRequested)
            {
                return await TryOnceAfterStopAsync(job, step, call, appliedStatus, window).ConfigureAwait(false);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
            {
                if (singleTry)
                {
                    if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                    {
                        logger.LogWarning(
                            exception,
                            "Job {JobId}: could not {Step} while the worker was stopping, and it is not tried again. The job is left to its lease: it is leased again once the lease runs out, and that lease counts as an attempt.",
                            job.Id,
                            step);
                    }

                    return FinalizationResult.GaveUp;
                }

                failedBefore = true;

                var left = window.Left;

                if (left <= TimeSpan.Zero)
                {
                    var correlationId = SafeErrorText.NewCorrelationId();

                    if (logger is not null && logger.IsEnabled(LogLevel.Error))
                    {
                        logger.LogError(
                            exception,
                            "Job {JobId}: could not {Step} before the lease this worker can prove ran out. The job is left to lease expiry: it is leased again and that lease counts as an attempt. (ref: {CorrelationId})",
                            job.Id,
                            step,
                            correlationId);
                    }

                    return FinalizationResult.GaveUp;
                }

                if (delay > left)
                {
                    delay = left;
                }

                if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(exception, "Job {JobId}: could not {Step}; trying again in {Delay}.", job.Id, step, delay);
                }
            }

            try
            {
                await Task.Delay(delay, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lastTryOnStop && stoppingToken.IsCancellationRequested)
            {
                return await TryOnceAfterStopAsync(job, step, call, appliedStatus, window).ConfigureAwait(false);
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, FinalizationRetryMaxDelay.Ticks));
        }
    }

    /// <summary>
    /// Makes the one last try of a finalization step whose worker was told to stop in the middle of it, under no token of
    /// the stop's and bounded by <see cref="StopCallBudget"/>.
    /// </summary>
    /// <param name="job">The job being finalized.</param>
    /// <param name="step">What the call does, for the log.</param>
    /// <param name="call">The store call.</param>
    /// <param name="appliedStatus">The status the call leaves the job in when it applies.</param>
    /// <param name="window">The finalization window.</param>
    /// <returns>What the try came to.</returns>
    /// <remarks>
    /// The cancellation that ended the step before may have come after the store applied the write, so a refusal is read
    /// back before it is taken for a lost lease (see <see cref="RetryFinalizationAsync"/>). A store that fails again, or
    /// does not answer, leaves the job to its lease, like every write of a stopping worker.
    /// </remarks>
    private Task<FinalizationResult> TryOnceAfterStopAsync(
        JobRecord job,
        string step,
        Func<CancellationToken, ValueTask<bool>> call,
        JobStatus? appliedStatus,
        FinalizationWindow window)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Job {JobId}: the worker was told to stop while it was trying to {Step}; it tries once more, under no token of the stop's.",
                job.Id,
                step);
        }

        return RetryFinalizationAsync(
            job,
            step,
            call,
            appliedStatus,
            window,
            CancellationToken.None,
            singleTry: true,
            lastTryOnStop: false,
            earlierTryMayHaveApplied: true);
    }

    /// <summary>The longest one call of a finalization that runs while the worker stops may take: the call budget, cut to <see cref="StopCallBudget"/>.</summary>
    /// <param name="callBudget">The call budget a running worker has.</param>
    /// <returns>The shorter of the two.</returns>
    private static TimeSpan StopBudgetOf(TimeSpan callBudget)
        => callBudget < StopCallBudget ? callBudget : StopCallBudget;

    /// <summary>The longest a store call made under a lease may take: one lease duration, cut to the longest wait a timer takes.</summary>
    /// <param name="leaseDuration">How long one lease lasts.</param>
    /// <returns>The call budget. A lease duration the options validator lets through can be longer than a timer waits.</returns>
    private static TimeSpan CallBudgetOf(TimeSpan leaseDuration)
        => TimeSpan.FromMilliseconds(Math.Min(leaseDuration.TotalMilliseconds, TimerPeriod.MaxMilliseconds));

    /// <summary>Sends one store call made while the attempt's lease is still renewed, and waits for the answer no longer than <paramref name="budget"/>.</summary>
    /// <typeparam name="T">What the call answers.</typeparam>
    /// <param name="job">The leased job.</param>
    /// <param name="what">Which call it is, for the log.</param>
    /// <param name="call">The store call, given the token it must honor.</param>
    /// <param name="budget">How long the answer may take: <see cref="FinalizationWindow.CallBudget"/>, or <see cref="Timeout.InfiniteTimeSpan"/> where no renewal runs.</param>
    /// <param name="stoppingToken">The worker's shutdown token.</param>
    /// <returns>What the store answered.</returns>
    /// <exception cref="TimeoutException">The store did not answer in time; the callers count it as any other store error.</exception>
    /// <remarks>
    /// <para>
    /// The same shape as <see cref="RenewWithinAsync"/>: <see cref="Task.WaitAsync(TimeSpan, TimeProvider, CancellationToken)"/>
    /// ends the wait but not the call, so the call gets its own token to be cancelled (a store that honors it stops) and is
    /// looked at until it ends.
    /// </para>
    /// <para>
    /// Every store call of the finalization goes through here, the reads too: the renewal runs until the outcome is
    /// written, so a call that hangs keeps the lease alive and the job Running for ever, however the window is cut.
    /// </para>
    /// <para>
    /// A write let go of may still apply later. That is safe for the reason a repeated call is: the store fences both writes
    /// by the lease and the attempt, and the retry reads the job back (<see cref="AppliedByThisAttemptAsync"/>) before it
    /// takes a refusal for a lost lease.
    /// </para>
    /// </remarks>
    private async Task<T> CallWithinAsync<T>(
        JobRecord? job,
        string what,
        Func<CancellationToken, ValueTask<T>> call,
        TimeSpan budget,
        CancellationToken stoppingToken)
    {
        var callSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task<T> started;

        try
        {
            started = call(callSource.Token).AsTask();
        }
        catch
        {
            callSource.Dispose();

            throw;
        }

        var succeeded = false;

        try
        {
            var result = await started.WaitAsync(budget, _clock, stoppingToken).ConfigureAwait(false);
            succeeded = true;

            return result;
        }
        catch (TimeoutException exception) when (!started.IsCompleted)
        {
            // A store that throws a TimeoutException of its own has completed the call: that one passes through as it is.
            throw new TimeoutException($"The store did not answer within {budget}, the time one lease lasts.", exception);
        }
        finally
        {
            if (succeeded)
            {
                callSource.Dispose();
            }
            else if (started.IsCompleted)
            {
                // WaitAsync may have exited on cancellation or timeout right before started faulted; reading Exception
                // prevents a faulted store call from leaking as an unobserved task exception.
                _ = started.Exception;
                callSource.Dispose();
            }
            else
            {
                _ = AbandonCallAsync(job, what, started, callSource);
            }
        }
    }

    /// <summary>
    /// Reads a job's current status to label its metric. A store error is
    /// logged and answers <see langword="null"/>.
    /// </summary>
    /// <param name="job">The job to read.</param>
    /// <param name="budget">How long the read may take; see <see cref="CallWithinAsync{T}"/>.</param>
    /// <param name="stoppingToken">The worker's shutdown token.</param>
    /// <returns>The job's status, or <see langword="null"/> when the read failed or found no job.</returns>
    /// <remarks>
    /// The read decides only the metric and whether a cancelled job is written
    /// at all; the store already refuses a write on a terminal job. Observability
    /// must not break functionality, so a failed read never holds back the
    /// write that finalizes the job.
    /// </remarks>
    private async Task<JobStatus?> TryReadStatusAsync(JobRecord job, TimeSpan budget, CancellationToken stoppingToken)
    {
        try
        {
            var current = await CallWithinAsync(job, "status read", ct => jobStore.GetAsync(job.TenantId, job.Id, ct), budget, stoppingToken).ConfigureAwait(false);

            return current?.Status;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Could not read job {JobId} back to label its metric.", job.Id);
            }

            return null;
        }
    }

    /// <summary>
    /// Tells whether a job is in the status this attempt's own write leaves it in, on this attempt.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="expected">The status the write leaves the job in.</param>
    /// <param name="budget">How long the read may take; see <see cref="CallWithinAsync{T}"/>.</param>
    /// <param name="stoppingToken">The worker's shutdown token.</param>
    /// <returns>
    /// <see langword="true"/> when the job carries this attempt's number and that status; <see langword="false"/> when
    /// it does not, or the read failed.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The attempt number is what makes the answer this attempt's: it grows each time the job is leased and the
    /// store lets only the holder of that attempt close or requeue it, so no other writer leaves the job in a
    /// terminal status (or back in the queue) with this attempt's number. A cancelled job reads
    /// <see cref="JobStatus.Cancelled"/> and never matches.
    /// </para>
    /// <para>
    /// "Grows" is not "never goes down": <see cref="IJobStore.ReleaseInterruptedAsync"/> lowers the number by one, and the
    /// next lease of that job then carries the number the interrupted one had. The reading is weaker in one narrow case:
    /// this worker's lease was lost, another worker's attempt was given back, a third worker leased the job under this
    /// attempt's number and closed or requeued it, all in the time between this worker's write (which it has no clear
    /// answer for) and this read. The answer is then taken for this worker's own. A requeue read that way counts nothing
    /// wrongly; a closed job would be counted and published by this worker as well as by the one that closed it, a
    /// duplicate metric and webhook with the job's record right. The case needs a stop on one worker and a whole
    /// lease-and-close cycle on another inside the milliseconds of one read: it is accepted, not excluded.
    /// </para>
    /// <para>
    /// <see cref="StopRefusedRenewalAsync"/> reads a job back the same way and has the same limit.
    /// </para>
    /// </remarks>
    private async Task<bool> AppliedByThisAttemptAsync(JobRecord job, JobStatus expected, TimeSpan budget, CancellationToken stoppingToken)
    {
        try
        {
            var current = await CallWithinAsync(job, "status read", ct => jobStore.GetAsync(job.TenantId, job.Id, ct), budget, stoppingToken).ConfigureAwait(false);

            return current is not null && current.Attempt == job.Attempt && current.Status == expected;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Could not read job {JobId} back to learn whether an earlier try wrote its outcome.", job.Id);
            }

            return false;
        }
    }

    /// <summary>
    /// Tells why a write that needs the lease was refused: the job was cancelled in the
    /// meantime, or the lease is gone.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="step">What the refused write did, for the log.</param>
    /// <param name="budget">How long the read may take; see <see cref="CallWithinAsync{T}"/>.</param>
    /// <param name="stoppingToken">The worker's shutdown token.</param>
    /// <returns>
    /// <see langword="true"/> when the job is cancelled, which is counted like any cancelled
    /// job; <see langword="false"/> when the lease was lost, which the log records and nothing
    /// else follows from: the job belongs to another attempt, and that attempt counts it.
    /// </returns>
    /// <remarks>
    /// Cancelling a job clears its lease, so a cancelled job refuses a write exactly as a
    /// job that changed hands does. Only a read tells the two apart. A read that fails
    /// answers "lost": the write did not apply either way, and the worker must not count a
    /// job it cannot show it still owns.
    /// </remarks>
    private async Task<bool> IsCancelledAfterRefusalAsync(JobRecord job, string step, TimeSpan budget, CancellationToken stoppingToken)
    {
        if (await TryReadStatusAsync(job, budget, stoppingToken).ConfigureAwait(false) == JobStatus.Cancelled)
        {
            return true;
        }

        LogLeaseLost(job, $"the store refused to {step}");

        return false;
    }

    /// <summary>What one fenced finalization step came to.</summary>
    private enum FinalizationResult
    {
        /// <summary>The store applied the write.</summary>
        Written,

        /// <summary>The store answered that the write did not apply, or the lease was already known to be lost.</summary>
        Refused,

        /// <summary>Store errors used up the window.</summary>
        GaveUp,
    }
}
