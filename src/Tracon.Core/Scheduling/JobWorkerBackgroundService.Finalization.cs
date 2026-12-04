using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Tracon;

// Writes the outcome of an attempt to the job store: success, a give-back on
// interruption, and failure with retry or dead-lettering.
internal sealed partial class JobWorkerBackgroundService
{
    /// <summary>
    /// Writes the outcome of a handler that returned normally:
    /// <see cref="JobStatus.Completed"/>, or <see cref="JobStatus.Failed"/>
    /// when every item failed.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="span">The attempt's span; it is given its outcome here.</param>
    /// <param name="window">How long a store error may be retried.</param>
    /// <param name="startedAt">The monotonic timestamp taken when the attempt started.</param>
    /// <param name="stoppingToken">The worker's shutdown token.</param>
    /// <param name="stopping">
    /// Whether the handler returned while the worker was stopping: the writes then run under no token of the stop's, and
    /// each is tried once.
    /// </param>
    private async Task FinalizeSucceededAsync(
        JobRecord job,
        Activity? span,
        FinalizationWindow window,
        long startedAt,
        CancellationToken stoppingToken,
        bool stopping = false)
    {
        // 🚨 A handler that returned while the worker is stopping did its work, and the token those writes would be bound to
        // has already fallen: each store call would end in a cancellation, the job would stay Running, and the next worker
        // would run the handler again. The writes are made under no token of the stop's and each is bounded (see
        // StopCallBudget), and they are tried ONCE: retrying belongs to a worker that runs, and a stop that waited for a
        // store that keeps failing would hold the host open. A write that fails leaves the job to its lease.
        //
        // The stop can also land AFTER the handler returned and the reason was read: the writes then start under the token
        // that falls under them. A write that ends in the stop's cancellation is tried once more the same way (see
        // RetryFinalizationAsync, lastTryOnStop), so the completion of work that was done is not lost to the order of two
        // moments a millisecond apart.
        var writeToken = stopping ? CancellationToken.None : stoppingToken;

        IReadOnlyList<JobItemRecord> finalItems = [];

        var listed = await RetryFinalizationAsync(
            job,
            "read its items",
            async ct =>
            {
                finalItems = await jobStore.ListItemsAsync(job.Id, ct).ConfigureAwait(false);

                return true;
            },
            appliedStatus: null,
            window,
            writeToken,
            singleTry: stopping,
            lastTryOnStop: !stopping).ConfigureAwait(false);

        if (listed != FinalizationResult.Written)
        {
            return;
        }

        var allFailed = finalItems.Count > 0 && finalItems.All(item => item.Status == JobItemStatus.Failed);

        var completion = new JobCompletion
        {
            Status = allFailed ? JobStatus.Failed : JobStatus.Completed,
            CompletedAt = _clock.GetUtcNow(),
            ErrorMessage = allFailed ? "All of the job's items failed." : null,
        };

        var lease = LeaseOf(job);

        var completed = await RetryFinalizationAsync(
            job,
            "complete it",
            ct => jobStore.CompleteAsync(lease, completion, ct),
            completion.Status,
            window,
            writeToken,
            singleTry: stopping,
            lastTryOnStop: !stopping).ConfigureAwait(false);

        if (completed == FinalizationResult.GaveUp)
        {
            return;
        }

        // Read once the completion is answered: the stop may have fallen during it, and what follows is then made the way a
        // stopping worker makes it.
        var stoppedNow = stopping || stoppingToken.IsCancellationRequested;

        var finalStatus = completion.Status;

        if (completed == FinalizationResult.Refused)
        {
            // A job cancelled while its handler ran (the handler saw it through
            // IsCancelledAsync and exited early) is not overwritten: the store
            // refuses the write on a terminal job. Cancelled IS terminal, so the
            // attempt is still counted. A refusal for any other reason is a lost
            // lease: the job is another worker's, and that worker counts it.
            if (!await IsCancelledAfterRefusalAsync(
                    job,
                    "complete it",
                    stoppedNow ? StopBudgetOf(window.CallBudget) : window.CallBudget,
                    stoppedNow ? CancellationToken.None : stoppingToken).ConfigureAwait(false))
            {
                JobSpan.End(span, JobSpan.LeaseLost);

                return;
            }

            finalStatus = JobStatus.Cancelled;
        }

        window.Settled();

        JobSpan.End(
            span,
            finalStatus switch
            {
                JobStatus.Completed => JobSpan.Completed,
                JobStatus.Cancelled => JobSpan.Cancelled,
                _ => JobSpan.Failed,
            });

        RecordJobMetric(job, finalStatus, startedAt);

        if (finalStatus is JobStatus.Failed or JobStatus.Cancelled)
        {
            await CloseOpenEvalRunAsync(
                job,
                finalStatus == JobStatus.Cancelled ? EvalRunStatus.Cancelled : EvalRunStatus.Failed).ConfigureAwait(false);
        }

        await PublishJobOutcomeAsync(job, finalStatus, completion.ErrorMessage, stoppingToken, stoppedNow).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a job to the queue and gives back the attempt its lease counted, because its handler said, while the host
    /// was stopping, that it had not begun its work.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="span">The attempt's span; it is given its outcome here.</param>
    /// <param name="interrupted">What the handler threw.</param>
    /// <param name="window">The finalization window of the attempt.</param>
    /// <remarks>
    /// <para>
    /// A lease that runs out counts as an attempt, because a worker that crashed may have done work with side effects,
    /// and a job limited to one attempt is never run twice. A stop is not a crash, and a handler knows whether it had begun.
    /// The worker therefore never gives an attempt back on its own (a handler that began its work, and was cut off, keeps
    /// it), and it does so only on the handler's word and only while it is stopping: at any other time the exception is an
    /// ordinary failed attempt (see <see cref="FinalizeFailedAsync"/>).
    /// </para>
    /// <para>
    /// One try, under a token the stop did not cancel and bounded by <see cref="StopCallBudget"/>, as the completion of a
    /// job that returned while the host stopped (see <see cref="FinalizeSucceededAsync"/>). A store that fails or does not answer
    /// leaves the job to its lease, and the log says so. The write is fenced by the lease, so a job that was cancelled in
    /// the meantime, or that another worker holds, is not changed.
    /// </para>
    /// <para>
    /// Deliberately NOT counted as a finished job: the job has not finished, it is leased again, as after a release for
    /// another attempt.
    /// </para>
    /// </remarks>
    private async Task GiveAttemptBackAsync(JobRecord job, Activity? span, JobInterruptedException interrupted, FinalizationWindow window)
    {
        if (window.LeaseLost)
        {
            JobSpan.End(span, JobSpan.LeaseLost);

            return;
        }

        var lease = LeaseOf(job);

        try
        {
            var released = await CallWithinAsync(
                job,
                "give the attempt back",
                ct => jobStore.ReleaseInterruptedAsync(lease, ct),
                StopBudgetOf(window.CallBudget),
                CancellationToken.None).ConfigureAwait(false);

            window.Settled();

            JobSpan.End(span, released ? JobSpan.Interrupted : JobSpan.LeaseLost);

            if (logger is null || !logger.IsEnabled(LogLevel.Information))
            {
                return;
            }

            if (released)
            {
                logger.LogInformation(
                    "Job {JobId} went back to the queue with attempt {Attempt} given back: its handler had not begun its work when the worker stopped. ({Reason})",
                    job.Id,
                    job.Attempt,
                    interrupted.Reason ?? "no reason given");
            }
            else
            {
                logger.LogInformation(
                    "Job {JobId} attempt {Attempt} was not given back: the job is no longer this worker's attempt to return (cancelled, or leased by another worker). ({Reason})",
                    job.Id,
                    job.Attempt,
                    interrupted.Reason ?? "no reason given");
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    exception,
                    "Job {JobId}: could not give attempt {Attempt} back while the worker was stopping, and it is not tried again. The job is left to its lease: it is leased again once the lease runs out, and that lease counts as an attempt.",
                    job.Id,
                    job.Attempt);
            }
        }
    }

