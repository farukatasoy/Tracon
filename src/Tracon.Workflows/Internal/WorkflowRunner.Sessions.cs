using Microsoft.Extensions.Logging;

namespace Tracon;

// Reads the state of the session a workflow run belongs to: open runs, source
// labels, and checkpoints to discard.
internal sealed partial class WorkflowRunner
{
    /// <summary>
    /// Whether a run that closes now is not finished: a worker that is stopping
    /// cancelled it, or its job's lease went to another worker, and the job continues
    /// it from the latest checkpoint when it is leased again (or, in the second case,
    /// already has).
    /// </summary>
    /// <param name="status">The status the run closes with.</param>
    /// <returns><see langword="true"/> when the run's checkpoints must outlive its close.</returns>
    /// <remarks>
    /// With <see cref="TraconWorkflowOptions.KeepCheckpointsAfterCompletion"/> off,
    /// a graceful shutdown deleted the checkpoints of the run it stopped, and the
    /// continuation ran every finished step again. The continuation shares the session,
    /// so the cleanup runs when it finishes. A worker that lost its lease must not delete
    /// them either: the worker that took the job over may be reading them. A run its job
    /// cancelled or timed out is never continued and is cleaned up at once.
    /// </remarks>
    private bool IsLeftToItsJob(RunStatus status)
        => status == RunStatus.Canceled &&
           _options.Value.ResumeInterruptedRuns &&
           AmbientJobAttempt.Current is { Reason: JobStopReason.WorkerStopping or JobStopReason.LeaseLost };

    /// <summary>
    /// Reads the labels of the run a resume or an answer continues, for a caller that named none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A read that fails costs the run its inherited labels and nothing else: attribution never fails a run.
    /// </para>
    /// <para>
    /// <strong>A cancelled read does not end the run here either.</strong> It is called with the root span open and the run's
    /// row not yet open, and only the setup block of <see cref="RunGuardedAsync"/> stops the span. A cancellation that left
    /// this method would skip it and leave a span that is never stopped. So a stop is answered with no labels, as a failure
    /// is, and the next awaited call of the run sees the stop and takes the run to the setup block (the reads of the
    /// definition and of the chain do the same). A store that honors the token never opens the row of a run that is stopped,
    /// so the labels of such a run are recorded nowhere.
    /// </para>
    /// </remarks>
    private async ValueTask<IReadOnlyDictionary<string, string>?> ReadSourceLabelsAsync(
        Guid sourceRunId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        try
        {
            var source = await _services.RunStore.GetRunAsync(sourceRunId, cancellationToken).ConfigureAwait(false);

            return WorkflowRunLabels.Inherit(caller: null, source?.Labels);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            _logger.LogWarning(
                exception,
                "The labels of run {SourceRunId} could not be read; workflow run {RunId} continues with no labels.",
                sourceRunId,
                runId);

            return null;
        }
    }

    private async ValueTask<bool> SessionHasOpenRunAsync(WorkflowExecution execution)
    {
        try
        {
            // One query over the three open statuses: this run is at most one of the two rows read, so a second row is another
            // open run of the session.
            var runs = await _services.RunStore
                .QueryRunsAsync(
                    new RunQuery
                    {
                        TenantId = _services.TenantContext.TenantId,
                        SessionId = execution.SessionId,
                        Statuses = SessionOpenStatuses,
                        Take = 2,
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);

            if (runs.Any(run => run.Id != execution.RunId))
            {
                return true;
            }

            return false;
        }
        catch (Exception exception)
        {
            // CancellationToken.None again, so no cancellation of ours.
            _logger.LogWarning(
                exception,
                "Could not check the session of run {RunId} for runs that still need its checkpoints; they are kept.",
                execution.RunId);

            return true;
        }
    }

    private async ValueTask DiscardCheckpointsAsync(WorkflowExecution execution)
    {
        try
        {
            await _checkpointStore
                .DeleteAsync(_services.TenantContext.TenantId, execution.SessionId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // No filter: the delete runs on CancellationToken.None, so no
            // OperationCanceledException here is a cancellation of ours.
            // Cleanup is not functional; its failure does not affect the run.
            _logger.LogWarning(
                exception,
                "Could not delete checkpoints for run {RunId}.",
                execution.RunId);
        }
    }
}
