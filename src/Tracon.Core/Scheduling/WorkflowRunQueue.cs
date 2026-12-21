using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// The implementation of <see cref="IWorkflowRunQueue"/>: it queues a workflow run, a resume or an answer as a
/// <see cref="RunStatus.Queued"/> row and a <see cref="JobHandlerKeys.WorkflowRun"/> job, and nothing else.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The single place of the queued workflow decision.</strong> The three HTTP endpoints call it for
/// <c>Prefer: respond-async</c> after their own gates (attribution, authorization, ownership, quota, the
/// <c>Idempotency-Key</c> filter), so a call from host code and a call over HTTP run the same checks in the same order
/// and write the same row and the same job. What HTTP adds (the status code, <c>Location</c>, the audit entry of its own
/// actor) stays in the endpoint. The streamed endpoints do not queue; they share the checks
/// (<see cref="WorkflowContinuationChecks"/>, <see cref="WorkflowResponseGate"/>) and nothing more.
/// </para>
/// <para>
/// <strong>What a refusal costs.</strong> Every refusal comes before the first write: no row, no job, no audit entry.
/// After the row is open, the job is written on <see cref="CancellationToken.None"/>: a cancelled caller leaves a run
/// that has its job, never a row no worker will pick up. A queue that refuses the job closes the row as
/// <see cref="RunStatus.Failed"/> (<see cref="QueuedRunPlaceholder"/>) and the failure reaches the caller.
/// </para>
/// <para>
/// <strong>Repeats.</strong> The run id is the job's id, and a chosen id belongs to one operation. A run or a resume that
/// names an id a job of the same operation already carries returns that job as written and writes nothing: the first
/// call's workflow, session and attribution stand. An answer under such an id is judged by the record of the answer that
/// owns it (<see cref="WorkflowResponseGate.JudgeRepeatAsync"/>): the same answer gets the run, any other answer is
/// refused. An id whose job was never written (the process stopped between the row and the job) gets its job from the
/// same operation only: a resume's row names the run it continues, a run's names none, an answer's is named by its
/// record. An id that names any other run, or a job of another operation, is refused, because writing a job for it, or
/// returning that job, would run work that was not asked for.
/// </para>
/// <para>
/// <strong>Gates are the caller's.</strong> See <see cref="IWorkflowRunQueue"/>: authorization, session ownership and
/// quota are asked by the HTTP endpoints before this runs, and by a host before it calls the public service.
/// </para>
/// </remarks>
internal sealed class WorkflowRunQueue(
    IWorkflowRunner? runner,
    IRunStore runs,
    IWorkflowRequestStore? requests,
    ITenantContext tenants,
    IRunAttributionContext? attribution,
    IOptionsMonitor<TraconOptions> traconOptions,
    WorkflowRunJobWriter jobWriter,
    WorkflowContinuationChecks checks,
    WorkflowResponseGate gate,
    ILoggerFactory loggers) : IWorkflowRunQueue
{
    // The category operators filter this log by; it kept its name when the code moved out of the endpoints.
    private readonly ILogger _logger = loggers.CreateLogger("Tracon.WorkflowEndpoints");

    /// <summary>
    /// Whether a record of an answer names the row <paramref name="runId"/>: such a row is that answer's, and a run or a
    /// resume under the same id would run its job for work nobody asked of it.
    /// </summary>
    private async ValueTask<bool> IsAnAnswersRowAsync(Guid runId)
        => await gate.ReadRecordAsync(runId, CancellationToken.None).ConfigureAwait(false) is not null;

    /// <summary>The refusal of a host that has not registered the workflow engine.</summary>
    /// <returns>The exception to throw.</returns>
    internal static TraconWorkflowQueueException EngineNotRegistered()
        => new(
            WorkflowQueueRefusal.NotSupported,
            "Add the Tracon.Workflows package and call UseWorkflows() to run workflows.",
            title: "Workflow engine not registered");

    /// <inheritdoc />
    public async ValueTask<WorkflowQueuedRun> EnqueueRunAsync(
        WorkflowEnqueueRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.WorkflowName))
        {
            throw new ArgumentException("The request must name a workflow.", nameof(request));
        }

        if (request.RunId == Guid.Empty)
        {
            throw new ArgumentException("The run identifier must not be empty; leave it out to have one made.", nameof(request));
        }

        ValidateMaxDuration(request.MaxDuration, nameof(request));
        ValidateLane(request.Lane, nameof(request));

        var (userId, labels) = ReadRunAttribution(request);

        var engine = runner ?? throw EngineNotRegistered();
        var tenantId = tenants.TenantId;

        // A repeat comes before every other check: it must get the answer its first call got, and not be refused for the
        // run that call queued (an open session) or for a workflow that was removed since.
        RunRecord? orphan = null;

        if (request.RunId is { } chosen)
        {
            (var queued, orphan, _) = await FindQueuedAsync(chosen, tenantId, WorkflowRunJobPayload.RunOperation, cancellationToken).ConfigureAwait(false);

            if (queued is not null)
            {
                return queued;
            }
        }

        if (await engine.GetAsync(request.WorkflowName, cancellationToken).ConfigureAwait(false) is not { } descriptor)
        {
            throw new TraconWorkflowQueueException(
                WorkflowQueueRefusal.NotFound,
                $"There is no workflow named '{request.WorkflowName}'.",
                title: "Workflow not found");
        }

        // The values are checked against the workflow's schema BEFORE anything is written. The engine checks again when the
        // run starts: it is the authority, this only answers early.
        var parameterCheck = AgentParameterValidator.ValidateValues(
            descriptor.Parameters,
            request.Parameters,
            traconOptions.CurrentValue.MaxParameterValueLength);

        if (!parameterCheck.IsValid)
        {
            throw ParameterValueSet.Failure(
                $"Workflow '{request.WorkflowName}' was not queued. {ParameterValueSet.Describe(parameterCheck)}",
                parameterCheck);
        }

        // A bad session id is refused before anything is written, so no row of a run that cannot exist is left behind.
        if (request.SessionId is { Length: > 0 } requested && WorkflowSessionId.Problem(requested) is { } sessionProblem)
        {
            throw new TraconWorkflowQueueException(WorkflowQueueRefusal.Invalid, sessionProblem, title: "Session id invalid");
        }

        // A queued row nobody started is this call's only when it is a run's row (a resume's names the run it continues), of
        // the same workflow and the same session: the id is the key, and a different call under it would run work that was
        // not asked for.
        if (orphan is not null &&
            (orphan.ContinuedFromRunId is not null ||
             !string.Equals(orphan.WorkflowName, request.WorkflowName, StringComparison.Ordinal) ||
             (request.SessionId is { Length: > 0 } named && !string.Equals(orphan.SessionId, named, StringComparison.Ordinal)) ||
             await IsAnAnswersRowAsync(orphan.Id).ConfigureAwait(false)))
        {
            throw WorkflowRunJobWriter.RunIdInUse(orphan.Id);
        }

        // The session is fixed now, not by the worker: the queued row names it from the start, and a run that resumes this
        // one after a restart must find its checkpoints under the same id.
        var sessionId = orphan?.SessionId is { Length: > 0 } rowSession
            ? rowSession
            : request.SessionId is { Length: > 0 } given ? given : WorkflowSessionId.NewId();

        if (request.RejectIfSessionActive && request.SessionId is { Length: > 0 } && orphan is null)
        {
            if (await WorkflowSessionActivity.FindOpenRunAsync(runs, requests, tenantId, sessionId, cancellationToken).ConfigureAwait(false) is { } active)
            {
                throw new TraconWorkflowSessionBusyException(
                    $"Session '{sessionId}' already has an open workflow run, '{active.Id}' ({active.Status}); " +
                    "the run was not queued.",
                    active.Id);
            }
        }

        jobWriter.EnsureAvailable();

        var lane = await jobWriter.ResolveLaneAsync(request.WorkflowName, tenantId, request.Lane, sourceRunId: null, cancellationToken)
            .ConfigureAwait(false);

        var runId = request.RunId ?? TraconId.NewId();
        var caller = (UserId: userId, Labels: labels);

        if (orphan is null)
        {
            await jobWriter.OpenRowOrConflictAsync(request.RunId is not null, runId, request.WorkflowName, sessionId, tenantId, caller, continuedFromRunId: null, cancellationToken)
                .ConfigureAwait(false);
        }

        var job = await jobWriter.WriteJobAsync(
            new WorkflowRunJobRequest
            {
                Operation = WorkflowRunJobPayload.RunOperation,
                RunId = runId,
                SessionId = sessionId,
                Message = request.Message,
                Parameters = request.Parameters,
            },
            request.WorkflowName,
            tenantId,
            caller,
            request.MaxDuration,
            lane,
            CancellationToken.None).ConfigureAwait(false);

        return await ReconcileAsync(job, WorkflowRunJobPayload.RunOperation, new WorkflowRowShape(request.WorkflowName, sessionId, caller.UserId, caller.Labels), tenantId, continuedFromRunId: null)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WorkflowQueuedRun> EnqueueResumeAsync(
        WorkflowEnqueueResumeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.RunId == Guid.Empty)
        {
            throw new ArgumentException("The run identifier must not be empty.", nameof(request));
        }

        if (request.NewRunId == Guid.Empty)
        {
            throw new ArgumentException("The new run identifier must not be empty; leave it out to have one made.", nameof(request));
        }

        ValidateMaxDuration(request.MaxDuration, nameof(request));
        ValidateLane(request.Lane, nameof(request));

        _ = runner ?? throw EngineNotRegistered();
        var tenantId = tenants.TenantId;

        RunRecord? orphan = null;

        if (request.NewRunId is { } chosen)
        {
            (var queued, orphan, var stored) = await FindQueuedAsync(chosen, tenantId, WorkflowRunJobPayload.ResumeOperation, cancellationToken).ConfigureAwait(false);

            if (queued is not null)
            {
                if (stored!.SourceRunId != request.RunId)
                {
                    throw WorkflowRunJobWriter.RunIdInUse(chosen);
                }

                return queued;
            }
        }

        // The source run and its checkpoint are checked before anything is written. No quota gate: a resume is not a
        // new run for the quota's count. A row this resume left without its job is the newest link of the source's chain;
        // nothing holds it, so the chain's check lets the repeat through to write the job.
        var source = await checks
            .CheckResumeAsync(request.RunId, request.CheckpointId, request.DefinitionVersion, cancellationToken)
            .ConfigureAwait(false);

        // The same rule as a run: a queued row nobody started is this resume's only when it continues the same source, in the
        // source's workflow and session.
        if (orphan is not null &&
            (orphan.ContinuedFromRunId != request.RunId ||
             !string.Equals(orphan.WorkflowName, source.WorkflowName, StringComparison.Ordinal) ||
             !string.Equals(orphan.SessionId, source.SessionId, StringComparison.Ordinal) ||
             await IsAnAnswersRowAsync(orphan.Id).ConfigureAwait(false)))
        {
            throw WorkflowRunJobWriter.RunIdInUse(orphan.Id);
        }

        jobWriter.EnsureAvailable();

        var lane = await jobWriter.ResolveLaneAsync(source.WorkflowName!, tenantId, request.Lane, request.RunId, cancellationToken)
            .ConfigureAwait(false);

        var runId = request.NewRunId ?? TraconId.NewId();
        var caller = ReadCallerAttribution(source);

        if (orphan is null)
        {
            // The row names its source from the start, so a run under the same id never takes it for its own.
            await jobWriter.OpenRowOrConflictAsync(request.NewRunId is not null, runId, source.WorkflowName!, source.SessionId, tenantId, caller, request.RunId, cancellationToken)
                .ConfigureAwait(false);
        }

        var job = await jobWriter.WriteJobAsync(
            new WorkflowRunJobRequest
            {
                Operation = WorkflowRunJobPayload.ResumeOperation,
                RunId = runId,
                SessionId = source.SessionId,
                SourceRunId = request.RunId,
                CheckpointId = request.CheckpointId,
                DefinitionVersion = request.DefinitionVersion,
            },
            source.WorkflowName!,
            tenantId,
            caller,
            request.MaxDuration,
            lane,
            CancellationToken.None).ConfigureAwait(false);

        return await ReconcileAsync(job, WorkflowRunJobPayload.ResumeOperation, new WorkflowRowShape(source.WorkflowName!, source.SessionId!, caller.UserId, caller.Labels), tenantId, request.RunId)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<WorkflowQueuedRun> EnqueueRespondAsync(
        WorkflowEnqueueRespondRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.RunId == Guid.Empty)
        {
            throw new ArgumentException("The run identifier must not be empty.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.RequestId))
        {
            throw new ArgumentException("The request identifier is required.", nameof(request));
        }

        if (request.NewRunId == Guid.Empty)
        {
            throw new ArgumentException("The new run identifier must not be empty; leave it out to have one made.", nameof(request));
        }

        ValidateMaxDuration(request.MaxDuration, nameof(request));
        ValidateLane(request.Lane, nameof(request));

        _ = runner ?? throw EngineNotRegistered();

        var input = new WorkflowAnswerInput
        {
            RunId = request.RunId,
            RequestId = request.RequestId,
            Approved = request.Approved,
            Text = request.Text,
            Json = request.Data is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } data ? data.GetRawText() : null,
            Remember = request.Remember,
            CheckpointId = request.CheckpointId,
            DefinitionVersion = request.DefinitionVersion,
            NewRunId = request.NewRunId ?? TraconId.NewId(),
            NewRunIdChosen = request.NewRunId is not null,
            MaxDuration = request.MaxDuration,
            Lane = request.Lane,
        };

        if (request.NewRunId is { } chosen)
        {
            var (queued, orphan, stored) = await FindQueuedAsync(chosen, tenants.TenantId, WorkflowRunJobPayload.RespondOperation, cancellationToken)
                .ConfigureAwait(false);

            if (queued is not null)
            {
                // The job is an answer's. It must answer the same request of the same run before the record is asked: an
                // answer under the id of an answer to another request is not a repeat of it, whatever the record says.
                if (stored!.SourceRunId != request.RunId || !string.Equals(stored.RequestId, request.RequestId, StringComparison.Ordinal))
                {
                    throw WorkflowRunJobWriter.RunIdInUse(chosen);
                }

                // The record owns the id and holds the answer's digest, which the job does not carry in full: the same
                // answer gets its run, before any check of the waiting run, and a different one is refused.
                await gate.JudgeRepeatAsync(chosen, input, cancellationToken).ConfigureAwait(false);

                return queued;
            }

            // A row with this id and no job: an answer is recorded before its job, so the process stopped between them. The
            // record that names the id says whose row it is. A repeat to the same request of the same run goes on to the
            // gate, which follows the record and writes the missing job when it is the same answer, and refuses it when it is
            // not. A row no record names is a run's or a resume's, and a record of another request owns its own row.
            if (orphan is not null &&
                (await gate.ReadRecordAsync(chosen, cancellationToken).ConfigureAwait(false) is not { } record ||
                 record.SourceRunId != request.RunId ||
                 !string.Equals(record.RequestId, request.RequestId, StringComparison.Ordinal)))
            {
                throw WorkflowRunJobWriter.RunIdInUse(chosen);
            }
        }

        var (userId, labels) = ReadCaller();

        var decision = await gate.DecideAsync(input with { UserId = userId, Labels = labels }, queued: true, cancellationToken).ConfigureAwait(false);

        if (input.NewRunIdChosen)
        {
            await ReconcileAnswerRowAsync(decision.RunId).ConfigureAwait(false);
        }

        // The job carries the run's id. An answer that repeats one the workflow already took gets the identity its first
        // answer got.
        return new WorkflowQueuedRun { RunId = decision.RunId, JobId = decision.RunId, SessionId = decision.Source.SessionId! };
    }

    /// <summary>
    /// Puts the job's attribution back on the queued row of an answer's run, which another answer under the same chosen id
    /// may have opened last.
    /// </summary>
    /// <param name="runId">The run the answer started or follows.</param>
    /// <remarks>
    /// <para>
    /// Two identical answers under one chosen id both open the row before the record decides between them, and the one
    /// that lost may open it after the winner wrote its job. Every answer under a chosen id reads the job after its
    /// decision, whether it started the run or follows it, so the last answer to touch the row repairs it. An answer
    /// whose first call was given on a stream has no job, and a row a worker has taken is the worker's: both are left as
    /// they are. An answer under an id made for it cannot share its row, so it is not asked.
    /// </para>
    /// <para>
    /// The answer is already recorded and its job written when this runs, so a store failure here is logged and the
    /// queued run is still returned: failing the call would have its caller retry an answer the workflow has taken. Read
    /// and written on <see cref="CancellationToken.None"/>, like every write after the row is open.
    /// </para>
    /// </remarks>
    private async ValueTask ReconcileAnswerRowAsync(Guid runId)
    {
        var tenantId = tenants.TenantId;

        try
        {
            if (await jobWriter.GetJobAsync(tenantId, runId, CancellationToken.None).ConfigureAwait(false) is not { } job ||
                await runs.GetRunAsync(runId, CancellationToken.None).ConfigureAwait(false) is not { Status: RunStatus.Queued, WorkflowName: { } workflow, SessionId: { } session } row)
            {
                return;
            }

            _ = await jobWriter.ReconcileRowAsync(job, new WorkflowRowShape(workflow, session, row.UserId, row.Labels), tenantId, continuedFromRunId: null)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(
                exception,
                "The row of queued workflow run {RunId} could not be checked against its job; it may name the user and labels of another identical answer until a worker takes it.",
                runId);
        }
    }

    /// <summary>Refuses a lane name the job store would refuse, before anything is written.</summary>
    /// <param name="lane">The lane the caller named; <see langword="null"/> or empty when it named none.</param>
    /// <param name="parameterName">The parameter the caller is told about.</param>
    private static void ValidateLane(string? lane, string parameterName)
    {
        if (!string.IsNullOrEmpty(lane) && !JobLanes.IsValidName(lane))
        {
            throw new ArgumentException(
                $"'{lane}' is not a valid lane name. A lane name is 1-64 characters: lowercase ASCII letters, digits, '.', '_' or '-', " +
                "starting with a letter or digit. The run was not queued.",
                parameterName);
        }
    }

    /// <summary>Refuses a time limit the job's timer cannot take.</summary>
    /// <param name="maxDuration">The limit.</param>
    /// <param name="parameterName">The parameter the caller is told about.</param>
    private static void ValidateMaxDuration(TimeSpan? maxDuration, string parameterName)
    {
        // The worker arms this value as the attempt's deadline, and a timer refuses a value outside its range where it
        // is armed - in the worker, long after this call returned.
        if (maxDuration is { } limit && !TimerPeriod.IsValid(limit))
        {
            throw new ArgumentException(TimerPeriod.Failure("MaxDuration", limit), parameterName);
        }
    }

    /// <summary>
    /// The user and labels of a new run: the request's own when it names them, otherwise the ambient attribution, the way
    /// an inbound trigger's run is attributed.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <returns>The user and the frozen labels, or <see langword="null"/> where there are none.</returns>
    /// <exception cref="ArgumentException">The request's user or labels break a limit of <see cref="RunLabels"/>.</exception>
    private (string? UserId, IReadOnlyDictionary<string, string>? Labels) ReadRunAttribution(WorkflowEnqueueRunRequest request)
    {
        var userId = string.IsNullOrWhiteSpace(request.UserId) ? null : request.UserId;
        var labels = request.Labels is { Count: > 0 } ? request.Labels : null;

        // Refused, never trimmed: a trimmed label set reads as a complete measurement to whoever queries it later.
        if (RunLabels.Validate(userId, labels) is { } problem)
        {
            throw new ArgumentException(
                $"{problem} At most {RunLabels.MaxCount} labels are allowed, keys are at most {RunLabels.MaxKeyLength} " +
                $"characters and values at most {RunLabels.MaxValueLength}. The run was not queued; labels are never trimmed to fit.",
                nameof(request));
        }

        if (userId is not null && labels is not null)
        {
            return (userId, RunLabels.Freeze(labels));
        }

        var (ambientUser, ambientLabels) = ReadCaller();

        return (userId ?? ambientUser, labels is not null ? RunLabels.Freeze(labels) : ambientLabels);
    }

    /// <summary>Reads the caller's attribution once, surviving an identity pipeline that throws.</summary>
    /// <returns>The user and the frozen labels, or <c>(null, null)</c>.</returns>
    private (string? UserId, IReadOnlyDictionary<string, string>? Labels) ReadCaller()
        => RunAttributionReader.Read(
            attribution,
            (message, exception) => _logger.LogWarning(exception, "{Message} The workflow run is recorded with no user and no labels.", message));

    /// <summary>
    /// The user and labels of a resume's run: the caller's when it has any, and the labels of the run it continues
    /// otherwise, so the chain stays under one domain record.
    /// </summary>
    /// <param name="source">The run the resume continues.</param>
    /// <returns>The user and the labels.</returns>
    private (string? UserId, IReadOnlyDictionary<string, string>? Labels) ReadCallerAttribution(RunRecord source)
    {
        var (userId, labels) = ReadCaller();

        return (userId, WorkflowRunLabels.Inherit(labels, source.Labels));
    }

    /// <summary>
    /// Finds what an earlier call under the same run id wrote.
    /// </summary>
    /// <param name="runId">The run id the caller chose.</param>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="operation">The operation the caller asks for: <c>run</c>, <c>resume</c> or <c>respond</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The queued run and the operation its job carries when a job of <paramref name="operation"/> carries the id; the
    /// run's row when only a queued row does (its job was never written); all <see langword="null"/> when nothing does.
    /// </returns>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.Conflict"/> when the id names a job of another handler, a job of another
    /// operation, a job whose payload cannot be read, or a run that is not a queued workflow run nobody started.
    /// </exception>
    /// <remarks>
    /// The one place a job found under a chosen id is compared with the call. A payload that cannot be read is refused,
    /// not returned: nothing says whose job it is.
    /// </remarks>
    private async ValueTask<(WorkflowQueuedRun? Queued, RunRecord? Orphan, WorkflowRunJobRequest? Stored)> FindQueuedAsync(
        Guid runId,
        string tenantId,
        string operation,
        CancellationToken cancellationToken)
    {
        var job = await jobWriter.GetJobAsync(tenantId, runId, cancellationToken).ConfigureAwait(false);
        var row = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        if (job is not null)
        {
            if (!string.Equals(job.HandlerKey, JobHandlerKeys.WorkflowRun, StringComparison.Ordinal))
            {
                throw WorkflowRunJobWriter.RunIdInUse(runId);
            }

            // The job is what the first call decided; the row is only what the worker has made of it since.
            if (WorkflowRunJobPayload.Read(job.Payload, logger: null).Request is not { } stored ||
                !string.Equals(stored.Operation, operation, StringComparison.Ordinal))
            {
                throw WorkflowRunJobWriter.RunIdInUse(runId);
            }

            var session = stored.SessionId is { Length: > 0 } fromJob ? fromJob : row?.SessionId ?? string.Empty;

            return (new WorkflowQueuedRun { RunId = runId, JobId = job.Id, SessionId = session }, null, stored);
        }

        if (row is null)
        {
            return (null, null, null);
        }

        // A queued workflow row nobody ever started: the process stopped between the row and the job, so the repeat writes
        // the job. Any other row is some other run's, and a job under its id would run work twice.
        if (row is { Kind: RunKind.Workflow, Status: RunStatus.Queued } &&
            !await WorkflowRunJobWriter.HasEventAsync(runs, runId, cancellationToken).ConfigureAwait(false))
        {
            return (null, row, null);
        }

        throw WorkflowRunJobWriter.RunIdInUse(runId);
    }

    /// <summary>
    /// Builds the answer from the job the queue holds, the first call's, whoever wrote it.
    /// </summary>
    /// <param name="job">The job the queue holds under the run's id.</param>
    /// <param name="expectedOperation">The operation this call attempted to queue.</param>
    /// <param name="written">The workflow, session and attribution this call wrote on the row.</param>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="continuedFromRunId">The run a resume continues; <see langword="null"/> for a run.</param>
    /// <remarks>
    /// Two calls that name one run id and read "no such run" together both write a row and both ask for the job; the queue
    /// keeps one. The call that lost returns the winner's run and session, never its own, and puts the winner's session and
    /// attribution back on the row while the row is still queued (<see cref="WorkflowRunJobWriter.ReconcileRowAsync"/>).
    /// </remarks>
    private async ValueTask<WorkflowQueuedRun> ReconcileAsync(
        JobRecord job,
        string expectedOperation,
        WorkflowRowShape written,
        string tenantId,
        Guid? continuedFromRunId)
    {
        if (WorkflowRunJobPayload.Read(job.Payload, logger: null).Request is not { } stored ||
            !string.Equals(stored.Operation, expectedOperation, StringComparison.Ordinal))
        {
            throw WorkflowRunJobWriter.RunIdInUse(job.Id);
        }

        var session = await jobWriter.ReconcileRowAsync(job, written, tenantId, continuedFromRunId).ConfigureAwait(false);

        return new WorkflowQueuedRun { RunId = job.Id, JobId = job.Id, SessionId = session };
    }
}
