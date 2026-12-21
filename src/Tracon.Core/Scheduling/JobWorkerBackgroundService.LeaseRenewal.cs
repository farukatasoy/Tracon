using Microsoft.Extensions.Logging;

namespace Tracon;

// Keeps a leased job's lease alive while it runs, and handles a lost or
// refused renewal and an abandoned store call.
internal sealed partial class JobWorkerBackgroundService
{
    private void LogLeaseLost(JobRecord job, string why)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "Job {JobId} attempt {Attempt}: this worker no longer holds the lease ({Reason}); the attempt's result is not written.",
                job.Id,
                job.Attempt,
                why);
        }
    }

    /// <summary>Builds the lease this worker holds on <paramref name="job"/>, a record <c>LeaseAsync</c> returned to it.</summary>
    /// <param name="job">The leased job.</param>
    /// <returns>The lease: the job, this worker, and the attempt the lease counted.</returns>
    /// <remarks>
    /// Built from the worker's own identity, not from <see cref="JobRecord.LeaseOwner"/>: the worker
    /// knows who it leased as, whether or not a store fills that field on the record it returns.
    /// </remarks>
    private JobLease LeaseOf(JobRecord job)
        => new() { JobId = job.Id, Owner = _ownerId, Attempt = job.Attempt };

    private LeaseRenewal StartLeaseRenewal(
        JobRecord job,
        TimeSpan leaseDuration,
        long leaseRequestedAt,
        CancellationToken stoppingToken)
    {
        // A third, not a half: at half, the renewal after a missed one
        // lands exactly on the expiry, so one transient store error was enough
        // to let another worker take the job. A third leaves one miss of margin
        // — the same reason SingletonGuard renews at a third.
        var interval = leaseDuration / 3;

        if (interval <= TimeSpan.Zero)
        {
            interval = TimeSpan.FromSeconds(30);
        }

        // The margin is one renewal interval: finalization stops
        // retrying that long before the lease this worker can prove runs out,
        // which leaves room for a write still in flight and for clock skew
        // between workers.
        var renewal = new LeaseRenewal(_clock, leaseDuration, interval, leaseRequestedAt, stoppingToken);

        _ = RenewLoopAsync(job, leaseDuration, interval, renewal, renewal.Token);

        return renewal;
    }

    private async Task RenewLoopAsync(
        JobRecord job,
        TimeSpan leaseDuration,
        TimeSpan interval,
        LeaseRenewal renewal,
        CancellationToken token)
    {
        var lease = LeaseOf(job);

        try
        {
            using var timer = new PeriodicTimer(interval, _clock);

            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                // 🚨 The catch is PER TICK. One try around the whole loop
                // ended renewal for good on the first transient store error: the
                // handler kept running, the lease ran out, and another worker
                // leased the job and ran it a second time beside the first.
                // A store ERROR is a missed tick; only an ANSWER (the store says the
                // lease is not this worker's) or a lease that can no longer be proven
                // ends the renewal, and then the handler is told.
                try
                {
                    var requestedAt = _clock.GetTimestamp();

                    switch (await RenewWithinAsync(job, lease, leaseDuration, renewal.CallBudget, token).ConfigureAwait(false))
                    {
                        case RenewalOutcome.Renewed:
                            renewal.Confirm(requestedAt);

                            continue;

                        case RenewalOutcome.Unanswered:
                            await LoseLeaseAsync(job, renewal, "a renewal did not answer before the lease could no longer be proven").ConfigureAwait(false);

                            return;

                        default:
                            // The attempt may have ended while the answer was on its way: a job this worker closed answers
                            // "refused" too, and that is not a lease lost.
                            if (token.IsCancellationRequested)
                            {
                                return;
                            }

                            await StopRefusedRenewalAsync(job, renewal, token).ConfigureAwait(false);

                            return;
                    }
                }
                catch (Exception exception) when (OperationCancellation.IsFailure(exception, token))
                {
                    if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                    {
                        logger.LogWarning(exception, "Lease renewal failed: {JobId}. The next tick tries again.", job.Id);
                    }

                    // Errors cannot go on for ever: past the point the lease can be proven
                    // the job may be another worker's, and this one cannot tell.
                    if (renewal.ProvableRemaining <= TimeSpan.Zero)
                    {
                        await LoseLeaseAsync(job, renewal, "its renewals kept failing until the lease could no longer be proven").ConfigureAwait(false);

                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The job finished, or the worker is shutting down. Only then: a
            // store's own timeout is a renewal failure and is logged above.
        }
    }

    /// <summary>How one renewal call came out.</summary>
    private enum RenewalOutcome
    {
        /// <summary>The store extended the lease.</summary>
        Renewed,

        /// <summary>The store answered that the lease is not this worker's (or the job is closed).</summary>
        Refused,

        /// <summary>The store did not answer within the time the lease could still be proven.</summary>
        Unanswered,
    }

    /// <summary>Sends one renewal and waits for the answer no longer than <paramref name="budget"/>.</summary>
    /// <param name="job">The leased job.</param>
    /// <param name="lease">The lease to renew.</param>
    /// <param name="leaseDuration">The duration to renew it for.</param>
    /// <param name="budget">How long the answer may take: what is left of the lease this worker can prove.</param>
    /// <param name="token">The renewal's token.</param>
    /// <returns>What the store answered, or <see cref="RenewalOutcome.Unanswered"/> when it did not in time.</returns>
    /// <remarks>
    /// <para>
    /// A call that never returns used to hold the loop for good: the lease ran out under a handler that was never told. The
    /// wait is bounded and the call is let go of when the time is up. <see cref="Task.WaitAsync(TimeSpan, TimeProvider, CancellationToken)"/>
    /// ends the wait but not the call, so the call gets its own token to be cancelled (a store that honors it stops) and
    /// is looked at until it ends, or what it ends with would surface later as an unobserved exception.
    /// </para>
    /// <para>
    /// An answer that comes after the time is up is not read: the loop has given the lease up by then, and what the store
    /// says about a lease the worker can no longer prove does not give it back.
    /// </para>
    /// </remarks>
    private async Task<RenewalOutcome> RenewWithinAsync(
        JobRecord job,
        JobLease lease,
        TimeSpan leaseDuration,
        TimeSpan budget,
        CancellationToken token)
    {
        var callSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<bool> call;

        try
        {
            call = jobStore.RenewLeaseAsync(lease, leaseDuration, callSource.Token).AsTask();
        }
        catch
        {
            callSource.Dispose();

            throw;
        }

        var succeeded = false;

        try
        {
            var renewed = await call.WaitAsync(budget, _clock, token).ConfigureAwait(false);
            succeeded = true;

            return renewed ? RenewalOutcome.Renewed : RenewalOutcome.Refused;
        }
        catch (TimeoutException) when (!call.IsCompleted)
        {
            // A store that throws a TimeoutException of its own has completed the call: that one is a failed renewal.
            return RenewalOutcome.Unanswered;
        }
        finally
        {
            if (succeeded)
            {
                callSource.Dispose();
            }
            else if (call.IsCompleted)
            {
                // WaitAsync may have exited on cancellation or timeout right before call faulted; reading Exception
                // prevents a faulted renewal from leaking as an unobserved task exception.
                _ = call.Exception;
                callSource.Dispose();
            }
            else
            {
                _ = AbandonCallAsync(job, "renewal", call, callSource);
            }
        }
    }

    /// <summary>
    /// Cancels a store call the worker will not wait for any longer, and looks at how it ends.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="what">Which call it was, for the log.</param>
    /// <param name="call">The call that has not ended.</param>
    /// <param name="callSource">The call's token source; disposed once the call has ended, not before, because the call may still read its token.</param>
    /// <returns>A task that ends with the call and never faults.</returns>
    private async Task AbandonCallAsync(JobRecord? job, string what, Task call, CancellationTokenSource callSource)
    {
        // The token that governs the call, read while the source is alive.
        var callToken = callSource.Token;

        try
        {
            try
            {
                await callSource.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, callToken))
            {
                // A callback the store put on the token threw. The loop has nothing to do with it.
                LogAbandonedCall(job, what, exception);
            }

            await call.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callToken.IsCancellationRequested)
        {
            // The call honored the token the loop cancelled.
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, callToken))
        {
            // Nobody is waiting for the answer any more; looking at the failure keeps it from surfacing later as an
            // unobserved one.
            LogAbandonedCall(job, what, exception);
        }
        finally
        {
            callSource.Dispose();
        }
    }

    private void LogAbandonedCall(JobRecord? job, string what, Exception exception)
    {
        if (logger is not null && logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(exception, "The {Call} call of job {JobId} that the worker gave up on ended with an error.", what, job?.Id);
        }
    }

    /// <summary>
    /// Gives the lease up: says why, and tells the handler.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="renewal">The attempt's renewal.</param>
    /// <param name="why">Why the lease can no longer be counted on.</param>
    /// <returns>A task that completes when the handler's token has been cancelled.</returns>
    private async Task LoseLeaseAsync(JobRecord job, LeaseRenewal renewal, string why)
    {
        LogLeaseLost(job, why);

        if (await renewal.MarkLostAsync().ConfigureAwait(false) is { } failure
            && logger is not null
            && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                failure,
                "Job {JobId}: a callback on the handler's token threw while the lease loss was announced; the handler is stopped all the same.",
                job.Id);
        }
    }

    /// <summary>
    /// Handles a renewal the store refused: ends the renewal, and tells the handler when the
    /// job has changed hands.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="renewal">The attempt's renewal.</param>
    /// <param name="token">The renewal's token.</param>
    /// <returns>A task that completes when the refusal has been handled.</returns>
    /// <remarks>
    /// Cancelling a job clears its lease, so a refusal may only mean the job was cancelled. That case
    /// is the cancel watch's: it reads the status itself, stops the handler as a cancel and counts the
    /// job as cancelled, and a handler told that its lease was lost would leave a cancelled job's
    /// checkpoints behind. A read that throws propagates to the loop, which counts it as a missed
    /// tick and asks again on the next one. A read that comes back after the attempt ended finds the job
    /// this worker closed, and says nothing about a lease.
    /// </remarks>
    private async Task StopRefusedRenewalAsync(JobRecord job, LeaseRenewal renewal, CancellationToken token)
    {
        var current = await CallWithinAsync(job, "status read after a refused renewal", ct => jobStore.GetAsync(job.TenantId, job.Id, ct), renewal.CallBudget, token).ConfigureAwait(false);

        // A job this attempt closed or put back in the queue reads closed or pending under this attempt's number: the
        // store lets only the holder of the attempt write that, and the number grows when the job is leased again. (It
        // also goes down by one when a handler hands its attempt back while the host stops, so for the milliseconds
        // between that release and a second worker closing the same job the answer can be that worker's: see
        // AppliedByThisAttemptAsync for what a wrong "mine" costs. A worker that has given its attempt back has stopped
        // renewing, so this read is not made for it.) The
        // renewal is stopped when the worker has the answer of that write, not when the store commits it, so a renewal
        // sent in between is refused because of the write this worker made. Giving the lease up then also stops the retry
        // of a write whose answer was lost.
        if (current is null
            || current.Status == JobStatus.Cancelled
            || (current.Attempt == job.Attempt && current.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Pending)
            || token.IsCancellationRequested)
        {
            return;
        }

        await LoseLeaseAsync(job, renewal, "the store refused the renewal").ConfigureAwait(false);
    }

    /// <summary>
    /// The renewal of one running job's lease, and how much of that lease
    /// this worker can prove it still holds. Disposing it stops the renewal.
    /// </summary>
    /// <remarks>
    /// The proof is the moment the lease was requested, or the moment the last
    /// successful renewal was sent, plus the lease duration. Both moments are
    /// taken before the store call, so the proof never outlasts the store's
    /// own deadline.
    /// </remarks>
    private sealed class LeaseRenewal : IDisposable
    {
        private readonly TimeProvider _clock;
        private readonly TimeSpan _margin;
        private readonly CancellationTokenSource _cts;
        private readonly CancellationTokenSource _lost = new();
        private long _confirmedAt;
        private int _isLost;

        public LeaseRenewal(
            TimeProvider clock,
            TimeSpan duration,
            TimeSpan margin,
            long leaseRequestedAt,
            CancellationToken stoppingToken)
        {
            _clock = clock;
            Duration = duration;
            _margin = margin;
            _confirmedAt = leaseRequestedAt;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        }

        /// <summary>Cancelled when the renewal stops. Read it before <see cref="Dispose"/>.</summary>
        public CancellationToken Token => _cts.Token;

        /// <summary>Cancelled when the lease is lost. Read it before <see cref="Dispose"/>.</summary>
        public CancellationToken LostToken => _lost.Token;

        /// <summary>Gets whether the lease was lost: the store refused a renewal, or none could be proven in time.</summary>
        public bool IsLost => Volatile.Read(ref _isLost) != 0;

        /// <summary>Gets how long one lease lasts.</summary>
        public TimeSpan Duration { get; }

        /// <summary>
        /// The time left on the lease this worker can prove, less the margin.
        /// Zero or negative once the margin is reached.
        /// </summary>
        public TimeSpan ProvableRemaining
            => Duration - _margin - _clock.GetElapsedTime(Volatile.Read(ref _confirmedAt));

        /// <summary>
        /// How long a renewal sent now may go unanswered before the lease is given up: the time left on the proven lease,
        /// less the margin, and never less than half a margin.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A tick that comes on schedule leaves a full margin to prove (the last confirmation was one interval ago), so
        /// the renewal is given up at the point the proof ends. A tick that comes after a missed one finds that point
        /// reached, and a store that is healthy must still be able to answer: it gets half a margin, which leaves the other
        /// half as the time to stop in before the lease runs out. The budget is one continuous function of the time
        /// left, so a renewal that is a few milliseconds earlier or later is given the same time within a few
        /// milliseconds. It is never zero or negative, and not "lost at once" when the proof has run out: a store that
        /// answers the next renewal still tells who holds the lease, and a worker whose clock jumped past the lease on a
        /// healthy store finishes its job (see <c>JobLeaseClockStepTests</c>).
        /// </para>
        /// </remarks>
        public TimeSpan CallBudget
            => TimeSpan.FromTicks(Math.Max(ProvableRemaining.Ticks, _margin.Ticks / 2));

        /// <summary>Records a renewal that succeeded.</summary>
        /// <param name="requestedAt">The monotonic timestamp taken before the renewal was sent.</param>
        public void Confirm(long requestedAt)
        {
            // A renewal sent after the proven lease ran out proves nothing: the job
            // may have changed hands in between, and an answer that only says the
            // lease was extended says nothing about who holds it now.
            if (_clock.GetElapsedTime(Volatile.Read(ref _confirmedAt), requestedAt) < Duration)
            {
                Volatile.Write(ref _confirmedAt, requestedAt);
            }
        }

        /// <summary>Records that the lease is lost and cancels <see cref="LostToken"/>.</summary>
        /// <returns>
        /// What a callback registered on the token threw while the token was cancelled, or <see langword="null"/>. The
        /// loss is recorded and the token is cancelled whatever the callbacks do.
        /// </returns>
        /// <remarks>
        /// The handler's token is linked to this one, and a token that is cancelled runs the callbacks registered on it on
        /// the thread that cancelled it. A callback of the handler's that throws must not leave the renewal loop with the
        /// exception: the loop runs as a task nobody awaits, and the failure would be lost.
        /// </remarks>
        public async ValueTask<Exception?> MarkLostAsync()
        {
            Volatile.Write(ref _isLost, 1);

            try
            {
                await _lost.CancelAsync().ConfigureAwait(false);

                return null;
            }
            catch (ObjectDisposedException)
            {
                // The attempt ended while the loop was answering: nobody is left to tell.
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        /// <summary>Stops the renewal once the attempt's outcome is written. Safe to call more than once.</summary>
        public void Stop()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed: the renewal has stopped.
            }
        }

        /// <summary>Stops the renewal.</summary>
        public void Dispose()
        {
            _cts.Cancel();
            _cts.Dispose();
            _lost.Dispose();
        }
    }
}
