using Microsoft.Extensions.Logging;

namespace Tracon;

// WorkflowResponseGate: claim resolution, state inspection, and run opening.
internal sealed partial class WorkflowResponseGate
{
    /// <summary>Claims the request for one answer: audits, opens the run and records it, or finds the answer that holds it.</summary>
    /// <param name="answer">The answer and the run it answers.</param>
    /// <param name="cancellationToken">The caller's token; used only until the run row is opened.</param>
    /// <returns>What the answer does.</returns>
    /// <exception cref="TraconException">The audit entry could not be written; nothing was opened or recorded.</exception>
    private async ValueTask<Decision> ClaimAsync(Answer answer, CancellationToken cancellationToken)
    {
        var actor = audit.Actors.Resolve();

        // The claim is the record of which answer a request took, and it does not depend on the mode the version of the
        // answering run names. A request is published again under the same session and request id when a run is resumed,
        // and a resume or an answer can name a version whose mode is Branch: if that version were allowed to ignore the
        // claim, naming it would turn a request that was answered into an open one. A Branch run never writes a claim, so
        // this read finds one only where a single-answer version wrote it.
        var mode = answer.Mode;

        if (mode == WorkflowResponseMode.Branch
            && answer.Source.SessionId is { } sessionOfClaim
            && await _responses.FindClaimAsync(sessionOfClaim, answer.RequestId, cancellationToken).ConfigureAwait(false) is not null)
        {
            mode = WorkflowResponseMode.SingleAnswer;
        }

        if (mode == WorkflowResponseMode.Branch)
        {
            // A run id the caller chose may already be named by a record: a repeat of this answer, or another answer under
            // the same id. The record owns the id. Read first, so a repeat writes no audit entry and opens nothing; a made id
            // is new, and has no record to read.
            if (answer.NewRunIdChosen && await ReadRecordAsync(answer.NewRunId, cancellationToken).ConfigureAwait(false) is { } held)
            {
                return await FollowOrRefuseAsync(held, answer, cancellationToken).ConfigureAwait(false);
            }

            // Every answer opens its own run. The record claims nothing.
            await RefuseClosedRequestAsync(answer, cancellationToken).ConfigureAwait(false);
            await checks.CheckAnswerCheckpointAsync(answer.Source, answer.CheckpointId, cancellationToken).ConfigureAwait(false);
            await AuditAsync(answer, answer.NewRunId, redrive: false, actor, cancellationToken).ConfigureAwait(false);
            await OpenRunAsync(answer, answer.NewRunId, answer.NewRunIdChosen).ConfigureAwait(false);

            var (_, collided) = await TryRecordAsync(
                    answer,
                    answer.NewRunId,
                    () => _responses.AddAsync(Record(answer, answer.NewRunId, claimScope: null, actor, Now()), CancellationToken.None).AsTask())
                .ConfigureAwait(false);

            // Two answers under one chosen id met: the one whose record was written owns the run, and this one follows it
            // when it is the same answer or is refused when it is not. Neither closes the row they share.
            if (collided is not null)
            {
                return await FollowOrRefuseAsync(collided, answer, CancellationToken.None).ConfigureAwait(false);
            }

            await MarkAnsweredAsync(answer, answer.NewRunId).ConfigureAwait(false);

            return Start(answer.NewRunId, redrive: false);
        }

        var scope = answer.Source.SessionId!;

        for (var attempt = 1; attempt <= DecisionAttempts; attempt++)
        {
            var existing = await _responses.FindClaimAsync(scope, answer.RequestId, cancellationToken).ConfigureAwait(false);

            if (existing is null)
            {
                await RefuseClosedRequestAsync(answer, cancellationToken).ConfigureAwait(false);
                await checks.CheckAnswerCheckpointAsync(answer.Source, answer.CheckpointId, cancellationToken).ConfigureAwait(false);
                await AuditAsync(answer, answer.NewRunId, redrive: false, actor, cancellationToken).ConfigureAwait(false);
                await OpenRunAsync(answer, answer.NewRunId, answer.NewRunIdChosen).ConfigureAwait(false);

                var (claim, collided) = await TryRecordAsync(
                        answer,
                        answer.NewRunId,
                        () => _responses.AddAsync(Record(answer, answer.NewRunId, scope, actor, Now()), CancellationToken.None).AsTask())
                    .ConfigureAwait(false);

                if (collided is not null)
                {
                    // The chosen id is named by another record. The same request's claim is the race this loop already
                    // handles; any other record (another request, another run) owns the id, and its run is not closed.
                    if (!IsSameRequest(collided, answer))
                    {
                        return new Decision(Outcome.IdInUse, answer.NewRunId, Guid.Empty, Redrive: false, MissingJob: false);
                    }

                    claim = new WorkflowResponseClaim { Claimed = false, Existing = collided };
                }

                if (claim!.Claimed)
                {
                    await MarkAnsweredAsync(answer, answer.NewRunId).ConfigureAwait(false);

                    return Start(answer.NewRunId, redrive: false);
                }

                // Lost the race. The run opened for this answer never starts; its audit entry
                // stays and names it, as the answer that was tried.
                await CloseLostRunAsync(answer, answer.NewRunId).ConfigureAwait(false);

                existing = claim.Existing;

                if (existing is null)
                {
                    // The claim changed hands between the write and the read; the next turn reads
                    // it again, with a fresh run id.
                    answer = answer with { NewRunId = TraconId.NewId(), NewRunIdChosen = false };
                    continue;
                }
            }

            if (!string.Equals(existing.AnswerHash, answer.AnswerHash, StringComparison.Ordinal))
            {
                return new Decision(Outcome.Conflict, Guid.Empty, Guid.Empty, Redrive: false, MissingJob: false);
            }

            var state = await ReadStateAsync(existing, answer.TenantId, cancellationToken).ConfigureAwait(false);

            // A tool approval is started again only when it provably was never used. An approval the workflow may have
            // received must not run the call a second time; a request that stays locked is the price.
            if (answer.ToolApproval is not null &&
                !await WorkflowAnswerEvidence
                    .ProvesToolApprovalUnusedAsync(_runs, _jobs, existing, answer.TenantId, cancellationToken)
                    .ConfigureAwait(false))
            {
                // Writing a job that is not there starts the run, and a job that is not there may have run. A queued
                // repeat of a run that stopped without one has nothing to be accepted for.
                if (state.MissingJob ||
                    (answer.Queued && state.Ended &&
                     await _jobs.GetAsync(answer.TenantId, existing.ResponseRunId, cancellationToken).ConfigureAwait(false) is null))
                {
                    return new Decision(Outcome.NotQueued, existing.ResponseRunId, Guid.Empty, Redrive: false, MissingJob: false);
                }

                state = state with { Stopped = false };
            }

            // A run that no longer exists, for an answer that may have reached the workflow.
            if (state.Gone && !state.Stopped)
            {
                return new Decision(Outcome.Gone, existing.ResponseRunId, Guid.Empty, Redrive: false, MissingJob: false, existing.SourceRunId);
            }

            if (!state.Stopped)
            {
                return new Decision(Outcome.Follow, existing.ResponseRunId, state.InFlight, Redrive: false, state.MissingJob);
            }

            // The run this answer started stopped before it finished with it: the same answer
            // starts the work again (the approval inbox's "the same decision re-drives the
            // hand-off"). The replacement is a compare-and-swap; of two re-drives one wins and
            // the other closes its own run and follows the winner on the next turn.
            var redriveRunId = TraconId.NewId();

            await RefuseClosedRequestAsync(answer, cancellationToken).ConfigureAwait(false);
            await checks.CheckAnswerCheckpointAsync(answer.Source, answer.CheckpointId, cancellationToken).ConfigureAwait(false);
            await AuditAsync(answer, redriveRunId, redrive: true, actor, cancellationToken).ConfigureAwait(false);
            await OpenRunAsync(answer, redriveRunId, idWasChosen: false).ConfigureAwait(false);

            var replaced = await RecordOrCloseAsync(
                    answer,
                    redriveRunId,
                    () => _responses.ReplaceAsync(existing.ResponseRunId, Record(answer, redriveRunId, scope, actor, Now()), CancellationToken.None).AsTask())
                .ConfigureAwait(false);

            if (replaced)
            {
                await MarkAnsweredAsync(answer, redriveRunId).ConfigureAwait(false);

                return Start(redriveRunId, redrive: true);
            }

            await CloseLostRunAsync(answer, redriveRunId).ConfigureAwait(false);
        }

        throw new TraconException(
            $"The answer to request '{answer.RequestId}' of run '{answer.Source.Id}' kept losing to other answers " +
            "given at the same time. Read the run's answers with GET /api/workflows/runs/{runId}/responses and try again.");
    }

