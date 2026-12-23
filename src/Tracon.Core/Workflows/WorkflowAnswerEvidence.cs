namespace Tracon;

/// <summary>
/// The one rule that says a tool approval was never used. The answer gate asks it before it starts the approval again, and
/// the release of an answer before it lets the call be approved a second time.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The proof is a record that is there, never one that is missing:</strong> the job of the queued answer, which
/// carries the run's id, has ended and no worker ever leased it. A worker runs only a job its lease returned, and that
/// lease writes the job's attempt and start time in the same write.
/// </para>
/// <para>
/// <strong>One read, and it stays true.</strong> A job that ended is never leased again, so the proof does not depend on
/// what else is read before or after it. A job that waits proves nothing, although nobody has taken it yet: a worker can
/// take it right after the read.
/// </para>
/// <para>
/// A run's history cannot carry the proof: recording is best-effort, so a run that made the call can hold no event at all,
/// and whoever closes it from outside then writes the first one.
/// </para>
/// <para>
/// <strong>Everything else leaves the request locked.</strong> A streamed answer has no job. A job that was removed
/// (retention, a data subject erasure) or never written leaves nothing to read. <see cref="JobRecord.Attempt"/> alone does
/// not say that a job was never leased: a stopping host gives the attempt back
/// (<see cref="IJobStore.ReleaseInterruptedAsync"/>), and the start time stays.
/// </para>
/// </remarks>
internal static class WorkflowAnswerEvidence
{
    /// <summary>
    /// Whether a tool approval is proven never to have been used: its record is still
    /// <see cref="WorkflowResponseStatus.Accepted"/>, the run of the answer is there, no run continues it, and its job
    /// is there, has ended and was never leased.
    /// </summary>
    /// <param name="runs">The run store.</param>
    /// <param name="jobs">The job store.</param>
    /// <param name="answer">The record of the answer.</param>
    /// <param name="tenantId">The tenant of the answer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> only when what is stored proves it.</returns>
    public static async ValueTask<bool> ProvesToolApprovalUnusedAsync(
        IRunStore runs,
        IJobStore jobs,
        WorkflowResponseRecord answer,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (answer.Status != WorkflowResponseStatus.Accepted)
        {
            return false;
        }

        var chain = await WorkflowContinuationChain
            .ReadAsync(runs, answer.ResponseRunId, tenantId, cancellationToken)
            .ConfigureAwait(false);

        return chain.Count == 1 &&
               await jobs.GetAsync(tenantId, answer.ResponseRunId, cancellationToken).ConfigureAwait(false) is
               {
                   Status: JobStatus.Cancelled or JobStatus.Failed or JobStatus.Completed,
                   Attempt: 0,
                   StartedAt: null,
               };
    }
}
