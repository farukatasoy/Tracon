namespace Tracon;

/// <summary>
/// Finds the open workflow run of an execution session: the run that is queued, running or waiting for a person.
/// </summary>
/// <remarks>
/// <para>
/// A run is open while it is <see cref="RunStatus.Queued"/>, <see cref="RunStatus.Running"/> or
/// <see cref="RunStatus.AwaitingInput"/>. The three are read together here so that the list of open statuses exists
/// once: <see cref="WorkflowRunQueue"/> asks it for <see cref="WorkflowEnqueueRunRequest.RejectIfSessionActive"/>. They
/// are asked in the order of a run's life (queued, running, waiting), so a run that is promoted while the three reads go
/// on is found by the read that comes after its old status, not missed between two of them.
/// </para>
/// <para>
/// <strong>A run that waits is open only while a request is unanswered.</strong> The engine leaves an answered run
/// <see cref="RunStatus.AwaitingInput"/> for ever (history is append-only); the work continues on the answer's own run.
/// A waiting run whose requests are all answered holds nothing, and counting it would lock the session until the request's
/// time limit, which can be a year. A run whose request rows are not written (the inbox is not registered, or the row
/// could not be written) counts as waiting.
/// </para>
/// <para>
/// The read is a snapshot. A run that opens a moment after it, or one the engine has not written yet, is not seen: the
/// check built on it is soft (<see cref="TraconWorkflowSessionBusyException"/>).
/// </para>
/// </remarks>
internal static class WorkflowSessionActivity
{
    /// <summary>The statuses of a run that still owns its session, in the order of a run's life.</summary>
    private static readonly RunStatus[] OpenStatuses = [RunStatus.Queued, RunStatus.Running, RunStatus.AwaitingInput];

    /// <summary>The runs of one status read at a time; a session rarely holds more than a handful.</summary>
    private const int PageSize = 20;

    /// <summary>Finds an open workflow run of the session.</summary>
    /// <param name="runs">The run store.</param>
    /// <param name="requests">The inbox of requests, to tell a run that still waits from one whose requests are answered; <see langword="null"/> counts every waiting run as open.</param>
    /// <param name="tenantId">The tenant the session belongs to; another tenant's session with the same name is not seen.</param>
    /// <param name="sessionId">The execution session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>An open run of the session; <see langword="null"/> when none is open.</returns>
    public static async ValueTask<RunRecord?> FindOpenRunAsync(
        IRunStore runs,
        IWorkflowRequestStore? requests,
        string tenantId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runs);

        foreach (var status in OpenStatuses)
        {
            for (var skip = 0; ; skip += PageSize)
            {
                var page = await runs
                    .QueryRunsAsync(
                        new RunQuery
                        {
                            TenantId = tenantId,
                            SessionId = sessionId,
                            Kind = RunKind.Workflow,
                            Status = status,
                            Skip = skip,
                            Take = PageSize,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                foreach (var run in page)
                {
                    if (status != RunStatus.AwaitingInput ||
                        !await IsAnsweredAsync(requests, run.Id, cancellationToken).ConfigureAwait(false))
                    {
                        return run;
                    }
                }

                if (page.Count < PageSize)
                {
                    break;
                }
            }
        }

        return null;
    }

    /// <summary>Whether a waiting run has requests and every one of them is answered.</summary>
    private static async ValueTask<bool> IsAnsweredAsync(IWorkflowRequestStore? requests, Guid runId, CancellationToken cancellationToken)
    {
        if (requests is null)
        {
            return false;
        }

        var rows = await requests.ListByRunAsync(runId, cancellationToken).ConfigureAwait(false);

        return rows.Count > 0 && rows.All(static row => row.AnsweredAt is not null);
    }
}