    /// <summary>
    /// Writes the outcome of a handler that threw: released for another
    /// attempt, or <see cref="JobStatus.Failed"/> on the last one.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="span">The attempt's span; it is given its outcome and the type of what the handler threw here.</param>
    /// <param name="exception">What the handler threw.</param>
    /// <param name="maxAttempts">The job's attempt limit.</param>
    /// <param name="options">The worker's settings, read for the wait before the next attempt.</param>
    /// <param name="window">How long a store error may be retried.</param>
    /// <param name="startedAt">The monotonic timestamp taken when the attempt started.</param>
    /// <param name="maxDurationExceeded">
    /// The time limit the attempt reached, when that is why the handler's token was
    /// cancelled; <see langword="null"/> otherwise.
    /// </param>
    /// <param name="stoppingToken">The worker's shutdown token.</param>
    /// <remarks>
    /// <para>
    /// A <see cref="NonRetryableJobException"/> fails the job on this attempt,
    /// whatever attempts are left: the handler's work is done, and running it
    /// again would repeat it. Its message already carries a stable code
    /// and the reference of the one log entry its thrower wrote, so it is
    /// persisted as is and not logged a second time.
    /// </para>
    /// <para>
    /// A <see cref="JobPermanentFailureException"/> fails the job on this attempt as well: the handler decided
    /// another attempt cannot succeed. Its code is what is persisted (with a reference), and its free text and its
    /// inner exception go to the log under that reference once the job is known not to be cancelled. An attempt that
    /// reached its time limit is judged by the limit instead (below), and the log says the code was set aside.
    /// </para>
    /// <para>
    /// A failure <see cref="FinalFailure.IsFinal"/> calls final fails the job on
    /// this attempt too: the next attempt would get the same answer and pay for the
    /// work again. It is logged and persisted like any other failure. A
    /// <see cref="JobRetryException"/> is the handler asking for another attempt,
    /// and it gets one.
    /// </para>
    /// <para>
    /// An attempt that reached its time limit fails with
    /// <see cref="JobErrorCodes.MaxDurationExceeded"/>, whatever the handler threw on
    /// its way out: the exception is the handler noticing its token, not the cause. It
    /// counts like any failed attempt.
    /// </para>
    /// </remarks>
    // A timed-out attempt is a failed attempt, leased again while attempts are left.
    private async Task FinalizeFailedAsync(
        JobRecord job,
        Activity? span,
        Exception exception,
        int maxAttempts,
        TraconSchedulingOptions options,
        FinalizationWindow window,
        long startedAt,
        TimeSpan? maxDurationExceeded,
        CancellationToken stoppingToken)
    {
        var nonRetryable = exception is NonRetryableJobException;

        // An attempt that reached its time limit is judged by the limit, whatever the handler threw on its way out: the
        // exception is the handler noticing its token. That holds for a permanent failure too, or a handler that wraps
        // every exception into one would turn a timeout into a failure that is never tried again.
        var permanent = maxDurationExceeded is null ? exception as JobPermanentFailureException : null;

        // Only a handler that is stopping with the worker may hand its attempt back (see GiveAttemptBackAsync). Thrown at any
        // other time it is an ordinary failed attempt, and the log says so: a handler has no way to run its own job again for
        // free while the process stays up.
        if (exception is JobInterruptedException interrupted && logger is not null && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "Job {JobId} attempt {Attempt}: the handler threw JobInterruptedException while the worker was not stopping, so the attempt counts as failed like any other. ({Reason})",
                job.Id,
                job.Attempt,
                interrupted.Reason ?? "no reason given");
        }

