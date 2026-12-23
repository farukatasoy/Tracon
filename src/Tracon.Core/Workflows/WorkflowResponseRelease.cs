using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Releases an answer that holds a single-answer request although its work is over: its run failed, was cancelled or was
/// removed. The request takes a new answer afterwards. This is the administrator's way out of a request the answer gate
/// keeps closed because it cannot prove the answer never reached the workflow.
/// </summary>
/// <remarks>
/// <para>
/// <strong>What is refused.</strong> A branch answer (it holds no claim); a run that waits for another request, is
/// running or queued, or completed (the answer's work is going on or done); a job of the run or of a run that continues
/// it that is still working; a request no run can take a new answer to (releasing it would reopen nothing). A tool
/// approval is released only when it provably was never used (<see cref="WorkflowAnswerEvidence"/>): releasing one the
/// workflow may have received lets the same tool call be approved, and run, a second time.
/// </para>
/// <para>
/// <strong>Which run is named.</strong> The run the answer was given to, or another workflow run of the same session that
/// holds the same request: a resume publishes it again.
/// </para>
/// <para>
/// <strong>Order.</strong> The audit entry <c>workflow.response.abandoned</c> first, written fail-closed: when it cannot be
/// written, nothing changes. The entry records a release that passed its checks, as every fail-closed entry records what
/// was about to be done: a release that loses the record to another call keeps its entry and answers a conflict. Then the record is abandoned, atomically in the store, so of two releases, or of a release
/// and a repeat that re-drives the answer, only one takes it. Then the inbox rows lose the answered mark, best-effort.
/// Every write after the audit entry uses <see cref="CancellationToken.None"/>.
/// </para>
/// </remarks>
internal sealed class WorkflowResponseRelease(
    IWorkflowResponseStore responses,
    IWorkflowRequestStore? requests,
    IWorkflowCheckpointStore checkpoints,
    IRunStore runs,
    IJobStore jobs,
    WorkflowAnswerAuditTrail audit,
    ITenantContext tenants,
    ILoggerFactory loggers,
    TimeProvider? timeProvider = null)
{
    /// <summary>The audit action of a released answer.</summary>
    public const string AuditAction = "workflow.response.abandoned";

    /// <summary>The longest reason kept with a release, the same bound a cancellation reason has.</summary>
    public const int MaxReasonLength = RunCancellationService.MaxReasonLength;

    /// <summary>The chain state an audit entry names when the answer's run was removed and no run continues it.</summary>
    private const string Removed = "Removed";

    private const string Refused = "Answer cannot be released";

    private readonly ILogger _logger = loggers.CreateLogger("Tracon.WorkflowEndpoints");

    /// <summary>Releases one answer.</summary>
    /// <param name="source">
    /// The run the caller names: the one the answer was given to, or another run of its session that holds the request.
    /// The caller has read it in its own tenant and authorized it.
    /// </param>
    /// <param name="responseRunId">The run of the answer to release.</param>
    /// <param name="reason">Why the answer is released, kept in the audit entry; <see langword="null"/> when not given.</param>
    /// <param name="cancellationToken">The caller's token; used until the audit entry is written.</param>
    /// <returns>The record, abandoned.</returns>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is longer than <see cref="MaxReasonLength"/>.</exception>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.NotFound"/> when the run has no such answer;
    /// <see cref="WorkflowQueueRefusal.Conflict"/> when the answer may not be released (see the type's remarks).
    /// </exception>
    /// <exception cref="TraconException">The audit entry could not be written; nothing changed.</exception>
    public async ValueTask<WorkflowResponseRecord> ReleaseAsync(
        RunRecord source,
        Guid responseRunId,
        string? reason,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (reason is { Length: > MaxReasonLength })
        {
            throw new ArgumentException($"The reason is at most {MaxReasonLength} characters.", nameof(reason));
        }

        var tenantId = tenants.TenantId;
        var record = await responses.GetAsync(responseRunId, cancellationToken).ConfigureAwait(false);

        if (record is null || !await IsAnswerOfAsync(source, record, cancellationToken).ConfigureAwait(false))
        {
            throw new TraconWorkflowQueueException(
                WorkflowQueueRefusal.NotFound,
                $"Run '{source.Id}' has no answer with run id '{responseRunId}'.",
                title: "Answer not found");
        }

        if (record.Status == WorkflowResponseStatus.Abandoned)
        {
            throw Conflict($"The answer of run '{responseRunId}' is already released or was replaced; it holds nothing.");
        }

        if (record.ClaimScope is null)
        {
            throw Conflict(
                $"The answer of run '{responseRunId}' holds no claim: this workflow opens a branch for every answer, so " +
                "the request can be answered again as it is.");
        }

        if (!await SomeRunCanTakeAnAnswerAsync(source, record, tenantId, cancellationToken).ConfigureAwait(false))
        {
            throw Conflict(
                $"No run can take a new answer to request '{record.RequestId}', so releasing this one would not reopen " +
                "it. A run takes an answer when it waits for input, has a checkpoint of its own and its request has " +
                $"not expired; run '{source.Id}' is {source.Status}.");
        }

        var chain = await ReadChainAsync(responseRunId, tenantId, cancellationToken).ConfigureAwait(false);

        await RefuseWhileAJobWorksAsync(responseRunId, chain, tenantId, cancellationToken).ConfigureAwait(false);

        var last = chain.Count > 0 ? chain[^1] : null;

        // The newest continuation stopped, but an older one may still work, or may have finished the work.
        if (last is not null)
        {
            last = await WorkflowContinuationChain
                .FindContinuationAsync(
                    runs,
                    responseRunId,
                    tenantId,
                    static status => status is not (RunStatus.Failed or RunStatus.Canceled),
                    cancellationToken)
                .ConfigureAwait(false) ?? last;
        }

        if (last is not null && last.Status is not (RunStatus.Failed or RunStatus.Canceled))
        {
            throw Conflict(last.Status switch
            {
                RunStatus.Completed =>
                    $"Run '{last.Id}' of this answer completed: the workflow finished its work with the answer.",

                // A queued row whose job was never written cannot be cancelled; the same answer again writes it.
                RunStatus.Queued =>
                    $"Run '{last.Id}' of this answer is still queued. Give the same answer again to queue its job if it " +
                    $"has none, or cancel it with POST /api/runs/{last.Id}/cancel, and release the answer again. A tool " +
                    "approval whose job is missing is not queued again: cancel the waiting run instead.",

                _ => $"Run '{last.Id}' of this answer is {last.Status}: its work is not over. Wait for it, or cancel it " +
                     $"with POST /api/runs/{last.Id}/cancel, and release the answer again.",
            });
        }

        if (await MayBeToolApprovalAsync(record.SourceRunId, record.RequestId, cancellationToken).ConfigureAwait(false) &&
            !await WorkflowAnswerEvidence.ProvesToolApprovalUnusedAsync(runs, jobs, record, tenantId, cancellationToken)
                .ConfigureAwait(false))
        {
            throw Conflict(
                "This answer approved or refused a tool call, and nothing shows that the call did not run: only a queued " +
                "answer whose job ended before any worker took it can be released. Releasing it would let the same call " +
                "be approved, and run, a second time. Cancel the waiting run instead.");
        }

        await AuditAsync(tenantId, source, record, last, reason, cancellationToken).ConfigureAwait(false);

        // From here on never on the caller's token: the entry says the answer was released.
        if (!await responses.AbandonAsync(responseRunId, CancellationToken.None).ConfigureAwait(false))
        {
            throw Conflict(
                $"The answer of run '{responseRunId}' was released or replaced by another call at the same time.");
        }

        await UnmarkAsync(record).ConfigureAwait(false);

        return record with { Status = WorkflowResponseStatus.Abandoned };
    }

    /// <summary>
    /// Reads the run the answer started and the runs that continue it; when its row was removed, the runs that continue it.
    /// </summary>
    private async ValueTask<List<RunRecord>> ReadChainAsync(
        Guid responseRunId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var chain = await WorkflowContinuationChain
            .ReadAsync(runs, responseRunId, tenantId, cancellationToken)
            .ConfigureAwait(false);

        return chain.Count > 0
            ? chain
            : await WorkflowContinuationChain
                .ReadContinuationsAsync(runs, responseRunId, tenantId, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses while a job of the answer's run, or of a run that continues it, is pending, leased or running: that job
    /// owns the work and may still apply the answer.
    /// </summary>
    private async ValueTask RefuseWhileAJobWorksAsync(
        Guid responseRunId,
        List<RunRecord> chain,
        string tenantId,
        CancellationToken cancellationToken)
    {
        foreach (var runId in chain.Select(static run => run.Id).Prepend(responseRunId).Distinct())
        {
            if (await jobs.GetAsync(tenantId, runId, cancellationToken).ConfigureAwait(false)
                is { Status: JobStatus.Pending or JobStatus.Leased or JobStatus.Running })
            {
                throw Conflict(
                    $"A queued job is still working on run '{runId}' of this answer. Wait for it, or cancel the run with " +
                    $"POST /api/runs/{runId}/cancel, and release the answer again.");
            }
        }
    }

    /// <summary>
    /// Whether the record answers a request the named run asks: it was given to that run, or the run is a workflow run of
    /// the same session that holds the same request.
    /// </summary>
    private async ValueTask<bool> IsAnswerOfAsync(RunRecord source, WorkflowResponseRecord record, CancellationToken cancellationToken)
        => record.SourceRunId == source.Id ||
           (source.Kind == RunKind.Workflow &&
            string.Equals(source.SessionId, record.SessionId, StringComparison.Ordinal) &&
            await FindRequestAsync(source.Id, record.RequestId, cancellationToken).ConfigureAwait(false) is not null);

    /// <summary>
    /// Whether the named run, or another run of the session that holds the request, can still take a new answer to it.
    /// </summary>
    private async ValueTask<bool> SomeRunCanTakeAnAnswerAsync(
        RunRecord source,
        WorkflowResponseRecord record,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (await CanTakeAnAnswerAsync(source, record.RequestId, tenantId, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        var waiting = await runs.QueryRunsAsync(
            new RunQuery
            {
                TenantId = tenantId,
                SessionId = record.SessionId,
                Statuses = [RunStatus.AwaitingInput],
                Kind = RunKind.Workflow,
                Take = 200,
            },
            cancellationToken).ConfigureAwait(false);

        foreach (var run in waiting)
        {
            if (await FindRequestAsync(run.Id, record.RequestId, cancellationToken).ConfigureAwait(false) is not null &&
                await CanTakeAnAnswerAsync(run, record.RequestId, tenantId, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a run that holds a request can take an answer to it: it waits for input, it has a checkpoint of its own to
    /// continue from, and its inbox row for the request is not closed.
    /// </summary>
    /// <remarks>
    /// An inbox that cannot be read does not refuse the release, as it does not refuse an answer
    /// (<see cref="IWorkflowRequestStore"/> is a projection).
    /// </remarks>
    private async ValueTask<bool> CanTakeAnAnswerAsync(
        RunRecord run,
        string requestId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (run.Status != RunStatus.AwaitingInput ||
            (await checkpoints.ListByRunAsync(tenantId, run.Id, cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            return false;
        }

        if (requests is null)
        {
            return true;
        }

        try
        {
            var rows = await requests.ListByRunAsync(run.Id, cancellationToken).ConfigureAwait(false);

            return !rows.Any(row => row.Status == WorkflowRequestStatus.Closed &&
                                    string.Equals(row.RequestId, requestId, StringComparison.Ordinal));
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            _logger.LogWarning(exception, "The workflow request inbox could not be read for run {RunId}.", run.Id);

            return true;
        }
    }

    /// <summary>The event that published a request on a run; <see langword="null"/> when the run holds no such request.</summary>
    private async ValueTask<RunEvent?> FindRequestAsync(Guid runId, string requestId, CancellationToken cancellationToken)
    {
        await foreach (var runEvent in runs.ReadEventsAsync(runId, 0, cancellationToken).ConfigureAwait(false))
        {
            if (runEvent.Type == RunEventType.WorkflowRequest &&
                string.Equals(runEvent.Text, requestId, StringComparison.Ordinal))
            {
                return runEvent;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the request waits for a tool approval, as the waiting run recorded it. A request whose event cannot be
    /// found is treated as one: releasing an approval by mistake can run a tool twice.
    /// </summary>
    private async ValueTask<bool> MayBeToolApprovalAsync(Guid sourceRunId, string requestId, CancellationToken cancellationToken)
        => await FindRequestAsync(sourceRunId, requestId, cancellationToken).ConfigureAwait(false) is not { } request ||
           WorkflowToolApprovalFacts.Read(request.Payload).IsToolApproval;

    private async ValueTask AuditAsync(
        string tenantId,
        RunRecord source,
        WorkflowResponseRecord record,
        RunRecord? last,
        string? reason,
        CancellationToken cancellationToken)
        => await AuditRecorder.WriteOrThrowAsync(
            audit.Log,
            audit.Actors.Resolve(),
            _logger,
            audit.Metrics,
            tenantId,
            action: AuditAction,
            entity: $"workflow:{source.WorkflowName}",
            before: null,
            after: AuditPayload.Write(writer =>
            {
                writer.WriteString("sourceRunId", record.SourceRunId);

                if (source.Id != record.SourceRunId)
                {
                    writer.WriteString("viaRunId", source.Id);
                }

                writer.WriteString("requestId", record.RequestId);
                writer.WriteString("responseRunId", record.ResponseRunId);
                writer.WriteString("answerStatus", record.Status.ToString());
                writer.WriteString("chainState", last?.Status.ToString() ?? Removed);

                if (last is not null)
                {
                    writer.WriteString("lastRunId", last.Id);
                }

                if (reason is not null)
                {
                    writer.WriteString("reason", reason);
                }
            }),
            refusal: $"The answer to request '{record.RequestId}' of run '{source.Id}' was not released",
            timeProvider: timeProvider,
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Takes the released answer's mark off the inbox rows, so the request is listed as waiting for an answer again.
    /// Best-effort, like the mark itself: a row that keeps it can still be answered.
    /// </summary>
    private async ValueTask UnmarkAsync(WorkflowResponseRecord record)
    {
        if (requests is null)
        {
            return;
        }

        try
        {
            await requests.MarkUnansweredAsync(record.SessionId, record.RequestId, record.ResponseRunId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(
                exception,
                "The answer to request {RequestId} (run {RunId}) was released, but its mark in the workflow request inbox " +
                "could not be removed; the request stays listed as answered and can still be answered.",
                record.RequestId,
                record.ResponseRunId);
        }
    }

    private static TraconWorkflowQueueException Conflict(string detail)
        => new(WorkflowQueueRefusal.Conflict, detail, title: Refused);
}
