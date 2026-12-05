using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Writes the job behind an eval run whose <see cref="EvalRunStatus.Pending"/> row is already open, and closes that row
/// when the queue refuses the job.
/// </summary>
/// <remarks>
/// <para>
/// An eval run request writes its row BEFORE its job, so every worker that leases the job finds the row: a job the worker
/// fails before its handler closes the row, and the handler never meets a job without one. The other order let a worker
/// lease the job between the two writes; the row then came after the worker's close and stayed
/// <see cref="EvalRunStatus.Pending"/> for ever, and a client polling it to its end waited for ever.
/// </para>
/// <para>
/// If the enqueue throws, the job is read back first: a job that is there was written (by this call, before a failure
/// that came after the write) and owns the row, which is left open for it. With no job, no worker will close the row,
/// so it is closed <see cref="EvalRunStatus.Failed"/> with no case passed and the queue's exception is rethrown. An eval
/// store that also fails here does not hide the queue's exception: the close is logged and the row stays
/// <see cref="EvalRunStatus.Pending"/>, with no job.
/// </para>
/// </remarks>
internal static class EvalRunPlaceholder
{
    /// <summary>Enqueues <paramref name="job"/>; closes <paramref name="run"/> as failed if the enqueue throws and no job was stored.</summary>
    /// <param name="jobStore">The queue.</param>
    /// <param name="evalStore">The store that holds <paramref name="run"/>.</param>
    /// <param name="job">The eval job. Its <see cref="JobRecord.Id"/> is the run's <see cref="EvalRun.JobId"/>.</param>
    /// <param name="items">The job's items, one per case.</param>
    /// <param name="run">The open row, already written.</param>
    /// <param name="clock">Stamps the close.</param>
    /// <param name="logger">Logs the refusal with a correlation id.</param>
    /// <param name="cancellationToken">The cancellation token for the enqueue. The close does not observe it.</param>
    /// <returns>The stored job.</returns>
    public static async ValueTask<JobRecord> EnqueueAsync(
        IJobStore jobStore,
        IEvalStore evalStore,
        JobRecord job,
        IReadOnlyList<string> items,
        EvalRun run,
        TimeProvider clock,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            return await jobStore.EnqueueAsync(job, items, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (await QueuedRunPlaceholder.FindWrittenAsync(jobStore, job, logger).ConfigureAwait(false) is { } written)
            {
                return written;
            }

            var correlationId = SafeErrorText.NewCorrelationId();

            logger.LogError(
                exception,
                "Eval run {EvalRunId} could not be queued; its row is closed as Failed. (ref: {CorrelationId})",
                run.Id,
                correlationId);

            try
            {
                var closed = await evalStore.CompleteRunAsync(
                    new EvalRunCompletion
                    {
                        EvalRunId = run.Id,
                        Status = EvalRunStatus.Failed,
                        CompletedAt = clock.GetUtcNow(),
                        Total = run.Total,
                        Passed = 0,
                        Failed = run.Total,
                    },
                    CancellationToken.None).ConfigureAwait(false);

                if (!closed)
                {
                    logger.LogWarning(
                        "Eval run {EvalRunId} was already closed when its refused job came to close it; it is left as it is. (ref: {CorrelationId})",
                        run.Id,
                        correlationId);
                }
            }
            catch (Exception closeException)
            {
                logger.LogWarning(
                    closeException,
                    "Eval run {EvalRunId} stays Pending: its row could not be closed. (ref: {CorrelationId})",
                    run.Id,
                    correlationId);
            }

            throw;
        }
    }
}
