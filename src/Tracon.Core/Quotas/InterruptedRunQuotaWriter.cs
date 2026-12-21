using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Writes to the quota counter the share of a run that someone other than its own process closed: the recovery that
/// continues a workflow and the reconciliation that claims a run.
/// </summary>
/// <remarks>
/// <para>
/// A root writes its share (one run and what it measured beyond tokens) when it ends (<c>WorkflowRunner.CompleteAsync</c>,
/// <c>RunRecordingAgent</c>). A process that stopped never got there, and a closer wrote the row and nothing else, so what the run
/// had spent was in no counter. The tokens of a workflow's agent steps were written by those steps; what is left is the run and
/// the money it measured beyond tokens. A workflow's function nodes wrote that to the run's items as they reported it, an agent's
/// tools to the record of each call.
/// </para>
/// <para>
/// The share is written AFTER the row is closed, once. A closer that stops between the two loses the share and never writes it
/// twice: the counter is approximate by contract, and counting a run twice is the worse error. The process that was only silent
/// and ends its run later asks the row first (<c>WorkflowRunner</c>, <c>RunCompletionNotifier</c>) and does not write the run
/// again.
/// </para>
/// <para>
/// A root that ran writes its run and what it measured. A child agent run that ran writes what its tools reported, under its root's
/// counter and with no run: its tool rows are written the moment a call that reported an amount ends, so they outlive the process.
/// A step of a workflow (a child of the workflow kind) writes nothing here. A row that wrote no event never started. The tokens of
/// an agent run are not on its row (they were in the process that is gone), so they stay out of the counter; a workflow root had
/// none of its own to lose.
/// </para>
/// </remarks>
/// <param name="runStore">The run store.</param>
/// <param name="quota">The recorder; <see langword="null"/> when none is registered.</param>
/// <param name="currency">The currency the items add up in (<c>Tracon:Pricing:Currency</c>).</param>
/// <param name="clock">The clock.</param>
/// <param name="logger">The logger, or <see langword="null"/>.</param>
internal sealed class InterruptedRunQuotaWriter(
    IRunStore runStore,
    IQuotaRecorder? quota,
    string? currency,
    TimeProvider clock,
    ILogger? logger)
{
    /// <summary>Writes the share of a closed root run or child agent run, if it is one that ran and the counter is on.</summary>
    /// <param name="row">The closed row as the closer knows it.</param>
    /// <param name="ran">
    /// Whether the run wrote any event before it was closed, when the closer knows. <see langword="null"/> when it does not: the
    /// claim of the reconciliation writes the closing event itself, so a run that wrote none of its own has that one only
    /// (sequence 0), and the run's last event says.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the share is written or there was none to write.</returns>
    /// <remarks>Never throws except for cancellation: the row is closed and a counter that cannot be written does not undo that.</remarks>
    public async ValueTask RecordAsync(RunRecord row, bool? ran, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (quota is null || ran == false || row.TenantId is not { } tenant || row.ParentRunId is not null && row.Kind != RunKind.Agent)
        {
            return;
        }

        // 🚨 The tenant of the row, opened in this method's own body: the reconciliation scans every tenant and has none of
        // its own, and the reads below (the row, its items) answer for the ambient tenant.
        using var scope = AmbientTenantScope.Begin(tenant);

        try
        {
            if (ran is null && await runStore.GetLastEventSequenceAsync(row.Id, cancellationToken).ConfigureAwait(false) is not > 0)
            {
                return;
            }

            if (row.ParentRunId is not null)
            {
                await RecordChildAsync(row, tenant, cancellationToken).ConfigureAwait(false);

                return;
            }

            // A claim of a SQL store does not return the user: the row is read again, once, for it.
            if (row.UserId is null)
            {
                row = await runStore.GetRunAsync(row.Id, cancellationToken).ConfigureAwait(false) ?? row;
            }

            // A run's non-token spend is on its items (a function node, a step, a media service) and on its tool calls; every
            // kind of run can hold both, since a tool of an agent run may call a media service.
            var snapshot = await NonTokenCostAccumulator.SnapshotFromRecordsAsync(runStore, row.Id, currency, cancellationToken)
                .ConfigureAwait(false);

            _ = await TreeQuota.RecordClosedRootAsync(
                quota,
                tenant,
                row,
                RunSpend.Total((RunCost?)null, snapshot),
                clock.GetUtcNow(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            logger?.LogWarning(
                exception,
                "The quota share of interrupted run {RunId} could not be written; the counter stays below what the run spent.",
                row.Id);
        }
    }

    /// <summary>Writes what a closed child agent run's tools reported to its root's counter.</summary>
    /// <remarks>Reads under the ambient tenant its caller opened; it opens none of its own.</remarks>
    private async ValueTask RecordChildAsync(RunRecord row, string tenant, CancellationToken cancellationToken)
    {
        // The counter is the root's: its name and its user, which the child's row does not carry.
        // If the root row was already deleted, attribute the spend to the child row itself so it is not dropped.
        var root = row.RootRunId is { } rootId
            ? await runStore.GetRunAsync(rootId, cancellationToken).ConfigureAwait(false)
            : null;

        if (root is null && logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "The root of interrupted run {RunId} is gone; attributing its tool spend to the child run.",
                row.Id);
        }

        var target = root ?? row;

        // The child's own items and tool rows: the root's share reads the root's, and the two do not overlap.
        var snapshot = await NonTokenCostAccumulator.SnapshotFromRecordsAsync(runStore, row.Id, currency, cancellationToken)
            .ConfigureAwait(false);

        _ = await TreeQuota.RecordClosedChildAsync(
            quota,
            tenant,
            target,
            row.Id,
            RunSpend.Total((RunCost?)null, snapshot),
            clock.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);
    }
}
