namespace Tracon;

/// <summary>The store for pending approval requests.</summary>
/// <remarks>
/// <see cref="ListPendingAsync"/>, <see cref="GetAsync"/> and <see cref="DecideAsync"/>
/// are limited to the tenant of the caller (<c>ITenantContext</c>): the operator of one
/// tenant can neither see nor decide the approvals of another tenant.
/// <see cref="ExpireAsync"/> is a maintenance operation and scans every tenant — the
/// same rationale as <c>IRunStore.ClaimOrphanedRunsAsync</c>.
/// </remarks>
public interface IPendingApprovalStore
{
    /// <summary>Creates a new pending approval request.</summary>
    /// <param name="approval">
    /// The request to save. <see cref="PendingApproval.Status"/> must be <see
    /// cref="ApprovalStatus.Pending"/>.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ArgumentException">
    /// <see cref="PendingApproval.RequestId"/> is longer than the store holds (SQL Server: 400 UTF-16 code units). The
    /// id is handed back to Microsoft Agent Framework with the decision, so a store refuses it instead of shortening it.
    /// </exception>
    ValueTask CreateAsync(PendingApproval approval, CancellationToken cancellationToken = default);

    /// <summary>Lists the pending requests of the caller's tenant, ordered from oldest to newest.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    ValueTask<IReadOnlyList<PendingApproval>> ListPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns a single pending approval request.</summary>
    /// <param name="id">The request id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The request, or <see langword="null"/> when it is not found in the caller's tenant.</returns>
    ValueTask<PendingApproval?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Writes a decision on a pending request.</summary>
    /// <param name="id">The request id.</param>
    /// <param name="approved">Whether the request is approved.</param>
    /// <param name="decidedBy">The actor that made the decision.</param>
    /// <param name="decidedAt">The time of the decision.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the decision is written; <see langword="false"/> when
    /// the request is not found in the caller's tenant or is no longer in the
    /// <see cref="ApprovalStatus.Pending"/> state (a second decision is rejected silently).
    /// </returns>
    ValueTask<bool> DecideAsync(
        Guid id,
        bool approved,
        string decidedBy,
        DateTimeOffset decidedAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes the pending requests of one run without a decision, because the run no longer waits for them: it was cancelled.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="closedAt">When the requests are closed (UTC).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many requests were closed.</returns>
    /// <remarks>
    /// <para>
    /// The requests of the caller's tenant only. A request closed this way reads <see cref="ApprovalStatus.Expired"/>: it
    /// ended without a decision, and a later decision on it is refused like a decision on any other request that is no longer
    /// <see cref="ApprovalStatus.Pending"/>. One that somebody decided first is not touched: of a decision and this call,
    /// exactly one changes a request, so the store, and not the caller, decides which of them won.
    /// </para>
    /// <para>
    /// The default closes nothing. A store written before this member leaves the requests pending until they expire; the
    /// resume of a decision made in that gap refuses a run that was cancelled.
    /// </para>
    /// </remarks>
    ValueTask<int> CloseByRunAsync(Guid runId, DateTimeOffset closedAt, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>Lists the requests of one run in any status, from oldest to newest.</summary>
    /// <param name="runId">The run that produced the requests.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The requests of the caller's tenant; empty when the run has none.</returns>
    /// <remarks>
    /// <see cref="ListPendingAsync"/> shows only what still waits. A cancellation needs the rest too: a request that was
    /// decided has put a run on the queue to carry the decision out, and that run is what the cancellation has to stop.
    /// The default returns nothing, so a store written before this member cancels a run as one that waits on no decision.
    /// </remarks>
    ValueTask<IReadOnlyList<PendingApproval>> ListByRunAsync(Guid runId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<PendingApproval>>([]);

    /// <summary>
    /// Closes the requests that expired before <paramref name="olderThan"/> and are still
    /// in the <see cref="ApprovalStatus.Pending"/> state, marking them
    /// <see cref="ApprovalStatus.Expired"/>.
    /// </summary>
    /// <param name="olderThan">Requests that expired before this time are closed (UTC).</param>
    /// <param name="max">The upper number of requests closed in this round.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The records of the closed requests.</returns>
    /// <remarks>
    /// <c>[TenantAgnostic]</c>: this is maintenance work and scans the expired requests
    /// of every tenant; filtering by the ambient tenant would leave the requests of the
    /// other tenants <see cref="ApprovalStatus.Pending"/> forever.
    /// </remarks>
    ValueTask<IReadOnlyList<PendingApproval>> ExpireAsync(
        DateTimeOffset olderThan,
        int max,
        CancellationToken cancellationToken = default);
}