        // Read from the failure's stable identity, never its text. An attempt
        // that reached its time limit is not judged by what the handler threw on its
        // way out (see the remarks).
        var final = nonRetryable
            || permanent is not null
            || (maxDurationExceeded is null && exception is not JobRetryException && FinalFailure.IsFinal(exception));
        var correlationId = SafeErrorText.NewCorrelationId();
        string safeMessage;

        if (permanent is not null)
        {
            // The stored message is the code and the reference and nothing else. The handler is no logger: its free text
            // goes to the log under that reference, once, after the cancel check below.
            safeMessage = JobErrorCodes.Format(permanent.Code, correlationId);
        }
        else if (!nonRetryable && maxDurationExceeded is { } limit)
        {
            if (exception is JobPermanentFailureException setAside && logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Job {JobId} attempt {Attempt}: the handler threw JobPermanentFailureException with code {Code} after the attempt reached its time limit of {MaxDuration}. The time limit decides: the code is set aside, and the job is leased again while attempts are left. (ref: {CorrelationId})",
                    job.Id,
                    job.Attempt,
                    setAside.Code,
                    limit,
                    correlationId);
            }

            if (logger is not null && logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(
                    exception,
                    "Job {JobId} reached its time limit of {MaxDuration} on attempt {Attempt}; its handler was cancelled. (ref: {CorrelationId})",
                    job.Id,
                    limit,
                    job.Attempt,
                    correlationId);
            }

