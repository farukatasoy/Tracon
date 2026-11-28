namespace Tracon;

/// <summary>
/// Finds the open workflow run of an execution session: the run that is queued, running or waiting for a person.
/// </summary>
/// <remarks>
/// <para>
/// A run is open while it is <see cref="RunStatus.Queued"/>, <see cref="RunStatus.Running"/> or
/// <see cref="RunStatus.AwaitingInput"/>. The three are read together here so that the list of open statuses exists
/// once: <see cref="WorkflowRunQueue"/> asks it for <see cref="WorkflowEnqueueRunRequest.RejectIfSessionActive"/>.
/// </para>
/// <para>
/// The read is a snapshot. A run that opens a moment after it, or one the engine has not written yet, is not seen: the
/// check built on it is soft (<see cref="TraconWorkflowSessionBusyException"/>).
/// </para>
/// </remarks>
internal static class WorkflowSessionActivity
{
    /// <summary>The statuses of a run that still owns its session, the most active first.</summary>
    private static readonly RunStatus[] OpenStatuses = [RunStatus.Running, RunStatus.Queued, RunStatus.AwaitingInput];

    /// <summary>Finds an open workflow run of the session.</summary>
    /// <param name="runs">The run store.</param>
    /// <param name="tenantId">The tenant the session belongs to; another tenant's session with the same name is not seen.</param>
    /// <param name="sessionId">The execution session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>An open run of the session; <see langword="null"/> when none is open.</returns>
    public static async ValueTask<RunRecord?> FindOpenRunAsync(
        IRunStore runs,
        string tenantId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runs);

        foreach (var status in OpenStatuses)
        {
            var open = await runs
                .QueryRunsAsync(
                    new RunQuery
                    {
                        TenantId = tenantId,
                        SessionId = sessionId,
                        Kind = RunKind.Workflow,
                        Status = status,
                        Take = 1,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (open.Count > 0)
            {
                return open[0];
            }
        }

        return null;
    }
}
