using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Tracon;

// Records the run's pending requests, webhooks and quota usage, and checks
// whether another closer has already closed the run.
internal sealed partial class WorkflowRunner
{
    /// <summary>
    /// The payload of the closing event of a run that waits on requests: one entry per request, its id and its port, and
    /// never its prompt, the same limit the request webhook keeps.
    /// </summary>
    /// <returns>The JSON array, or <see langword="null"/> when the run waits on none (or they could not be read).</returns>
    internal static string? AwaitingPayload(IReadOnlyList<(WorkflowPendingRequest Request, long Sequence)> awaiting)
    {
        if (awaiting.Count == 0)
        {
            return null;
        }

        var items = new List<PendingWorkflowRequestEventItem>(awaiting.Count);

        foreach (var (request, _) in awaiting)
        {
            items.Add(new PendingWorkflowRequestEventItem { RequestId = request.RequestId, PortId = request.PortId });
        }

        return JsonSerializer.Serialize(
            (IReadOnlyList<PendingWorkflowRequestEventItem>)items,
            TraconCoreJsonContext.Default.IReadOnlyListPendingWorkflowRequestEventItem);
    }

    /// <summary>
    /// Reads the requests a run that just closed as <see cref="RunStatus.AwaitingInput"/> waits
    /// on. A failure is logged and answered with none: the run is already closed, and neither the
    /// inbox rows nor the webhooks may break it.
    /// </summary>
    private async ValueTask<IReadOnlyList<(WorkflowPendingRequest Request, long Sequence)>> ReadAwaitingRequestsAsync(
        WorkflowExecution execution)
    {
        try
        {
            return await _reader.ReadRequestEventsAsync(execution.RunId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(
                exception,
                "The requests workflow run {RunId} waits on could not be read; it writes no inbox row and publishes no request webhook.",
                execution.RunId);

            return [];
        }
    }

    /// <summary>
    /// Writes the inbox rows of the requests a run waits on, with the time each expires.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one write point: the run has just closed as <see cref="RunStatus.AwaitingInput"/>, and
    /// every request it published is in its event stream. The time counts from the request's own
    /// event, so a continuation that republishes a request starts the count again.
    /// </para>
    /// <para>
    /// A row that cannot be written does not fail the run - the same rule as every other
    /// observation of a run. The request is still listed by <c>GET /api/workflows/runs/{runId}/requests</c>
    /// and can still be answered; it is missing from the tenant-wide list and it never expires, so
    /// retention keeps the rows of its run. That is logged as a warning.
    /// </para>
    /// </remarks>
    private async ValueTask RecordRequestsAsync(
        WorkflowExecution execution,
        AgentRunScope scope,
        IReadOnlyList<(WorkflowPendingRequest Request, long Sequence)> awaiting,
        TimeSpan? requestTimeout)
    {
        if (_requests is null || awaiting.Count == 0)
        {
            return;
        }

        var tenantId = scope.TenantId ?? _services.TenantContext.TenantId;

        try
        {
            var rows = new List<WorkflowRequestRecord>(awaiting.Count);

            foreach (var (request, sequence) in awaiting)
            {
                rows.Add(new WorkflowRequestRecord
                {
                    RunId = execution.RunId,
                    RequestId = request.RequestId,
                    SessionId = execution.SessionId,
                    WorkflowName = execution.WorkflowName,
                    PortId = request.PortId,
                    EventSequence = sequence,
                    RequestedAt = request.RequestedAt,
                    ExpiresAt = requestTimeout is { } timeout ? request.RequestedAt + timeout : null,
                    Status = WorkflowRequestStatus.Open,
                    TenantId = tenantId,
                });
            }

            await _requests.AddAsync(rows, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(
                exception,
                "The inbox rows of workflow run {RunId} could not be written. Its requests can still be answered from the run, but they are missing from GET /api/workflows/requests and never expire.",
                execution.RunId);
        }
    }

    /// <summary>
    /// What a run that closes waiting on requests writes before any sink hears its end: the inbox rows, then one
    /// <c>workflow.request.pending</c> webhook per request.
    /// </summary>
    private async ValueTask RecordAndAnnounceRequestsAsync(
        WorkflowExecution execution,
        AgentRunScope scope,
        RunEventWriter writer,
        IReadOnlyList<(WorkflowPendingRequest Request, long Sequence)> awaiting,
        TimeSpan? requestTimeout)
    {
        await RecordRequestsAsync(execution, scope, awaiting, requestTimeout).ConfigureAwait(false);

        // A run another party closed first is not waiting any more: its end is theirs to announce.
        if (!writer.ClosingRefused)
        {
            await PublishRequestWebhooksAsync(execution, scope, awaiting).ConfigureAwait(false);
        }
    }

    /// <summary>Publishes one <c>workflow.request.pending</c> per request a run that just closed waits on.</summary>
    /// <remarks>
    /// <para>
    /// Called while the run closes, after the run row and its inbox rows are written and before any sink hears the end:
    /// a sink can answer a request at once, and the notice of the request must already be queued then. What that orders is
    /// the delivery record; the HTTP delivery is a job of its own and is not ordered against anything.
    /// </para>
    /// <para>
    /// The event carries the ids only, never the prompt: the payload is a summary that is also stored with the delivery;
    /// a receiver reads the request from <c>GET /api/workflows/runs/{id}/requests</c>. A failure here is logged and never
    /// fails the run (observability must not break functionality).
    /// </para>
    /// </remarks>
    private async ValueTask PublishRequestWebhooksAsync(
        WorkflowExecution execution,
        AgentRunScope scope,
        IReadOnlyList<(WorkflowPendingRequest Request, long Sequence)> awaiting)
    {
        if (_services.WebhookPublisher is null)
        {
            return;
        }

        var tenantId = scope.TenantId ?? _services.TenantContext.TenantId;

        try
        {
            foreach (var (request, _) in awaiting)
            {
                await _services.WebhookPublisher.PublishAsync(
                    tenantId,
                    WebhookEvents.WorkflowRequestPending,
                    new WebhookEventPayload
                    {
                        OccurredAt = _services.TimeProvider.GetUtcNow(),
                        Approval = new WebhookApprovalSummary
                        {
                            RequestId = request.RequestId,
                            RunId = execution.RunId.ToString(),
                            WorkflowName = execution.WorkflowName,
                        },
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(exception, "The webhooks of workflow run {RunId} could not be published.", execution.RunId);
        }
    }

    /// <summary>
    /// Publishes the workflow root's <c>run.completed</c> or <c>run.failed</c> webhook; a run that waits or was
    /// cancelled publishes none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The agent steps are child runs and publish nothing (only a root does). The run summary carries the tree's tokens
    /// and cost: the workflow row has none of its own. It is published after the run has closed and its share of the
    /// quota is written. A failure here is logged and never fails the run.
    /// </para>
    /// </remarks>
    // Before this a workflow produced no run.* event at all, and the
    // documented workflow.request.pending was never sent.
    private async ValueTask PublishRunWebhookAsync(
        WorkflowExecution execution,
        AgentRunScope scope,
        RunStatus status,
        RunError? error,
        long startedAt,
        RunNonTokenCost? nonTokenCost)
    {
        if (_services.WebhookPublisher is null || WorkflowRunWebhooks.EventFor(status) is not { } eventType)
        {
            return;
        }

        var tenantId = scope.TenantId ?? _services.TenantContext.TenantId;

        try
        {
            var record = await _services.RunStore.GetRunAsync(execution.RunId, CancellationToken.None).ConfigureAwait(false);

            await _services.WebhookPublisher.PublishAsync(
                tenantId,
                eventType,
                WorkflowRunWebhooks.RunPayload(
                    _services.TimeProvider.GetUtcNow(),
                    execution.RunId,
                    execution.SessionId,
                    execution.WorkflowName,
                    status,
                    _services.TimeProvider.GetElapsedTime(startedAt),
                    record,
                    nonTokenCost,
                    error?.Message),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(exception, "The webhooks of workflow run {RunId} could not be published.", execution.RunId);
        }
    }

    /// <summary>Writes the workflow root's own consumption to the quota counters: one run, and what its function nodes reported beyond tokens.</summary>
    /// <remarks>
    /// <para>
    /// The workflow counts as a SINGLE "run" — not per step (the same "root vs. step"
    /// design decision as <see cref="RunRecordingAgent"/>'s root <c>Runs = 1</c>).
    /// </para>
    /// <para>
    /// It writes ONLY its own share. A workflow row has no <c>usage</c>/<c>cost</c>
    /// of its own (see the note on <see cref="CompleteAsync"/>); the agent runs beneath it
    /// are child runs and each writes its own tokens and cost under this workflow's name
    /// when it ends. This used to read the whole tree from the store after the row closed,
    /// and a step's background task that ended later was never in it.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Whether another closer closed this run's row after its process stopped, and so wrote the run's share to the quota counter
    /// (<c>InterruptedRunQuotaWriter</c>).
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the row is failed with the type the recovery or the reconciliation closes with;
    /// <see langword="false"/> when it is not, when no counter is written, or when the store cannot answer: the share is then
    /// written, as it always was.
    /// </returns>
    private async ValueTask<bool> ClosedByACloserAsync(WorkflowExecution execution, AgentRunScope scope)
    {
        if (scope.Budget?.Account is not { Quota: not null })
        {
            return false;
        }

        try
        {
            var record = await _services.RunStore.GetRunAsync(execution.RunId, CancellationToken.None).ConfigureAwait(false);

            return record is { Status: RunStatus.Failed, Error.Type: WorkflowRecovery.InterruptedErrorType or TraconErrorTypes.Orphaned };
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(exception, "Could not read workflow run {RunId} before closing it; its quota share is written as usual.", execution.RunId);

            return false;
        }
    }

    private async ValueTask RecordQuotaAsync(
        WorkflowExecution execution,
        AgentRunScope scope,
        RunNonTokenCost? nonTokenCost,
        CancellationToken cancellationToken)
    {
        if (scope.Budget?.Account is not { Quota: not null } account)
        {
            return;
        }

        // Only this root's own share is written here; its steps wrote theirs (this keeps
        // the workflow one run). The quota.threshold webhook names the run that crossed
        // the threshold and its user, as it does for an agent run. The token cost is the steps';
        // RunSpend adds nothing across currencies, so the root's amount is the one it reported.
        // The root writes no threshold notice into its own stream, so it claims a threshold only when a
        // webhook subscriber will hear it; otherwise the next run of the same counter announces it.
        _ = await TreeQuota.RecordAsync(
            account,
            execution.RunId,
            runs: 1,
            tokens: 0,
            amount: RunSpend.Total((RunCost?)null, nonTokenCost),
            _services.TimeProvider.GetUtcNow(),
            hasOpenStream: false,
            cancellationToken).ConfigureAwait(false);
    }
}
