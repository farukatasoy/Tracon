using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Decides what an answer to a workflow's pending human request does: start a run, follow the
/// run an identical answer already started, or conflict with a different answer.
/// </summary>
/// <remarks>
/// <para>
/// The one place that judges an answer, queued or streamed. <see cref="WorkflowRunQueue"/> (the public queue and,
/// through it, <c>Prefer: respond-async</c> on <c>POST /api/workflows/runs/{runId}/respond</c>) and the streamed
/// endpoint both call <see cref="DecideAsync"/>, after the caller's own gates (authorization, attribution) and before
/// the stream opens or the job is written, so each outcome is a status code.
/// </para>
/// <para>
/// <strong>The checks come first, in a fixed order:</strong> the answer's shape, the run, its status, the definition
/// version, the pending request, the tool approval's record, the queue. Each refusal is a
/// <see cref="TraconWorkflowQueueException"/> and writes nothing. A request whose inbox row is closed is judged last, only
/// for an answer that would start a run (<see cref="RefuseClosedRequestAsync"/>).
/// </para>
/// <para>
/// <strong>The audit entry comes first.</strong> Every answer that starts a run, in either mode,
/// is written as <c>workflow.respond</c> with <see cref="AuditRecorder.WriteOrThrowAsync"/>
/// BEFORE its run row and its record: an entry that cannot be written refuses the answer. An
/// answer that starts nothing (it follows, or it conflicts) changes nothing and writes nothing -
/// the approval inbox does not write a repeated decision again either. The entry carries a hash
/// of the answer, never the answer: the audit trail is not protected at rest. The actor is the one
/// <see cref="IAuditActorResolver"/> reports; a call with no actor (a background service) is written as the system.
/// </para>
/// <para>
/// <strong>The run row comes before the record.</strong> The run an answer starts is opened -
/// <see cref="RunStatus.Running"/> for a streamed answer, <see cref="RunStatus.Queued"/> for a
/// queued one - before its record is written, so a record never names a run that does not
/// exist. A repeat answer reads the record and follows that run; a record without a run would
/// lock the request for good. Every write from the run row on uses
/// <see cref="CancellationToken.None"/>: a caller who goes away between the row and the record
/// must not leave one without the other. The queued job is written last, also on
/// <see cref="CancellationToken.None"/>.
/// </para>
/// <para>
/// <strong>The record is the authority.</strong> In
/// <see cref="WorkflowResponseMode.SingleAnswer"/> the claim in
/// <see cref="IWorkflowResponseStore"/> decides which of two concurrent answers starts the run.
/// An answer that loses the claim closes the run it opened as <see cref="RunStatus.Canceled"/>
/// with the error type <see cref="AlreadyAnsweredErrorType"/>; its audit entry names that run.
/// The close goes through <see cref="RunClosure"/>: the run gets its terminal event and every
/// registered run event sink is told, though no webhook or metric fires for it, because those fire from the engine's run
/// writer, which never started. In
/// <see cref="WorkflowResponseMode.Branch"/> the record is the link from the source run to its
/// answers. A record that cannot be written refuses the answer in both modes, and the run opened
/// for it is closed as <see cref="RunStatus.Failed"/>.
/// </para>
/// <para>
/// <strong>Attribution.</strong> The new run takes the caller's user and labels
/// (<see cref="WorkflowAnswerInput.UserId"/>, <see cref="WorkflowAnswerInput.Labels"/>); when the caller has no labels,
/// the labels of the run it answers, so the answer stays under the domain record the chain belongs to.
/// </para>
/// </remarks>
internal sealed partial class WorkflowResponseGate(
    IWorkflowRunner? runner,
    WorkflowAnswerStores stores,
    WorkflowAnswerAuditTrail audit,
    IToolApprovalRuleStore approvalRules,
    IToolRegistry tools,
    ITenantContext tenants,
    WorkflowContinuationChecks checks,
    WorkflowRunJobWriter jobWriter,
    ILoggerFactory loggers,
    TimeProvider? timeProvider = null)
{
    /// <summary>The error type of a run that lost the claim to another answer before it started.</summary>
    public const string AlreadyAnsweredErrorType = TraconErrorTypes.RequestAlreadyAnswered;

    /// <summary>The error type of a run whose answer could not be recorded, so it never started.</summary>
    public const string NotRecordedErrorType = TraconErrorTypes.AnswerNotRecorded;

    /// <summary>
    /// How many times a claim that keeps changing hands under this answer is read again before
    /// the answer gives up. Each turn means another answer won a race; three in a row is not a
    /// state a request reaches in practice.
    /// </summary>
    private const int DecisionAttempts = 3;

    // The category operators filter this log by; it kept its name when the code moved out of the endpoints.
    private readonly ILogger _logger = loggers.CreateLogger("Tracon.WorkflowEndpoints");

    private readonly IRunStore _runs = stores.Runs;
    private readonly IJobStore _jobs = stores.Jobs;
    private readonly IWorkflowCheckpointStore _checkpoints = stores.Checkpoints;
    private readonly IWorkflowDefinitionStore _definitions = stores.Definitions;
    private readonly IWorkflowResponseStore _responses = stores.Responses;
    private readonly IWorkflowRequestStore? _requests = stores.Requests;
    private readonly RunClosure _closure = stores.Closure;

    /// <summary>
    /// Checks an answer, then decides, audits, opens the run and records it; when the answer is queued, also writes its
    /// job.
    /// </summary>
    /// <param name="input">The answer.</param>
    /// <param name="queued">
    /// Whether the answer is queued (<c>Prefer: respond-async</c>) or streamed. A queued answer's run opens
    /// <see cref="RunStatus.Queued"/> and its job is written here; a streamed answer's run opens
    /// <see cref="RunStatus.Running"/> and the caller opens the stream.
    /// </param>
    /// <param name="cancellationToken">The caller's token; used only until the run row is opened.</param>
    /// <returns>What the answer does.</returns>
    /// <exception cref="TraconWorkflowQueueException">
    /// The answer is refused: the run, its state, the request, the answer's shape or the definition version
    /// (<see cref="WorkflowQueueRefusal.NotFound"/>, <see cref="WorkflowQueueRefusal.Invalid"/>); another answer holds
    /// a single-answer request (<see cref="WorkflowQueueRefusal.Conflict"/>); queuing is off or the process drains.
    /// </exception>
    /// <exception cref="TraconException">The audit entry could not be written, or the answer could not be recorded; nothing was started.</exception>
    public async ValueTask<WorkflowAnswerDecision> DecideAsync(
        WorkflowAnswerInput input,
        bool queued,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        var engine = runner ?? throw WorkflowRunQueue.EngineNotRegistered();
        var tenantId = tenants.TenantId;

        var respondRequest = new WorkflowRespondRequest
        {
            RunId = input.RunId,
            RequestId = input.RequestId,
            Approved = input.Approved,
            Text = input.Text,
            Remember = input.Remember,

            // The raw JSON text is carried: the response type is resolved by
            // the workflow engine, according to the type the port reports.
            Json = input.Json,
            CheckpointId = input.CheckpointId,
            NewRunId = input.NewRunId,
            DefinitionVersion = input.DefinitionVersion,
        };

        // The response is checked against the pending request BEFORE the
        // stream opens, so the contract's 400 is possible at all and no run row
        // is opened for an answer of the wrong shape. The engine checks again when the request is
        // republished; it is the authority, this only answers early.
        if (await engine.ValidateResponseAsync(respondRequest, cancellationToken).ConfigureAwait(false) is { } responseProblem)
        {
            throw Invalid(responseProblem);
        }

        // ValidateResponseAsync judges the answer's shape but says
        // nothing about a run that is not waiting or a request id that is not
        // pending. Both are checked here, before the 202 and before the stream
        // opens; the streamed path used to answer 200 with an SSE error frame.
        var source = await checks.ReadSourceAsync(input.RunId, "answered", cancellationToken).ConfigureAwait(false);

        if (source.Status != RunStatus.AwaitingInput)
        {
            throw Invalid(
                $"Run '{input.RunId}' is not awaiting human input (status: {source.Status}). Only a run in " +
                "'AwaitingInput' status can be responded to.");
        }

        await checks.CheckDefinitionVersionAsync(source, input.DefinitionVersion, cancellationToken).ConfigureAwait(false);

        var pending = await engine.ListPendingRequestsAsync(input.RunId, cancellationToken).ConfigureAwait(false);

        if (!pending.Any(candidate => string.Equals(candidate.RequestId, input.RequestId, StringComparison.Ordinal)))
        {
            throw Invalid(
                $"There is no pending request with id '{input.RequestId}' on run '{input.RunId}'. Refresh " +
                "the request list with GET /api/workflows/runs/{runId}/requests.");
        }

        // The answer's record holds the request id. A store that cannot hold it refuses the record, but only after the
        // claim wrote the audit entry and opened the run row; refused here, nothing is written.
        if (_responses is IExternalKeyLimit { ExternalKeyLimit: var keyLimit } && input.RequestId.Length > keyLimit)
        {
            throw Invalid(
                $"The request of run '{input.RunId}' has an id of " +
                $"{input.RequestId.Length} characters, and this server's store holds at most {keyLimit}, so its answer cannot " +
                "be recorded. The request can be answered on a store that holds longer ids.");
        }

        // A tool approval is read from the request the workflow recorded, never from the answer: the answer
        // names no tool call. Read before the decision so its audit row can name the tool.
        var recordedApproval = await ReadToolApprovalAsync(input, cancellationToken).ConfigureAwait(false);

        if (recordedApproval.Unreadable)
        {
            // A decision that cannot be audited is not applied. The record was cut before it named the
            // tool, so there is nothing to put in the audit row; answering anyway would run the tool unrecorded.
            throw new TraconWorkflowQueueException(
                WorkflowQueueRefusal.Misconfigured,
                $"Request '{input.RequestId}' waits for a tool approval, but its record was cut by the " +
                "server's recorded payload limit before it named the tool, so the decision cannot be " +
                "recorded and was not applied. Raise the limit.",
                title: "Request cannot be audited");
        }

        var toolApproval = recordedApproval.Answer;

        if (toolApproval is { Remember: true } && (toolApproval.Facts.AgentName is null || toolApproval.Facts.ArgumentsHash is null))
        {
            throw Invalid(
                $"Request '{input.RequestId}' does not name the agent that asked, or the tool it asks for, " +
                "so an approval cannot be remembered as a rule. Answer without 'remember'.");
        }

        // Refused BEFORE the answer is decided. Deciding writes the audit entry, opens
        // the run and writes the answer's record; a 501 after them would leave all three behind.
        if (queued)
        {
            jobWriter.EnsureAvailable();
        }

        // A tool approval is answered ONCE whatever the workflow's mode: in the default mode every answer opens a
        // branch, and a second "approve" would run the tool a second time. An approval is a decision about one
        // call, the same as the approval inbox, which refuses a second decision.
        var mode = toolApproval is not null
            ? WorkflowResponseMode.SingleAnswer
            : await ResolveModeAsync(source, engine, tenantId, cancellationToken).ConfigureAwait(false);

        var answer = new Answer(
            source,
            input.RequestId,
            DigestOf(input),
            mode,
            input.NewRunId,
            tenantId,
            queued,
            input.UserId,
            WorkflowRunLabels.Inherit(input.Labels, source.Labels),
            toolApproval,
            input.NewRunIdChosen,
            input.CheckpointId);

        // Read before the claim for the reason the queue is asked before it: a store that cannot answer must refuse the
        // answer while nothing is written. Only a queued answer has a job.
        var lane = queued
            ? await jobWriter.ResolveLaneAsync(source.WorkflowName!, tenantId, input.Lane, input.RunId, cancellationToken).ConfigureAwait(false)
            : JobLanes.Default;

        var decision = await ClaimAsync(answer, cancellationToken).ConfigureAwait(false);

        switch (decision.Outcome)
        {
            case Outcome.Conflict:
                // Neither the run the other answer started nor that answer is named: the
                // caller that gave the same answer learns the run from its own follow.
                throw new TraconWorkflowQueueException(
                    WorkflowQueueRefusal.Conflict,
                    $"Request '{input.RequestId}' of run '{input.RunId}' was already answered with a different " +
                    "answer, and this workflow takes one answer per request.",
                    title: "Request already answered");

            case Outcome.IdInUse:
                throw WorkflowRunJobWriter.RunIdInUse(decision.RunId);

            case Outcome.NotQueued:
                throw new TraconWorkflowQueueException(
                    WorkflowQueueRefusal.Conflict,
                    $"Request '{input.RequestId}' of run '{input.RunId}' was already answered with this answer, but run " +
                    $"'{decision.RunId}' of that answer has no queued job. It decided a tool call, and nothing shows " +
                    "that the call did not run, so none is written. If the same answer was sent a moment ago, send it " +
                    $"again to follow it; otherwise cancel the waiting run with POST /api/runs/{input.RunId}/cancel.",
                    title: "Request already answered");

            case Outcome.Gone:
                var wayOut = toolApproval is not null
                    ? "it decided a tool call, and nothing can show that the call did not run, so it is neither started " +
                      $"again nor released. Cancel the waiting run with POST /api/runs/{input.RunId}/cancel to close the request."
                    : decision.RecordSourceRunId == Guid.Empty
                        ? "there is nothing to follow. Answer under a new run id."
                        : "the answer may have reached the workflow, so it is not started again. An administrator can release " +
                          $"it: list the answers with GET /api/workflows/runs/{decision.RecordSourceRunId}/responses, then POST " +
                          $"/api/workflows/runs/{decision.RecordSourceRunId}/responses/{{responseRunId}}/abandon.";

                throw new TraconWorkflowQueueException(
                    WorkflowQueueRefusal.Conflict,
                    $"Request '{input.RequestId}' of run '{input.RunId}' was already answered with this answer, " +
                    $"but the run it started no longer exists: {wayOut}",
                    title: "Request already answered");
        }

        if (decision.Outcome == Outcome.Follow)
        {
            if (decision.MissingJob)
            {
                // The first answer's row and record were written and its job never was: the process
                // stopped between them, or the queue refused the job and the row could not be closed.
                // Nothing else moves that run, so this repeat writes the job (the approval inbox's
                // "repeating the decision writes the missing job"). The queue refuses a second job with
                // the run's id, so two repeats doing this at once queue it once.
                await WriteMissingJobAsync(decision.RunId, input, source, lane).ConfigureAwait(false);
            }

            return new WorkflowAnswerDecision(Follows: true, decision.RunId, decision.FollowRunId, source, respondRequest with { NewRunId = decision.RunId });
        }

        // The run this answer answers may have been cancelled while the answer was recorded.
        await RefuseWhenCancelledAsync(input, answer, decision.RunId, queuedJob: false).ConfigureAwait(false);

        // The gate opened the run's row (Queued or Running) before it wrote the record that names it.
        if (queued)
        {
            // After the record: never on the caller's token. A caller who goes away now must not
            // leave a queued row with no job behind the record.
            try
            {
                await jobWriter.WriteJobAsync(
                    JobFor(decision.RunId, source, input),
                    source.WorkflowName!,
                    tenantId,
                    (input.UserId, WorkflowRunLabels.Inherit(input.Labels, source.Labels)),
                    input.MaxDuration,
                    lane,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) when (toolApproval is not null)
            {
                // A tool approval cannot be started again from its record alone, so a record with no job would lock the
                // request. An answer that is no tool approval keeps its claim: the same answer starts again.
                await ReleaseUnqueuedAsync(answer, decision.RunId).ConfigureAwait(false);

                throw;
            }

            // The job exists now, so a cancel that came between the check above and the job reaches it.
            await RefuseWhenCancelledAsync(input, answer, decision.RunId, queuedJob: true).ConfigureAwait(false);
        }

        // The answer was accepted, its audit row written, and no cancel refused it: only now is the approval saved as a rule.
        // A rule saved before the last check stayed behind for an answer that check refused. A repeat that follows, and a
        // conflicting answer, returned above and save nothing. The run is under way when the rule is written, so a call it
        // makes in its first moments may still ask; the rule is for the calls that follow.
        if (toolApproval is { Approved: true, Remember: true, Facts.ReadsRemoteSkill: false } remembered)
        {
            await ToolApprovalDecisionRecorder.RememberAsync(
                approvalRules,
                tenants,
                tools,
                _logger,
                remembered.Facts.AgentName!,
                remembered.Facts.ToolName,
                remembered.Facts.ArgumentsHash,
                rememberArgumentsOnly: false,
                timeProvider,

                // After the answer is accepted: the caller going away must not leave the rule half written.
                CancellationToken.None).ConfigureAwait(false);
        }

        return new WorkflowAnswerDecision(Follows: false, decision.RunId, decision.RunId, source, respondRequest with { NewRunId = decision.RunId });
    }

    /// <summary>
    /// Refuses to start a run for a request whose inbox row is closed: its time limit passed, although the run still waits
    /// for another request.
    /// </summary>
    /// <param name="answer">The answer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="TraconWorkflowQueueException">The row is closed.</exception>
    /// <remarks>
    /// <para>
    /// <strong>Asked only before a run is started</strong>, never before an answer is followed: the repeat of an answer given
    /// in time must still get its run, and still writes a job that was never written.
    /// </para>
    /// <para>
    /// <strong>The row is a projection, not the request</strong> (<see cref="IWorkflowRequestStore"/>): no row (a run that
    /// started waiting without one, a store that could not write it) or a store that cannot be read lets the answer through,
    /// as before. Refusing on either would lock a request for good. An answer and the expiry can still meet after this read;
    /// the expiry then closes the run with the answer recorded.
    /// </para>
    /// </remarks>
    private async ValueTask RefuseClosedRequestAsync(Answer answer, CancellationToken cancellationToken)
    {
        if (_requests is null)
        {
            return;
        }

        IReadOnlyList<WorkflowRequestRecord> rows;

        try
        {
            rows = await _requests.ListByRunAsync(answer.Source.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            _logger.LogWarning(
                exception,
                "The workflow request inbox could not be read for run {RunId}; the answer to request {RequestId} is judged " +
                "without its row.",
                answer.Source.Id,
                answer.RequestId);

            return;
        }

        if (rows.Any(row => row.Status == WorkflowRequestStatus.Closed &&
                            string.Equals(row.RequestId, answer.RequestId, StringComparison.Ordinal)))
        {
            throw Invalid($"This request expired. Request '{answer.RequestId}' of run '{answer.Source.Id}' is closed and takes no answer.");
        }
    }

    /// <summary>
    /// Refuses an answer whose run was cancelled after the answer was recorded, and closes the run the answer opened.
    /// </summary>
    /// <param name="input">The answer.</param>
    /// <param name="answer">The answer as the gate judged it.</param>
    /// <param name="runId">The run the answer started.</param>
    /// <param name="queuedJob">Whether the answer's job is written, so it is cancelled with the run.</param>
    /// <exception cref="TraconWorkflowQueueException">The run is no longer waiting; the answer started nothing.</exception>
    /// <remarks>
    /// <para>
    /// The check at the top of <see cref="DecideAsync"/> reads the run before the answer is recorded, so a cancel that
    /// closes the run afterwards is not seen by it. The cancel of a waiting run reads the answers it was given AFTER it
    /// closed the run (<see cref="RunCancellationService"/>), and this reads the run AFTER the answer was recorded: of
    /// the two, whichever comes second sees the other. A cancel that sees the answer cancels the run the answer started; an
    /// answer that sees the cancel closes its own run. Both can see each other, and the run is then closed once by the one
    /// that is first and left alone by the other, which finds it ended.
    /// </para>
    /// <para>
    /// Read on <see cref="CancellationToken.None"/>, like every write after the run row is open: an answer whose caller went
    /// away must not leave a run behind that nobody asked for.
    /// </para>
    /// </remarks>
    private async ValueTask RefuseWhenCancelledAsync(WorkflowAnswerInput input, Answer answer, Guid runId, bool queuedJob)
    {
        var source = await _runs.GetRunAsync(input.RunId, CancellationToken.None).ConfigureAwait(false);

        if (source is null or { Status: RunStatus.AwaitingInput })
        {
            return;
        }

        if (queuedJob)
        {
            await _jobs.CancelAsync(answer.TenantId, runId, CancellationToken.None).ConfigureAwait(false);
        }

        await CloseAsync(
            answer,
            runId,
            RunStatus.Canceled,
            new RunError
            {
                Type = nameof(OperationCanceledException),
                Message = $"Run '{input.RunId}' was cancelled while the answer to request '{input.RequestId}' was recorded, so this run never started.",
            }).ConfigureAwait(false);

        throw Invalid(
            $"Run '{input.RunId}' is not awaiting human input (status: {source.Status}). Only a run in " +
            "'AwaitingInput' status can be responded to.");
    }

    /// <summary>Describes a queued answer as the job's payload carries it.</summary>
    /// <param name="runId">The run the answer starts; the job's identifier.</param>
    /// <param name="source">The run that waits.</param>
    /// <param name="input">The answer.</param>
    /// <returns>The operation to write.</returns>
    private static WorkflowRunJobRequest JobFor(Guid runId, RunRecord source, WorkflowAnswerInput input)
        => new()
        {
            Operation = WorkflowRunJobPayload.RespondOperation,
            RunId = runId,
            SessionId = source.SessionId,
            SourceRunId = input.RunId,
            CheckpointId = input.CheckpointId,
            DefinitionVersion = input.DefinitionVersion,
            RequestId = input.RequestId,
            Approved = input.Approved,
            Text = input.Text,
            Json = input.Json,
        };

    /// <summary>
    /// Writes the job of a single-answer run whose <see cref="RunStatus.Queued"/> row and record exist but whose job was
    /// never written, so the repeat of the answer moves the request again.
    /// </summary>
    /// <param name="runId">The queued run; its job carries the same id.</param>
    /// <param name="input">The answer, as the repeat gave it.</param>
    /// <param name="source">The run that waits.</param>
    /// <param name="lane">The lane the repeat decided on (the first answer's was never stored).</param>
    /// <remarks>
    /// <para>
    /// The attribution comes from the run's row, not from the repeat: the row is the first
    /// answer's, and its user is the one the run is counted for (the approval inbox's resume
    /// inherits it the same way). The checkpoint and the definition version are the repeat's:
    /// the first answer's were never stored, and they are not part of what makes two answers the
    /// same (<see cref="WorkflowAnswerDigest"/>).
    /// </para>
    /// <para>
    /// No audit entry is written: the first answer's <c>workflow.respond</c> entry already names
    /// this run, and the job only hands that run over. Every write uses
    /// <see cref="CancellationToken.None"/>; a caller who goes away must not leave it half done.
    /// </para>
    /// </remarks>
    private async ValueTask WriteMissingJobAsync(Guid runId, WorkflowAnswerInput input, RunRecord source, string lane)
    {
        var row = await _runs.GetRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

        _logger.LogWarning(
            "Queued run {RunId} had a recorded answer but no job; a repeat of the answer writes the job.",
            runId);

        await jobWriter.WriteJobAsync(
                JobFor(runId, source, input),
                source.WorkflowName!,
                tenants.TenantId,
                (row?.UserId, row?.Labels),
                input.MaxDuration,
                lane,
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads what the waiting run recorded about the tool call the request waits for.
    /// </summary>
    /// <param name="input">The answer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The decision the answer makes about the call; no decision when the request is not a tool approval, and
    /// <c>Unreadable</c> when it is one whose record was cut before it named the tool.
    /// </returns>
    private async ValueTask<RecordedApproval> ReadToolApprovalAsync(WorkflowAnswerInput input, CancellationToken cancellationToken)
    {
        await foreach (var runEvent in _runs.ReadEventsAsync(input.RunId, 0, cancellationToken).ConfigureAwait(false))
        {
            if (runEvent.Type == RunEventType.WorkflowRequest &&
                string.Equals(runEvent.Text, input.RequestId, StringComparison.Ordinal))
            {
                var (isToolApproval, facts) = WorkflowToolApprovalFacts.Read(runEvent.Payload);

                if (!isToolApproval)
                {
                    return default;
                }

                return facts is null
                    ? new RecordedApproval(null, Unreadable: true)
                    : new RecordedApproval(
                        new ToolApprovalAnswer(facts, input.Approved is true, input.Text, input.Remember is true),
                        Unreadable: false);
            }
        }

        return default;
    }

    /// <summary>Reads the mode the source run is answered under.</summary>
    /// <param name="source">The run that waits.</param>
    /// <param name="engine">The workflow engine, which knows a workflow defined in code.</param>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The mode of the definition version the source recorded; otherwise the current one's.</returns>
    /// <remarks>
    /// The source run's recorded version decides, the same version the answer's run compiles by
    /// default: an edit made while the run waits changes neither the graph nor the rule. A run
    /// that recorded no version, a version no longer kept, and a workflow defined in code read
    /// the mode the catalog describes now.
    /// </remarks>
    private async ValueTask<WorkflowResponseMode> ResolveModeAsync(
        RunRecord source,
        IWorkflowRunner engine,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var name = source.WorkflowName!;

        if (source.AgentVersion is { } recorded)
        {
            var current = await _definitions.GetAsync(tenantId, name, cancellationToken).ConfigureAwait(false);

            if (current is not null && current.Version == recorded)
            {
                return current.ResponseMode;
            }

            if (current is not null &&
                await _definitions.GetVersionAsync(tenantId, name, recorded, cancellationToken).ConfigureAwait(false) is { } version)
            {
                return version.ResponseMode;
            }
        }

        return (await engine.GetAsync(name, cancellationToken).ConfigureAwait(false))?.ResponseMode
            ?? WorkflowResponseMode.Branch;
    }

}
