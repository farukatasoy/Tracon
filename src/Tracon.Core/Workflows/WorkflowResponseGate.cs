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
/// <see cref="TraconWorkflowQueueException"/> and writes nothing.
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
internal sealed class WorkflowResponseGate(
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
    /// <summary>The audit action of an answer that starts a run.</summary>
    public const string AuditAction = "workflow.respond";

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

        // A tool approval is read from the request the workflow recorded, never from the answer: the answer
        // names no tool call. Read before the decision so its audit row can name the tool.
        var recordedApproval = await ReadToolApprovalAsync(input, cancellationToken).ConfigureAwait(false);

        if (recordedApproval.Unreadable)
        {
            // A decision that cannot be audited is not applied. The record was cut before it named the
            // tool, so there is nothing to put in the audit row; answering anyway would run the tool unrecorded.
            throw new TraconWorkflowQueueException(
                WorkflowQueueRefusal.Misconfigured,
                $"Request '{input.RequestId}' waits for a tool approval, but its record was cut by " +
                "'Tracon:RunRecording:MaxPayloadLength' before it named the tool, so the decision cannot be " +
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
            WorkflowAnswerDigest.Compute(input.RequestId, input.Approved, input.Text, input.Json, input.Remember is true),
            mode,
            input.NewRunId,
            tenantId,
            queued,
            input.UserId,
            WorkflowRunLabels.Inherit(input.Labels, source.Labels),
            toolApproval,
            input.NewRunIdChosen);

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

            case Outcome.Gone:
                throw new TraconWorkflowQueueException(
                    WorkflowQueueRefusal.Conflict,
                    $"Request '{input.RequestId}' of run '{input.RunId}' was already answered with this answer, " +
                    "but the run it started no longer exists, so there is nothing to follow.",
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
            await jobWriter.WriteJobAsync(
                JobFor(decision.RunId, source, input),
                source.WorkflowName!,
                tenantId,
                (input.UserId, WorkflowRunLabels.Inherit(input.Labels, source.Labels)),
                input.MaxDuration,
                lane,
                CancellationToken.None).ConfigureAwait(false);

            // The job exists now, so a cancel that came between the check above and the job reaches it.
            await RefuseWhenCancelledAsync(input, answer, decision.RunId, queuedJob: true).ConfigureAwait(false);
        }

        // The answer was accepted, its audit row written, and no cancel refused it: only now is the approval saved as a rule.
        // A rule saved before the last check stayed behind for an answer that check refused. A repeat that follows, and a
        // conflicting answer, returned above and save nothing. The run is under way when the rule is written, so a call it
        // makes in its first moments may still ask; the rule is for the calls that follow.
        if (toolApproval is { Approved: true, Remember: true } remembered)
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

            if (state.Gone)
            {
                return new Decision(Outcome.Gone, existing.ResponseRunId, Guid.Empty, Redrive: false, MissingJob: false);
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
    /// chain of one run was never handed to the workflow, so starting again is safe. Any other
    /// stopped chain - a <see cref="WorkflowResponseStatus.Delivered"/> record, or an accepted one
    /// that a recovery continuation carried (the continuation applies the answer under its own id,
    /// and only the first run's delivery is recorded) - starts again only when no run of the chain
    /// wrote a checkpoint: there is nothing to resume from, and leaving it would lock the request
    /// for good.
    /// </para>
    /// <para>
    /// A record whose run no longer exists is <see cref="Outcome.Gone"/>: the row was opened before
    /// the record (see the type's remarks), so a missing row was removed later, by a data subject
    /// erasure.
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
            return new RecordState(Gone: true, Stopped: false, Guid.Empty, MissingJob: false);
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
            return new RecordState(Gone: false, Stopped: false, last.Id, MissingJob: false);
        }

        if (existing.Status == WorkflowResponseStatus.Accepted && chain.Count == 1)
        {
            return new RecordState(Gone: false, Stopped: true, last.Id, MissingJob: false);
        }

        foreach (var run in chain)
        {
            if ((await _checkpoints.ListByRunAsync(tenantId, run.Id, cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                return new RecordState(Gone: false, Stopped: false, last.Id, MissingJob: false);
            }
        }

        return new RecordState(Gone: false, Stopped: true, last.Id, MissingJob: false);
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

    /// <summary>
    /// Marks the request answered in the inbox, so the tenant-wide list shows it as answered and
    /// the expiry closes its run as completed instead of failed. Best-effort: the answer is already
    /// recorded and its run is open, and a failed mark is logged.
    /// </summary>
    /// <remarks>
    /// An answer that cannot be marked leaves its request listed as pending until it expires; the
    /// run it started is unaffected. The mark names the run of the LATEST answer, so a re-driven
    /// answer (<see cref="WorkflowResponseStatus.Abandoned"/> replaced) names the run to watch.
    /// </remarks>
    private async ValueTask MarkAnsweredAsync(Answer answer, Guid responseRunId)
    {
        if (_requests is null)
        {
            return;
        }

        try
        {
            await _requests.MarkAnsweredAsync(
                answer.Source.SessionId!,
                answer.RequestId,
                responseRunId,
                Now(),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(
                exception,
                "The answer to request {RequestId} (run {RunId}) could not be marked in the workflow request inbox; the request stays listed as pending until it expires.",
                answer.RequestId,
                responseRunId);
        }
    }

    /// <summary>Closes the run of an answer that lost the request to another answer.</summary>
    /// <remarks>
    /// Two answers that name the same run id share one row. The one that won the claim has a record that names the run, and the
    /// loser leaves the row to it: closing it would cancel the winner's run, and a worker that finds it closed skips the job.
    /// </remarks>
    private async ValueTask CloseLostRunAsync(Answer answer, Guid runId)
    {
        if (await IsNamedByARecordAsync(answer, runId).ConfigureAwait(false))
        {
            return;
        }

        await CloseAsync(
            answer,
            runId,
            RunStatus.Canceled,
            new RunError
            {
                Type = AlreadyAnsweredErrorType,
                Message = $"Request '{answer.RequestId}' was already answered by another call, so this run never started.",
            }).ConfigureAwait(false);
    }

    /// <summary>Whether a record already names the run: the row is that answer's, and the one asking did not open it alone.</summary>
    /// <param name="answer">The answer that is about to close the run.</param>
    /// <param name="runId">The run.</param>
    /// <returns>
    /// <see langword="true"/> when a record names <paramref name="runId"/>, whichever run and request it answers.
    /// <see langword="false"/> when none does, or when it cannot be read: the close is best-effort and went ahead before this
    /// check existed.
    /// </returns>
    private async ValueTask<bool> IsNamedByARecordAsync(Answer answer, Guid runId)
        => await ReadRecordAsync(runId, CancellationToken.None).ConfigureAwait(false) is not null;

    /// <summary>Reads the record that names <paramref name="runId"/>, in the caller's tenant.</summary>
    /// <returns>The record; <see langword="null"/> when none names it or the read failed (logged).</returns>
    /// <remarks>
    /// The record is the owner of the id: it is read by the id, not from the list of one waiting run's records, so the record
    /// of an answer to another run under the same chosen id is found too.
    /// </remarks>
    internal async ValueTask<WorkflowResponseRecord?> ReadRecordAsync(Guid runId, CancellationToken cancellationToken)
    {
        try
        {
            return await _responses.GetAsync(runId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            _logger.LogWarning(
                exception,
                "The record that names run {RunId} could not be read; the answer is decided as if there were none.",
                runId);

            return null;
        }
    }

    /// <summary>
    /// Decides an answer whose chosen run id a record already names: the same answer follows that record's run, any other
    /// answer is refused, and nothing is closed.
    /// </summary>
    private async ValueTask<Decision> FollowOrRefuseAsync(WorkflowResponseRecord existing, Answer answer, CancellationToken cancellationToken)
    {
        if (!IsSameRequest(existing, answer) || !string.Equals(existing.AnswerHash, answer.AnswerHash, StringComparison.Ordinal))
        {
            return new Decision(Outcome.IdInUse, answer.NewRunId, Guid.Empty, Redrive: false, MissingJob: false);
        }

        var state = await ReadStateAsync(existing, answer.TenantId, cancellationToken).ConfigureAwait(false);

        // No re-drive here: a repeat that finds the job already written returns it whatever its state, and this is the same
        // repeat, met earlier.
        return state.Gone
            ? new Decision(Outcome.Gone, existing.ResponseRunId, Guid.Empty, Redrive: false, MissingJob: false)
            : new Decision(Outcome.Follow, existing.ResponseRunId, state.InFlight, Redrive: false, state.MissingJob);
    }

    /// <summary>Whether <paramref name="record"/> answers the same request of the same waiting run as <paramref name="answer"/>.</summary>
    private static bool IsSameRequest(WorkflowResponseRecord record, Answer answer)
        => record.SourceRunId == answer.Source.Id && string.Equals(record.RequestId, answer.RequestId, StringComparison.Ordinal);

    /// <summary>
    /// Closes a run the engine never started. Best-effort: the decision is already made, and a
    /// failed close is logged.
    /// </summary>
    /// <remarks>
    /// A row that cannot be closed stays as it was opened. Run reconciliation, when it is on,
    /// closes a <see cref="RunStatus.Running"/> one; nothing closes a <see cref="RunStatus.Queued"/>
    /// one, because reconciliation reads only running rows. Either way no request waits on it: the
    /// row belongs to an answer that lost the claim (the record names the winner's run) or whose
    /// record was never written.
    /// </remarks>
    private async ValueTask CloseAsync(Answer answer, Guid runId, RunStatus status, RunError error)
    {
        try
        {
            await _closure.CloseAsync(
                new RunClosureRequest
                {
                    RunId = runId,
                    TenantId = answer.TenantId,
                    Status = status,
                    Error = error,
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(
                exception,
                "Run {RunId}, opened for an answer to request {RequestId} that never started, could not be closed.",
                runId,
                answer.RequestId);
        }
    }

    private static Decision Start(Guid runId, bool redrive) => new(Outcome.Start, runId, runId, redrive, MissingJob: false);

    private static TraconWorkflowQueueException Invalid(string detail)
        => new(WorkflowQueueRefusal.Invalid, detail, title: "Response invalid");

    private static WorkflowResponseRecord Record(Answer answer, Guid runId, string? claimScope, string? actor, DateTimeOffset respondedAt)
        => new()
        {
            ResponseRunId = runId,
            SourceRunId = answer.Source.Id,
            SessionId = answer.Source.SessionId!,
            RequestId = answer.RequestId,
            AnswerHash = answer.AnswerHash,
            ClaimScope = claimScope,
            Status = WorkflowResponseStatus.Accepted,
            RespondedBy = actor,
            RespondedAt = respondedAt,
            TenantId = answer.TenantId,
        };

    private async ValueTask AuditAsync(
        Answer answer,
        Guid responseRunId,
        bool redrive,
        string? actor,
        CancellationToken cancellationToken)
    {
        // A tool approval is also an approval decision: the same row, the same guarantee, whichever
        // surface carried it. It comes first - the decision is what is applied -
        // and a row that cannot be written refuses the whole answer.
        if (answer.ToolApproval is { } approval)
        {
            await ToolApprovalDecisionRecorder.WriteAuditAsync(
                    audit.Log,
                    actor,
                    _logger,
                    audit.Metrics,
                    answer.TenantId,
                    approval.Facts.ToolName,
                    approval.Approved,
                    approval.Reason,
                    timeProvider,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await AuditRecorder.WriteOrThrowAsync(
            audit.Log,
            actor,
            _logger,
            audit.Metrics,
            answer.TenantId,
            action: AuditAction,
            entity: $"workflow:{answer.Source.WorkflowName}",
            before: null,
            after: AuditPayload.Write(writer =>
            {
                writer.WriteString("sourceRunId", answer.Source.Id);
                writer.WriteString("requestId", answer.RequestId);
                writer.WriteString("responseRunId", responseRunId);
                writer.WriteString("answerHash", answer.AnswerHash);
                writer.WriteString("mode", answer.Mode.ToString());
                writer.WriteBoolean("redrive", redrive);
            }),
            refusal: $"The answer to request '{answer.RequestId}' of run '{answer.Source.Id}' was not applied",
            timeProvider: timeProvider,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What an answer does.</summary>
    private enum Outcome
    {
        /// <summary>Start the run <see cref="Decision.RunId"/>; its row is already open.</summary>
        Start,

        /// <summary>
        /// Follow the run an identical answer started; when that queued run has no job
        /// (<see cref="Decision.MissingJob"/>), write the job first.
        /// </summary>
        Follow,

        /// <summary>A different answer holds the request.</summary>
        Conflict,

        /// <summary>
        /// The run id this answer chose names another answer's run: a different answer, or the answer to another request or
        /// another run. <see cref="Decision.RunId"/> is the id.
        /// </summary>
        IdInUse,

        /// <summary>
        /// An identical answer holds the request, but the run it started no longer exists (a data
        /// subject erasure removed it); there is nothing to follow.
        /// </summary>
        Gone,
    }

    /// <summary>One answer, as the claim logic needs it.</summary>
    /// <param name="Source">The run that waits; a workflow run with a session.</param>
    /// <param name="RequestId">The request answered.</param>
    /// <param name="AnswerHash">The answer's digest (<see cref="WorkflowAnswerDigest"/>).</param>
    /// <param name="Mode">The mode the source is answered under.</param>
    /// <param name="NewRunId">The run id a fresh answer starts.</param>
    /// <param name="TenantId">The caller's tenant.</param>
    /// <param name="Queued">Whether the answer is queued (<c>Prefer: respond-async</c>) or streamed.</param>
    /// <param name="UserId">The caller's user, read once through <c>RunAttributionReader</c>.</param>
    /// <param name="Labels">The labels the new run carries.</param>
    /// <param name="ToolApproval">What the answer decides about a tool call; <see langword="null"/> for any other request.</param>
    /// <param name="NewRunIdChosen">Whether the caller chose <paramref name="NewRunId"/>.</param>
    private sealed record Answer(
        RunRecord Source,
        string RequestId,
        string AnswerHash,
        WorkflowResponseMode Mode,
        Guid NewRunId,
        string TenantId,
        bool Queued,
        string? UserId,
        IReadOnlyDictionary<string, string>? Labels,
        ToolApprovalAnswer? ToolApproval = null,
        bool NewRunIdChosen = false);

    /// <summary>The decision an answer makes about the tool call a request waits for.</summary>
    /// <param name="Facts">The call the request waits for, as the request recorded it.</param>
    /// <param name="Approved">Whether the call is approved.</param>
    /// <param name="Reason">The reason the answer gave; <see langword="null"/> when it gave none.</param>
    /// <param name="Remember">Whether the approval is also saved as a rule.</param>
    private sealed record ToolApprovalAnswer(WorkflowToolApprovalFacts Facts, bool Approved, string? Reason, bool Remember);

    /// <summary>What the claim logic decided.</summary>
    /// <param name="Outcome">What the answer does.</param>
    /// <param name="RunId">
    /// The run to start (its row is open), or the run the identical answer started (what its
    /// <c>202</c> named); empty for a conflict.
    /// </param>
    /// <param name="FollowRunId">
    /// The run a streamed follower watches first: the last run of <paramref name="RunId"/>'s
    /// recovery chain, which is the work in flight when a queued answer was interrupted and
    /// continued.
    /// </param>
    /// <param name="Redrive">Whether the run starts the work of a stopped answer again.</param>
    /// <param name="MissingJob">
    /// Whether the followed run is a queued run whose job was never written: the follower writes
    /// it before it follows (see <see cref="ReadStateAsync"/>).
    /// </param>
    private readonly record struct Decision(Outcome Outcome, Guid RunId, Guid FollowRunId, bool Redrive, bool MissingJob);

    /// <summary>What the waiting run recorded about the request being answered.</summary>
    /// <param name="Answer">The decision; <see langword="null"/> for a request that is not a tool approval.</param>
    /// <param name="Unreadable">Whether the request is a tool approval whose record names no tool.</param>
    private readonly record struct RecordedApproval(ToolApprovalAnswer? Answer, bool Unreadable);

    /// <summary>What a stored answer's run chain says about it.</summary>
    /// <param name="Gone">The record's run no longer exists.</param>
    /// <param name="Stopped">The work stopped before it finished with the answer.</param>
    /// <param name="InFlight">The run a follower watches first.</param>
    /// <param name="MissingJob">The record's run is a queued run with no job.</param>
    private readonly record struct RecordState(bool Gone, bool Stopped, Guid InFlight, bool MissingJob);
}

/// <summary>The stores <see cref="WorkflowResponseGate"/> reads and writes, as one dependency.</summary>
/// <param name="Runs">The run store.</param>
/// <param name="Jobs">The job queue.</param>
/// <param name="Checkpoints">The checkpoint store.</param>
/// <param name="Definitions">The definition store.</param>
/// <param name="Responses">The answer records, where a single-answer request is claimed.</param>
/// <param name="Requests">The inbox of pending requests; <see langword="null"/> when none is registered.</param>
/// <param name="Closure">Closes a run an answer opened and never started, and tells the run event sinks.</param>
internal sealed record WorkflowAnswerStores(
    IRunStore Runs,
    IJobStore Jobs,
    IWorkflowCheckpointStore Checkpoints,
    IWorkflowDefinitionStore Definitions,
    IWorkflowResponseStore Responses,
    IWorkflowRequestStore? Requests,
    RunClosure Closure);

/// <summary>What <see cref="WorkflowResponseGate"/> needs to write the audit entries of an answer, as one dependency.</summary>
/// <param name="Log">The audit log.</param>
/// <param name="Actors">Names who answered; a call with no actor is the system.</param>
/// <param name="Metrics">The metric set that counts a failed audit write; <see langword="null"/> when none is registered.</param>
internal sealed record WorkflowAnswerAuditTrail(IAuditLog Log, IAuditActorResolver Actors, TraconMetrics? Metrics);

/// <summary>An answer to a workflow's pending human request, as <see cref="WorkflowResponseGate"/> takes it.</summary>
internal sealed record WorkflowAnswerInput
{
    /// <summary>Gets the run that waits.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the request being answered.</summary>
    public required string RequestId { get; init; }

    /// <summary>Gets the yes/no answer.</summary>
    public bool? Approved { get; init; }

    /// <summary>Gets the text answer.</summary>
    public string? Text { get; init; }

    /// <summary>Gets the JSON answer, as raw JSON text.</summary>
    public string? Json { get; init; }

    /// <summary>Gets whether an approval is also saved as a rule.</summary>
    public bool? Remember { get; init; }

    /// <summary>Gets the checkpoint to continue from; the latest when <see langword="null"/>.</summary>
    public string? CheckpointId { get; init; }

    /// <summary>Gets the definition version to continue with; the version the waiting run recorded when <see langword="null"/>.</summary>
    public int? DefinitionVersion { get; init; }

    /// <summary>Gets the run id a fresh answer starts.</summary>
    public required Guid NewRunId { get; init; }

    /// <summary>
    /// Gets whether the caller chose <see cref="NewRunId"/>. A generated id cannot collide with another run's; a chosen one can,
    /// with a run of another tenant and with a second answer that named the same id.
    /// </summary>
    public bool NewRunIdChosen { get; init; }

    /// <summary>
    /// Gets the caller's user, read once through <c>RunAttributionReader</c>: the run row the gate opens, the job payload
    /// and the record all carry it. A getter read after the claim threw there and left a claim with no run behind it.
    /// </summary>
    public string? UserId { get; init; }

    /// <summary>Gets the caller's labels, read in the same read; the waiting run's labels when <see langword="null"/>.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>Gets the time limit of the queued job; <see langword="null"/> applies the handler key's.</summary>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>
    /// Gets the lane the host's call named for the queued job; <see langword="null"/> when it named none. The HTTP endpoints
    /// never set it.
    /// </summary>
    public string? Lane { get; init; }
}

/// <summary>What <see cref="WorkflowResponseGate.DecideAsync"/> decided: the answer starts a run, or follows one.</summary>
/// <param name="Follows">
/// <see langword="true"/> when an identical answer already started the run <paramref name="RunId"/>: nothing new was
/// started, and a queued caller answers with the identity its first answer got. <see langword="false"/> when the answer
/// started <paramref name="RunId"/> and its row is open.
/// </param>
/// <param name="RunId">The run the answer started, or the run the identical earlier answer started; its job carries the same id.</param>
/// <param name="FollowRunId">The run a streamed follower watches first: the last run of the answer's recovery chain.</param>
/// <param name="Source">The run that waited.</param>
/// <param name="Request">
/// The request the engine runs for a streamed answer: <see cref="WorkflowRespondRequest.NewRunId"/> is the run the gate
/// opened. A queued answer's job was written; the caller needs nothing else.
/// </param>
internal readonly record struct WorkflowAnswerDecision(
    bool Follows,
    Guid RunId,
    Guid FollowRunId,
    RunRecord Source,
    WorkflowRespondRequest Request);