            safeMessage = JobErrorCodes.Format(JobErrorCodes.MaxDurationExceeded, correlationId);
        }
        else
        {
            if (!nonRetryable && logger is not null && logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(exception, "Job {JobId} failed. (ref: {CorrelationId})", job.Id, correlationId);
            }

            // A NonRetryableJobException is a TraconException, so its message (the
            // code and its own reference) is what this produces.
            safeMessage = SafeErrorText.ForPersistence(exception, correlationId);
        }

        // 🚨 Cancelled is terminal. A handler that saw the cancel and
        // threw on its way out used to be treated as a plain failure: with
        // attempts left the job went back to Pending and ran again, on the
        // last attempt it became Failed. The store refuses both writes on a
        // terminal job too; this read is what keeps the metric honest, so a
        // read that fails does not hold back the write below.
        if (await TryReadStatusAsync(job, window.CallBudget, stoppingToken).ConfigureAwait(false) == JobStatus.Cancelled)
        {
            JobSpan.End(span, JobSpan.Cancelled);
            RecordJobMetric(job, JobStatus.Cancelled, startedAt);
            await CloseOpenEvalRunAsync(job, EvalRunStatus.Cancelled).ConfigureAwait(false);

            return;
        }

        // What the span says about this failure: the exception's TYPE, and a stable code where the failure has one (the
        // handler's own validated code, or the time limit's). Never the exception's message.
        var timedOut = !nonRetryable && maxDurationExceeded is not null;
        var errorCode = permanent?.Code ?? (timedOut ? JobErrorCodes.MaxDurationExceeded : null);

        // The record of a failure that was decided for good is written only for a job that did fail: a cancelled job above
        // is not one, and an error entry for it would be misleading.
        if (permanent is not null && logger is not null && logger.IsEnabled(LogLevel.Error))
        {
            logger.LogError(
                exception,
                "Job {JobId} failed for good on attempt {Attempt} with code {Code}: {Reason} (ref: {CorrelationId})",
                job.Id,
                job.Attempt,
                permanent.Code,
                permanent.Reason ?? "no reason given",
                correlationId);
        }

        if (final || job.Attempt >= maxAttempts)
        {
            var completion = new JobCompletion
            {
                Status = JobStatus.Failed,
                CompletedAt = _clock.GetUtcNow(),
                ErrorMessage = safeMessage,
            };

            var failLease = LeaseOf(job);

            var failed = await RetryFinalizationAsync(
                job,
                "fail it",
                ct => jobStore.CompleteAsync(failLease, completion, ct),
                JobStatus.Failed,
                window,
                stoppingToken).ConfigureAwait(false);

            if (failed == FinalizationResult.Written)
            {
                window.Settled();

                JobSpan.End(span, timedOut ? JobSpan.TimeLimit : JobSpan.Failed, exception, errorCode);
                RecordJobMetric(job, JobStatus.Failed, startedAt);
                await CloseOpenEvalRunAsync(job, EvalRunStatus.Failed).ConfigureAwait(false);
                await PublishJobOutcomeAsync(job, JobStatus.Failed, safeMessage, stoppingToken).ConfigureAwait(false);
            }
            else if (failed == FinalizationResult.Refused)
            {
                if (await IsCancelledAfterRefusalAsync(job, "fail it", window.CallBudget, stoppingToken).ConfigureAwait(false))
                {
                    // Cancelled between the read above and this write.
                    JobSpan.End(span, JobSpan.Cancelled);
                    RecordJobMetric(job, JobStatus.Cancelled, startedAt);
                    await CloseOpenEvalRunAsync(job, EvalRunStatus.Cancelled).ConfigureAwait(false);
                }
                else
                {
                    JobSpan.End(span, JobSpan.LeaseLost);
                }
            }

            return;
        }

        // The handler may request a delay; if not, the setting's growing wait applies, and with that off the job is
        // immediately re-leasable. The handler's value always wins. What a handler asks for is a request, and a store
        // refuses a call whose delay is outside its range: the worker brings the request into range and says so, instead
        // of handing the store a value it throws on, which would leave the job Running until its lease ran out.
        var requestedRetryAfter = (exception as JobRetryException)?.RetryAfter;
        var retryAfter = LeaseTimeRange.ClampRetryDelay(requestedRetryAfter, out var retryAfterChanged);

        if (requestedRetryAfter is null)
        {
            retryAfter = JobRetryBackoff.DelayAfter(job.Attempt, options);
        }

        if (retryAfterChanged && logger is not null && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "Job {JobId} attempt {Attempt}: the handler asked to retry after {Requested}, which is outside the range the job store accepts (zero to about 68 years); the job is retried after {Used} instead.",
                job.Id,
                job.Attempt,
                requestedRetryAfter,
                retryAfter ?? TimeSpan.Zero);
        }

        var releaseLease = LeaseOf(job);

        var released = await RetryFinalizationAsync(
            job,
            "release it for another attempt",
            ct => jobStore.ReleaseForRetryAsync(releaseLease, safeMessage, retryAfter, ct),
            JobStatus.Pending,
            window,
            stoppingToken).ConfigureAwait(false);

        if (released == FinalizationResult.Written)
        {
            window.Settled();

            JobSpan.End(span, timedOut ? JobSpan.TimeLimit : JobSpan.Retry, exception, errorCode);
        }
        else if (released == FinalizationResult.Refused)
        {
            if (await IsCancelledAfterRefusalAsync(job, "release it for another attempt", window.CallBudget, stoppingToken).ConfigureAwait(false))
            {
                // Cancelled between the read above and this write.
                JobSpan.End(span, JobSpan.Cancelled);
                RecordJobMetric(job, JobStatus.Cancelled, startedAt);
                await CloseOpenEvalRunAsync(job, EvalRunStatus.Cancelled).ConfigureAwait(false);
            }
            else
            {
                JobSpan.End(span, JobSpan.LeaseLost);
            }
        }

        // 🚨 Deliberately NOT counted. The job has not finished; it will be
        // leased again. Counting a release for retry would turn
        // tracon.job.executions from "how many jobs finished" into "how many
        // things happened", and a job with MaxAttempts=3 that eventually
        // fails would be counted three times instead of once.
    }

    /// <summary>
    /// The time a job's finalization may spend trying a store call again,
    /// fixed when the handler returns.
    /// </summary>
    /// <remarks>
    /// Fixed, and not moved by later renewals: a store that keeps renewing the
    /// lease while it refuses the completion would otherwise hold the job
    /// Running, and the worker's slot, without end. It closes early when the
    /// renewal reports the lease lost.
    /// </remarks>
    private sealed class FinalizationWindow(TimeProvider clock, LeaseRenewal renewal)
    {
        private readonly long _openedAt = clock.GetTimestamp();
        private TimeSpan Length { get; } = renewal.ProvableRemaining;

        /// <summary>Gets whether the lease was lost: nothing is written for this attempt.</summary>
        public bool LeaseLost => renewal.IsLost;

        /// <summary>
        /// Gets how long one store call of the finalization may take: one lease duration. A call that takes longer has
        /// outlived any lease it was made under, and the window cannot end it.
        /// </summary>
        public TimeSpan CallBudget => CallBudgetOf(renewal.Duration);

        /// <summary>The time left; zero or negative once the window has closed.</summary>
        public TimeSpan Left => renewal.IsLost ? TimeSpan.Zero : Length - clock.GetElapsedTime(_openedAt);

        /// <summary>
        /// Says the attempt's outcome is written, so the lease no longer needs renewing. A renewal that
        /// went on would be refused (the job is closed or requeued) and read as a lost lease.
        /// </summary>
        public void Settled() => renewal.Stop();
    }
}