    /// <summary>
    /// Reads whether the run an answer started stopped before it finished with the answer, so the
    /// same answer may start the work again, and which run a follower watches.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The run's recovery chain (<see cref="WorkflowContinuationChain"/>) is read forward from the
    /// run the answer started; its LAST run decides, because a queued answer that was interrupted
    /// continues under a new run. Only a chain that ended <see cref="RunStatus.Failed"/> or
    /// <see cref="RunStatus.Canceled"/> stopped; a running, queued, waiting or completed one did not.
    /// </para>
    /// <para>
    /// <strong>The queue job is the owner while it lives.</strong> A queued answer's job carries
    /// the run's id. While that job is not finished, its recovery continues the chain after a
    /// restart or a reconciled orphan; the same answer starting a run beside it would apply the
    /// answer twice. The answer then follows instead.
    /// </para>
    /// <para>
    /// <strong>A queued run with no job gets its job.</strong> A chain of one
    /// <see cref="RunStatus.Queued"/> run whose job does not exist was left between its record and
    /// its enqueue (the process stopped, or the queue refused the job and the row could not be
    /// closed either). Nothing else moves such a run: run reconciliation reads only running rows,
    /// and a queued run with no job cannot be cancelled. The follower is told to write the job
    /// (<see cref="Decision.MissingJob"/>); the queue's refusal of a second job with the same id
    /// keeps two followers from starting the work twice. A <see cref="RunStatus.Queued"/> run that has
    /// written an event is not such a run: a streamed answer waiting for a concurrency slot is
    /// <see cref="RunStatus.Queued"/> with no job, and a second owner beside it would apply the answer
    /// twice. The one gap is a repeat that lands between the engine writing the row and its first event.
    /// </para>
    /// <para>
    /// <strong>Delivery.</strong> A record still <see cref="WorkflowResponseStatus.Accepted"/> with a
    /// chain of one run starts again: nothing shows that the workflow received it. Any other
    /// stopped chain - a <see cref="WorkflowResponseStatus.Delivered"/> record, or an accepted one
    /// that a recovery continuation carried (the continuation applies the answer under its own id)
    /// - starts again only when no run of the chain wrote a checkpoint: there is nothing to resume
    /// from, and leaving it would lock the request for good. The record of a delivery is
    /// best-effort, so both rules can apply an answer a second time. A tool approval does not take
    /// that risk (<see cref="WorkflowAnswerEvidence"/>): its missing job is not written either, and a queued repeat of
    /// its stopped run is refused when no job carries it.
    /// </para>
    /// <para>
    /// <strong>A run that no longer exists</strong> was removed after its record was written (the row is opened before the
    /// record, see the type's remarks), by a data subject erasure. It is <see cref="RecordState.Gone"/>, and the same answer
    /// starts the work again only when all three hold (<see cref="NothingShowsItReachedTheWorkflowAsync"/>): the record is
    /// still <see cref="WorkflowResponseStatus.Accepted"/>, no job with the run's id is still working, and no run continues
    /// it. A tool approval never does. Otherwise the decision is <see cref="Outcome.Gone"/>, and an administrator can release
    /// an answer that is no tool approval (<see cref="WorkflowResponseRelease"/>).
    /// </para>
    /// </remarks>
    private async ValueTask<RecordState> ReadStateAsync(
        WorkflowResponseRecord existing,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var chain = await WorkflowContinuationChain
            .ReadAsync(_runs, existing.ResponseRunId, tenantId, cancellationToken)
            .ConfigureAwait(false);

        if (chain.Count == 0)
        {
            var unseen = await NothingShowsItReachedTheWorkflowAsync(existing, tenantId, cancellationToken).ConfigureAwait(false);

            return new RecordState(Gone: true, unseen, Guid.Empty, MissingJob: false);
        }

        var last = chain[^1];

        // A queued answer's row that was never closed although its job is over: a close that failed (the store was
        // unreachable when the worker finished, or the endpoint could not write it). Nobody holds the run, and a repeat
        // that followed it would wait for ever. The row is closed here and the answer is judged as for any stopped run.
        var abandoned = last.Status == RunStatus.Queued
            && chain.Count == 1
            && await _jobs.GetAsync(tenantId, existing.ResponseRunId, cancellationToken).ConfigureAwait(false)
                is { Status: JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled };

        if (abandoned)
        {
            await CloseAbandonedQueuedRunAsync(last, tenantId).ConfigureAwait(false);
        }

        if (!abandoned && last.Status is not (RunStatus.Failed or RunStatus.Canceled))
        {
            // A queued answer's row opens Queued before its record and its job (the job id is the
            // run id). A process that stopped between the record and the enqueue, or an enqueue
            // whose row could not be closed either, left a row no worker will ever lease: the
            // follower writes the job.
            //
            // A Queued row with no job is not always that: a streamed answer whose run waits in its own
            // process for a concurrency slot is Queued too, and its process is the owner. The engine
            // appends the run's first event the moment it writes the row, and a row nobody ever started has
            // none, so a row with an event is a run some process holds.
            var missingJob = chain.Count == 1
                && last.Status == RunStatus.Queued
                && await _jobs.GetAsync(tenantId, existing.ResponseRunId, cancellationToken).ConfigureAwait(false) is null
                && !await WorkflowRunJobWriter.HasEventAsync(_runs, last.Id, cancellationToken).ConfigureAwait(false);

            return new RecordState(Gone: false, Stopped: false, last.Id, missingJob);
        }

        if (await _jobs.GetAsync(tenantId, existing.ResponseRunId, cancellationToken).ConfigureAwait(false)
            is { Status: JobStatus.Pending or JobStatus.Leased or JobStatus.Running })
        {
            return new RecordState(Gone: false, Stopped: false, last.Id, MissingJob: false, Ended: true);
        }

        // The newest continuation stopped, but an older one may still work, or may have finished the work: starting beside it
        // would apply the answer twice.
        if (chain.Count > 1 &&
            await WorkflowContinuationChain
                .FindContinuationAsync(
                    _runs,
                    existing.ResponseRunId,
                    tenantId,
                    static status => status is not (RunStatus.Failed or RunStatus.Canceled),
                    cancellationToken)
                .ConfigureAwait(false) is { } working)
        {
            return new RecordState(Gone: false, Stopped: false, working.Id, MissingJob: false);
        }

        if (existing.Status == WorkflowResponseStatus.Accepted && chain.Count == 1)
        {
            return new RecordState(Gone: false, Stopped: true, last.Id, MissingJob: false, Ended: true);
        }

        foreach (var run in chain)
        {
            if ((await _checkpoints.ListByRunAsync(tenantId, run.Id, cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                return new RecordState(Gone: false, Stopped: false, last.Id, MissingJob: false, Ended: true);
            }
        }

        return new RecordState(Gone: false, Stopped: true, last.Id, MissingJob: false, Ended: true);
    }

    /// <summary>
    /// Whether nothing that is left shows that the answer of a record whose run was removed reached the workflow.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong><see cref="WorkflowResponseStatus.Accepted"/> alone is not enough.</strong> A recovery continuation applies the
    /// answer under its own run id. The engine marks the record delivered for it too, and a continuation's row survives the
    /// erasure of the run it continues (no foreign key empties <see cref="RunRecord.ContinuedFromRunId"/>), so either one
    /// keeps the answer closed: the mark when the continuation was erased with its head, the row when the mark was lost.
    /// </para>
    /// <para>
    /// <strong>It is not a proof.</strong> The delivery mark is best-effort: an answer whose mark could not be written, and
    /// whose runs are all gone, is started again although the workflow received it. A job that is still working on the run is
    /// its owner, as for a run that exists; an erasure removes the job with the run.
    /// </para>
    /// </remarks>
    private async ValueTask<bool> NothingShowsItReachedTheWorkflowAsync(
        WorkflowResponseRecord existing,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (existing.Status != WorkflowResponseStatus.Accepted)
        {
            return false;
        }

        if (await _jobs.GetAsync(tenantId, existing.ResponseRunId, cancellationToken).ConfigureAwait(false)
            is { Status: JobStatus.Pending or JobStatus.Leased or JobStatus.Running })
        {
            return false;
        }

        var continuations = await WorkflowContinuationChain
            .ReadContinuationsAsync(_runs, existing.ResponseRunId, tenantId, cancellationToken)
            .ConfigureAwait(false);

        return continuations.Count == 0;
    }

    /// <summary>Closes a queued row whose job ended without closing it. Best-effort, as <see cref="CloseAsync"/>.</summary>
    private async ValueTask CloseAbandonedQueuedRunAsync(RunRecord run, string tenantId)
    {
        try
        {
            await _closure.CloseAsync(
                new RunClosureRequest
                {
                    RunId = run.Id,
                    TenantId = tenantId,
                    Status = RunStatus.Failed,
                    Error = new RunError
                    {
                        Type = nameof(InvalidOperationException),
                        Message = "The job of this answer ended, but the run it was queued for was never closed.",
                    },
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(exception, "Run {RunId}, whose job ended, could not be closed.", run.Id);
        }
    }

    /// <summary>The time on the clock the host registered; the system clock when it registered none.</summary>
    private DateTimeOffset Now() => (timeProvider ?? TimeProvider.System).GetUtcNow();

    /// <summary>
    /// Opens the row of the run an answer starts, before the record that names it is written.
    /// </summary>
    /// <param name="answer">The answer.</param>
    /// <param name="runId">The run the answer starts.</param>
    /// <param name="idWasChosen">Whether the caller named <paramref name="runId"/>; a generated one cannot collide.</param>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.Conflict"/> when a queued answer's chosen id is held by a run of another tenant.
    /// </exception>
    /// <remarks>
    /// <para>
    /// A queued answer's row is opened the way a queued run's and a queued resume's are
    /// (<see cref="WorkflowRunJobWriter.OpenRowOrConflictAsync"/>): the promotion writes only a missing or still queued row, so
    /// a second answer that names the same run id after the first one's worker took the row does not write it back to
    /// <see cref="RunStatus.Queued"/>. The audit entry is written before the row (a refused audit leaves no row), and the
    /// store gives no way to ask whether another tenant holds an id without writing, so that refusal comes after the entry; the
    /// entry names the run as the answer that was tried, as for an answer that loses the claim.
    /// </para>
    /// </remarks>
    private async ValueTask OpenRunAsync(Answer answer, Guid runId, bool idWasChosen)
    {
        if (answer.Queued)
        {
            await jobWriter.OpenRowOrConflictAsync(
                idWasChosen,
                runId,
                answer.Source.WorkflowName!,
                answer.Source.SessionId,
                answer.TenantId,
                (answer.UserId, answer.Labels),
                continuedFromRunId: null,
                CancellationToken.None).ConfigureAwait(false);

            return;
        }

        // A streamed answer's run starts on this request, and its id is never the caller's.
        await _runs.StartRunAsync(
            new RunStartInfo
            {
                RunId = runId,
                AgentName = answer.Source.WorkflowName!,
                Kind = RunKind.Workflow,
                WorkflowName = answer.Source.WorkflowName,
                Status = RunStatus.Running,
                StartedAt = Now(),
                TenantId = answer.TenantId,
                UserId = answer.UserId,
                Labels = answer.Labels,
                SessionId = answer.Source.SessionId,
                IsStreaming = true,
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the record of an answer whose run is already open; when the write fails, closes that
    /// run as <see cref="RunStatus.Failed"/> and lets the failure through.
    /// </summary>
    private async ValueTask<T> RecordOrCloseAsync<T>(Answer answer, Guid runId, Func<Task<T>> write)
    {
        var (written, collided) = await TryRecordAsync(answer, runId, write).ConfigureAwait(false);

        if (collided is not null)
        {
            throw new TraconException(
                $"The answer to request '{answer.RequestId}' of run '{answer.Source.Id}' was not applied because run '{runId}' is named by another answer.");
        }

        return written!;
    }

    /// <summary>
    /// Writes the record of an answer whose run is already open. When the write fails and a record already names the run,
    /// that record is returned and the run is left to it; when none does, the run is closed as
    /// <see cref="RunStatus.Failed"/> and the failure goes through.
    /// </summary>
    /// <remarks>
    /// A store refuses a second record under one response run id (the record's key). The decision reads the record, not the
    /// type of the store's exception, so every store, a consumer's included, is judged the same way.
    /// </remarks>
    private async ValueTask<(T? Written, WorkflowResponseRecord? Collided)> TryRecordAsync<T>(Answer answer, Guid runId, Func<Task<T>> write)
    {
        try
        {
            return (await write().ConfigureAwait(false), null);
        }
        catch (Exception exception)
        {
            // A record that already names the run is another answer's, written under the same chosen id: that run is not
            // this answer's to close.
            if (await ReadRecordAsync(runId, CancellationToken.None).ConfigureAwait(false) is { } named)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        exception,
                        "The record of the answer to request {RequestId} met another record under run {RunId}; the run is that answer's.",
                        answer.RequestId,
                        runId);
                }

                return (default, named);
            }

            await CloseAsync(
                answer,
                runId,
                RunStatus.Failed,
                new RunError
                {
                    Type = NotRecordedErrorType,
                    Message = $"The answer to request '{answer.RequestId}' could not be recorded, so this run never started.",
                }).ConfigureAwait(false);

            throw new TraconException(
                $"The answer to request '{answer.RequestId}' of run '{answer.Source.Id}' was not applied because it could not be recorded.",
                exception);
        }
    }

}
