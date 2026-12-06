namespace Tracon;

/// <summary>
/// Reads the anchor of a workflow's session: the root workflow runs of one tenant that carry the session id.
/// </summary>
/// <remarks>
/// A workflow's session id never gets a <c>sessions</c> record. What a step keeps under it (conversation memory, the session
/// workspace) belongs to the root workflow runs that carry the id, the same rule that lets a workflow run own its session's
/// attachments. Session delete, the session ownership gates and the workflow session retention target read the anchor here.
/// </remarks>
internal static class WorkflowSessionRuns
{
    /// <summary>The page size of the read; every page is read, so no run is missed.</summary>
    private const int PageSize = 200;

    /// <summary>
    /// The statuses of a run that is still going. Read from the status, never from <c>completed_at</c>: a run waiting
    /// for input already has a completion time.
    /// </summary>
    internal static bool IsLive(RunStatus status)
        => status is RunStatus.Running or RunStatus.Queued or RunStatus.AwaitingInput or RunStatus.AwaitingApproval;

    /// <summary>Reads every root workflow run of the tenant that carries the session id.</summary>
    /// <param name="runs">The run store.</param>
    /// <param name="tenantId">The tenant, or <see langword="null"/> for the ambient one.</param>
    /// <param name="sessionId">The session id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The runs; empty when no workflow carries the id.</returns>
    internal static async ValueTask<IReadOnlyList<RunRecord>> ReadAsync(
        IRunStore runs,
        string? tenantId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var found = new List<RunRecord>();

        for (var skip = 0; ; skip += PageSize)
        {
            var page = await runs
                .QueryRunsAsync(
                    new RunQuery
                    {
                        TenantId = tenantId,
                        SessionId = sessionId,
                        Kind = RunKind.Workflow,
                        OnlyRootRuns = true,
                        Skip = skip,
                        Take = PageSize,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            found.AddRange(page);

            if (page.Count < PageSize)
            {
                return found;
            }
        }
    }
}
