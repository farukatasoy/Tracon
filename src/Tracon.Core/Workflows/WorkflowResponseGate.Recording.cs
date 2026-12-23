using Microsoft.Extensions.Logging;

namespace Tracon;

// WorkflowResponseGate: answer recording, audit logging, and models.
internal sealed partial class WorkflowResponseGate
{
    /// <summary>The audit action of an answer that starts a run.</summary>
    public const string AuditAction = "workflow.respond";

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
        if (await IsNamedByARecordAsync(runId).ConfigureAwait(false))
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
    /// <param name="runId">The run.</param>
    /// <returns>
    /// <see langword="true"/> when a record names <paramref name="runId"/>, whichever run and request it answers.
    /// <see langword="false"/> when none does, or when it cannot be read: the close is best-effort and went ahead before this
    /// check existed.
    /// </returns>
    private async ValueTask<bool> IsNamedByARecordAsync(Guid runId)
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
    /// Gives up the record of a tool approval whose job the queue refused to write. A job that reads back as missing was
    /// never there, so no worker can have taken one and the same answer can be given again. When the queue cannot say, or
    /// the record cannot be released, the request stays closed.
    /// </summary>
    private async ValueTask ReleaseUnqueuedAsync(Answer answer, Guid responseRunId)
    {
        try
        {
            if (await _jobs.GetAsync(answer.TenantId, responseRunId, CancellationToken.None).ConfigureAwait(false) is not null ||
                !await _responses.AbandonAsync(responseRunId, CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }

            if (_requests is not null)
            {
                await _requests
                    .MarkUnansweredAsync(answer.Source.SessionId!, answer.RequestId, responseRunId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(
                exception,
                "The job of the answer to request {RequestId} (run {RunId}) could not be written, and the answer could " +
                "not be released completely.",
                answer.RequestId,
                responseRunId);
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
            ? new Decision(
                Outcome.Gone,
                existing.ResponseRunId,
                Guid.Empty,
                Redrive: false,
                MissingJob: false,

                // A branch answer claims nothing, so it has nothing an administrator could release.
                existing.ClaimScope is null ? Guid.Empty : existing.SourceRunId)
            : new Decision(Outcome.Follow, existing.ResponseRunId, state.InFlight, Redrive: false, state.MissingJob);
    }

    /// <summary>Whether <paramref name="record"/> answers the same request of the same waiting run as <paramref name="answer"/>.</summary>
    private static bool IsSameRequest(WorkflowResponseRecord record, Answer answer)
        => IsSameRequest(record, answer.Source.Id, answer.RequestId);

    /// <summary>Whether <paramref name="record"/> answers request <paramref name="requestId"/> of run <paramref name="sourceRunId"/>.</summary>
    private static bool IsSameRequest(WorkflowResponseRecord record, Guid sourceRunId, string requestId)
        => record.SourceRunId == sourceRunId && string.Equals(record.RequestId, requestId, StringComparison.Ordinal);

    /// <summary>The digest two answers are compared by (<see cref="WorkflowAnswerDigest"/>), the one the record stores.</summary>
    private static string DigestOf(WorkflowAnswerInput input)
        => WorkflowAnswerDigest.Compute(input.RequestId, input.Approved, input.Text, input.Json, input.Remember is true);

    /// <summary>
    /// Judges an answer whose chosen run id a queued answer's job already carries: the same answer to the same request
    /// gets that run back, anything else is refused. Nothing is written.
    /// </summary>
    /// <param name="runId">The chosen run id; the job's identifier.</param>
    /// <param name="input">The answer, as the repeat gives it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.Conflict"/> when no record names the id, or the record names another request,
    /// another waiting run or a different answer.
    /// </exception>
    /// <remarks>
    /// <para>
    /// <strong>Before the checks of <see cref="DecideAsync"/>.</strong> The record has owned the id since the first answer
    /// was accepted, so a repeat is judged by the record alone: the waiting run may have been cancelled since, or its
    /// request may no longer be pending, and the same answer still gets the run it started. A different answer under the
    /// id is a conflict, never an <see cref="WorkflowQueueRefusal.Invalid"/>: the claim's race already judges it so.
    /// </para>
    /// <para>
    /// <strong>A record that cannot be read fails the call.</strong> The read is not <see cref="ReadRecordAsync"/>, which
    /// logs a failure and reads it as "no record": here that would refuse the same answer with a conflict, and a caller
    /// that leaves the id for a new one would answer twice. The store's exception reaches the caller with nothing written,
    /// and the retry gets the run once the store answers.
    /// </para>
    /// </remarks>
    internal async ValueTask JudgeRepeatAsync(Guid runId, WorkflowAnswerInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        var record = await _responses.GetAsync(runId, cancellationToken).ConfigureAwait(false);

        if (record is null ||
            !IsSameRequest(record, input.RunId, input.RequestId) ||
            !string.Equals(record.AnswerHash, DigestOf(input), StringComparison.Ordinal))
        {
            throw WorkflowRunJobWriter.RunIdInUse(runId);
        }
    }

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
        /// An identical answer holds the request, the run it started no longer exists (a data subject erasure removed it)
        /// and the answer may already have reached the workflow: there is nothing to follow and nothing to start again.
        /// </summary>
        Gone,

        /// <summary>
        /// An identical tool approval holds the request and nothing is queued for its run: the run waits without a job,
        /// which is not written because nothing shows whether one ran (<see cref="WorkflowAnswerEvidence"/>), or a queued
        /// repeat meets a run that stopped without one.
        /// </summary>
        NotQueued,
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
    /// <param name="CheckpointId">The checkpoint the answer names; <see langword="null"/> for the waiting run's latest.</param>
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
        bool NewRunIdChosen = false,
        string? CheckpointId = null);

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
    /// <param name="RecordSourceRunId">
    /// The waiting run the record that holds the request answered, set for <see cref="Outcome.Gone"/>: it is the run whose
    /// answers an administrator releases, which is not always the run this answer names (a resume republishes a request).
    /// Empty when the record claims nothing.
    /// </param>
    private readonly record struct Decision(
        Outcome Outcome,
        Guid RunId,
        Guid FollowRunId,
        bool Redrive,
        bool MissingJob,
        Guid RecordSourceRunId = default);

    /// <summary>What the waiting run recorded about the request being answered.</summary>
    /// <param name="Answer">The decision; <see langword="null"/> for a request that is not a tool approval.</param>
    /// <param name="Unreadable">Whether the request is a tool approval whose record names no tool.</param>
    private readonly record struct RecordedApproval(ToolApprovalAnswer? Answer, bool Unreadable);

    /// <summary>What a stored answer's run chain says about it.</summary>
    /// <param name="Gone">The record's run no longer exists.</param>
    /// <param name="Stopped">
    /// The work stopped before it finished with the answer, so the same answer may start it again. For a removed run
    /// (<paramref name="Gone"/>) it is true only when the answer is proven never to have reached the workflow.
    /// </param>
    /// <param name="InFlight">The run a follower watches first.</param>
    /// <param name="MissingJob">The record's run is a queued run with no job.</param>
    /// <param name="Ended">The last run of the chain failed or was cancelled, whether or not the work may start again.</param>
    private readonly record struct RecordState(bool Gone, bool Stopped, Guid InFlight, bool MissingJob, bool Ended = false);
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
