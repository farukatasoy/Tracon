using System.Text.Json;

namespace Tracon;

// The name is the service's job: it is the front door of the job queue for a workflow run. It is not a collection,
// and "Queue" is the word every Tracon page uses for it (queued run, queued job, Prefer: respond-async).
#pragma warning disable CA1711 // Identifiers should not have incorrect suffix
/// <summary>
/// Queues a workflow run, a resume or an answer from host code, with no HTTP request: the run is written as a
/// <see cref="RunStatus.Queued"/> row, its job is queued under the same identifier, and the job worker carries it out.
/// </summary>
/// <remarks>
/// <para>
/// This is what <c>Prefer: respond-async</c> does on <c>POST /api/workflows/{name}/run</c>,
/// <c>/api/workflows/runs/{runId}/resume</c> and <c>/api/workflows/runs/{runId}/respond</c>, from a domain event
/// handler, a background service or an application service. The HTTP endpoints call this service, so a run queued
/// here and a run queued over HTTP are the same row, the same job and the same recovery: with
/// <c>Tracon:Workflows:ResumeInterruptedRuns</c> on, a run that a restart cut off is continued from its latest
/// checkpoint by its job.
/// </para>
/// <para>
/// <strong>The run's identifier is the job's identifier.</strong> A queued run can be read with
/// <see cref="IRunStore.GetRunAsync"/> before a worker leases the job, cancelled from the queue, and followed by its
/// events. Pass your own <see cref="WorkflowEnqueueRunRequest.RunId"/> (a deterministic identifier derived from your
/// domain record) to make the call idempotent: a second call with the same identifier queues nothing and returns the
/// run the first call wrote. An identifier belongs to one kind of call: a run, a resume or an answer under the
/// identifier of another kind is refused with <see cref="WorkflowQueueRefusal.Conflict"/>.
/// </para>
/// <para>
/// <strong>The caller's gates are the caller's.</strong> This service asks no authorization handler, no session
/// ownership rule and no quota: the HTTP endpoints ask them before they call it, and a host that queues a run on
/// behalf of a user asks them itself, first: <c>RunAdmission.CheckAsync</c> with the workflow's name for a new run, and
/// <c>RunAdmission.CheckContinuationAsync</c> with the source run for a resume or an answer. The second one puts the
/// source run's identifier in the question the registered authorization handler is asked, as the HTTP endpoints do, so a
/// rule such as "a user continues only their own runs" is judged; the first carries no run id and would let it pass.
/// What the service itself refuses is the
/// request's own shape: an unknown workflow, parameters that do not fit the workflow's schema, a malformed session
/// identifier, a label set over its limits, queuing turned off, a draining process (see
/// <see cref="TraconWorkflowQueueException"/>), and, when asked to, a session that already has an open run
/// (<see cref="TraconWorkflowSessionBusyException"/>).
/// </para>
/// <para>
/// <strong>Tenant:</strong> ambient tenant. There is no tenant parameter: the run, the job and the run to continue
/// are the tenant of <see cref="ITenantContext"/>, which reports <see cref="AmbientTenantScope"/> while one is open
/// and the default tenant (<c>TraconOptions.DefaultTenantId</c>) outside a request and outside a scope. A host that
/// serves several tenants opens <see cref="AmbientTenantScope.Begin"/> for each call. A run of another tenant is
/// reported as not found, never as forbidden, so the call does not confirm that it exists.
/// </para>
/// <para>
/// <strong>Attribution:</strong> the run's user and labels come from the request when it names them, otherwise from
/// <see cref="IRunAttributionContext"/> (which reports <see cref="AmbientRunAttributionScope"/> while one is open),
/// the way a queued run started by an inbound trigger does. A label set over its limits
/// (<see cref="RunLabels"/>) is refused, never trimmed. A resume or an answer takes the caller's labels when there
/// are any and otherwise the labels of the run it continues, so the whole chain stays under one domain record; its
/// user is always the caller's, never inherited.
/// </para>
/// <para>
/// <strong>Delivery:</strong> at-least-once. The job is durable: a process that stops after the call returned does not
/// lose the run, and a run the worker started is recorded and recovered like any queued run. A recovery that
/// continues an interrupted run repeats the step it was in, so a step that has a side effect must be idempotent (see
/// <see cref="IWorkflowRunner"/>). A repeated call that names its <see cref="WorkflowEnqueueRunRequest.RunId"/>
/// queues nothing the second time. The cancellation token of the call is honored until the run's row is
/// open; every write after it ignores the token, so a call that is canceled leaves either nothing or a run that has
/// its job, never a row that no worker will pick up.
/// </para>
/// <para>
/// <strong>Lifetime and threading:</strong> registered as a scoped service with <c>TryAdd</c>; a consumer's own
/// registration wins. A background service that is a singleton creates a scope for each call. An instance is not for
/// concurrent use; separate scopes call concurrently.
/// </para>
/// <example>
/// <code>
/// public sealed class RenderOnAssetUploaded(IWorkflowRunQueue queue)
/// {
///     public async Task HandleAsync(Guid assetId, int episodeId, string title, CancellationToken cancellationToken)
///     {
///         // The run id is derived from the asset, so a redelivered event queues nothing twice.
///         var queued = await queue.EnqueueRunAsync(
///             new WorkflowEnqueueRunRequest
///             {
///                 WorkflowName = "render-episode",
///                 Message = title,
///                 RunId = assetId,
///                 SessionId = $"episode-{episodeId}",
///                 Labels = new Dictionary&lt;string, string&gt; { ["episode"] = episodeId.ToString() },
///                 RejectIfSessionActive = true,
///             },
///             cancellationToken);
///
///         // queued.RunId is readable at once: IRunStore.GetRunAsync(queued.RunId) says Queued.
///     }
/// }
/// </code>
/// </example>
/// </remarks>
public interface IWorkflowRunQueue
{
    /// <summary>Queues a new run of a workflow.</summary>
    /// <param name="request">The run.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The run and its job. When <see cref="WorkflowEnqueueRunRequest.RunId"/> names a run that is already queued, the run that call wrote.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The workflow name is blank, the run identifier is empty, <see cref="WorkflowEnqueueRunRequest.MaxDuration"/>
    /// is outside one millisecond to about 49.7 days, <see cref="WorkflowEnqueueRunRequest.Lane"/> is not a valid lane
    /// name (<see cref="JobLanes.IsValidName"/>), or the user or the labels break a limit of <see cref="RunLabels"/>.
    /// </exception>
    /// <exception cref="TraconParameterException">The parameters do not fit the workflow's schema.</exception>
    /// <exception cref="TraconWorkflowSessionBusyException">
    /// <see cref="WorkflowEnqueueRunRequest.RejectIfSessionActive"/> is set and the session has an open run.
    /// </exception>
    /// <exception cref="TraconWorkflowQueueException">
    /// The workflow does not exist, the session identifier is malformed, the run identifier is already used by a
    /// run that is not this one, queuing is turned off, or the process is draining.
    /// </exception>
    ValueTask<WorkflowQueuedRun> EnqueueRunAsync(
        WorkflowEnqueueRunRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Queues a resume of a workflow run from a checkpoint.</summary>
    /// <param name="request">The resume.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The new run and its job.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The run identifier is empty, <see cref="WorkflowEnqueueResumeRequest.MaxDuration"/> is out of range, or
    /// <see cref="WorkflowEnqueueResumeRequest.Lane"/> is not a valid lane name.
    /// </exception>
    /// <exception cref="TraconWorkflowQueueException">
    /// The run does not exist for this tenant (<see cref="WorkflowQueueRefusal.NotFound"/>); it is not a workflow run
    /// with a session, has no such checkpoint, or the definition version does not exist
    /// (<see cref="WorkflowQueueRefusal.Invalid"/>); the run, or the last run of its continuation chain, is still
    /// queued or running (<see cref="WorkflowQueueRefusal.Conflict"/>); queuing is turned off or the process is
    /// draining.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Resuming opens a NEW run in the source run's session; the source run is never rewritten
    /// (<see cref="IWorkflowRunner.ResumeStreamingAsync"/>). A resume of a run that is still working would do its
    /// work twice, so it is refused: wait for the run to end, or cancel it, and call again. A queued resume is that work
    /// from the moment it is queued: a second resume of the same run is refused until the first one ends.
    /// </para>
    /// <para>
    /// <strong>The new run is a root of its own and inherits the source's labels.</strong> Its
    /// <see cref="RunRecord.ParentRunId"/> is <see langword="null"/>; it is linked to the source run as a
    /// continuation, not as a child. Its <see cref="RunRecord.Labels"/> are the caller's
    /// (<see cref="IRunAttributionContext"/>) when the caller has any, and the source run's otherwise, so a host that
    /// maps runs to its own records by label finds the resume under the same record. The two sets are not merged. Its
    /// <see cref="RunRecord.UserId"/> is the caller's only, never the source run's: the person who resumes is the one
    /// the run is attributed to, and a call with no user leaves it empty.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// public sealed class ResumeOnRequest(IWorkflowRunQueue queue, RunAdmission admission)
    /// {
    ///     public async Task HandleAsync(Guid sourceRunId, CancellationToken cancellationToken)
    ///     {
    ///         // The handler is asked about the SOURCE run, as the resume endpoint asks it.
    ///         var decision = await admission.CheckContinuationAsync(sourceRunId, cancellationToken);
    ///
    ///         if (decision.IsAllowed)
    ///         {
    ///             await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = sourceRunId }, cancellationToken);
    ///         }
    ///     }
    /// }
    /// </code>
    /// </example>
    ValueTask<WorkflowQueuedRun> EnqueueResumeAsync(
        WorkflowEnqueueResumeRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Queues an answer to a pending human request of a workflow run.</summary>
    /// <param name="request">The answer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The new run and its job. An answer that repeats one the workflow already took (a workflow whose
    /// <see cref="WorkflowResponseMode"/> is <see cref="WorkflowResponseMode.SingleAnswer"/>) queues nothing and
    /// returns the run the first answer started. When that first answer was given on a stream, no job carries it:
    /// <see cref="WorkflowQueuedRun.JobId"/> is then the run's identifier and names no job.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The run identifier or the request identifier is empty, <see cref="WorkflowEnqueueRespondRequest.MaxDuration"/> is
    /// out of range, or <see cref="WorkflowEnqueueRespondRequest.Lane"/> is not a valid lane name.
    /// </exception>
    /// <exception cref="TraconWorkflowQueueException">
    /// The run does not exist for this tenant; the run is not waiting, the request is not pending, the answer does
    /// not fit what the request expects, or the definition version does not exist
    /// (<see cref="WorkflowQueueRefusal.Invalid"/>); a different answer already holds a single-answer request, or
    /// <see cref="WorkflowEnqueueRespondRequest.NewRunId"/> is held by another answer or by a run or a resume
    /// (<see cref="WorkflowQueueRefusal.Conflict"/>); queuing is turned off or the process is draining.
    /// </exception>
    /// <exception cref="TraconException">
    /// The audit entry of the answer could not be written, or the answer could not be recorded; nothing was started.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The answer is written to the audit trail as <c>workflow.respond</c> before the run starts, with a SHA-256 of
    /// the answer and never the answer; the actor is the one <c>IAuditActorResolver</c> reports, and a call with no
    /// actor (a background service) is written as the system. The answer is stored in the job's payload as plain
    /// text until the job is removed: do not put a secret in it.
    /// </para>
    /// <para>
    /// <see cref="WorkflowEnqueueRespondRequest.Remember"/> saves an approved tool call as a standing rule, so it
    /// needs the same trust as writing a tool approval rule: the HTTP endpoint asks the operator role first, a host
    /// asks its own rule.
    /// </para>
    /// <para>
    /// <strong>The answer's run is a root of its own and inherits the waiting run's labels.</strong> Its
    /// <see cref="RunRecord.ParentRunId"/> is <see langword="null"/>. Its <see cref="RunRecord.Labels"/> are the
    /// caller's (<see cref="IRunAttributionContext"/>) when the caller has any, and the waiting run's otherwise; the two
    /// sets are not merged. Its <see cref="RunRecord.UserId"/> is the caller's only, never the waiting run's: the person
    /// who answers is the one the run is attributed to.
    /// </para>
    /// <para>
    /// <strong>The waiting run stays <see cref="RunStatus.AwaitingInput"/>.</strong> An answer starts a new run and
    /// never rewrites the run that asked, even in <see cref="WorkflowResponseMode.SingleAnswer"/> mode: that run stays
    /// <see cref="RunStatus.AwaitingInput"/> until its requests expire or it is cancelled. To follow the work the answer
    /// started, read the returned run, or the latest run under the chain's label (<see cref="IRunStore.ListLatestByLabelAsync"/>);
    /// the request itself says whether it was answered.
    /// </para>
    /// <para>
    /// A host may call this from an <see cref="IRunEventSink"/> that just received the waiting run's
    /// <see cref="RunEventType.RunAwaitingInput"/> event: by then the run is <see cref="RunStatus.AwaitingInput"/> in
    /// the store and its requests are pending. Call it from a task the sink starts, not inline, as with any work that is
    /// not quick.
    /// </para>
    /// </remarks>
    ValueTask<WorkflowQueuedRun> EnqueueRespondAsync(
        WorkflowEnqueueRespondRequest request,
        CancellationToken cancellationToken = default);
}

#pragma warning restore CA1711

/// <summary>A new run of a workflow, for <see cref="IWorkflowRunQueue.EnqueueRunAsync"/>.</summary>
public sealed record WorkflowEnqueueRunRequest
{
    /// <summary>Gets the name of the workflow to run.</summary>
    public required string WorkflowName { get; init; }

    /// <summary>Gets the user message to feed into the graph.</summary>
    public string? Message { get; init; }

    /// <summary>
    /// Gets the execution session's identifier. A new one is generated when left empty.
    /// </summary>
    /// <remarks>
    /// Checkpoints are grouped under this value, and a run that resumes this one after a restart finds them under the
    /// same identifier. It is untrusted input like the HTTP field: a malformed value is refused
    /// (<see cref="WorkflowQueueRefusal.Invalid"/>).
    /// </remarks>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets the run's identifier, which is also its job's identifier. A new one is made when left empty.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Naming it makes the call idempotent: when a run's job with this identifier already exists, the call writes
    /// nothing and returns it, and the first call's workflow, session and attribution stand. The identifier is the key,
    /// so derive it from your domain record. A run's row that exists under the identifier with no job (the process
    /// stopped between the two writes) gets its job. An identifier that a resume's or an answer's job or row holds, a
    /// job whose payload cannot be read, and any other run are refused with <see cref="WorkflowQueueRefusal.Conflict"/>.
    /// </para>
    /// <para>
    /// The repeat check comes before the open-session check, so a call that repeats itself is never refused for the
    /// run it queued.
    /// </para>
    /// </remarks>
    public Guid? RunId { get; init; }

    /// <summary>
    /// Gets the values for the parameters the workflow declares, by name. They are checked against the schema before
    /// anything is written (<see cref="TraconParameterException"/>).
    /// </summary>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }

    /// <summary>
    /// Gets the user the run belongs to. When left empty, the user of <see cref="IRunAttributionContext"/> is used.
    /// </summary>
    public string? UserId { get; init; }

    /// <summary>
    /// Gets the labels of the run: the domain record it was made for. When left empty, the labels of
    /// <see cref="IRunAttributionContext"/> are used. Over the limits of <see cref="RunLabels"/> the call is refused.
    /// </summary>
    /// <remarks>
    /// The labels are written to the queued row and to the job, and the worker runs the job under them, so the
    /// worker's own write keeps them and the agent runs the workflow starts carry them too.
    /// </remarks>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>
    /// Gets the longest time one attempt of the job may run. <see langword="null"/> applies
    /// <c>TraconSchedulingOptions.MaxDurationByHandlerKey</c>, or no limit. See <see cref="JobRecord.MaxDuration"/>.
    /// </summary>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>
    /// Gets the lane the run's job is queued under (see <see cref="JobLanes"/>). <see langword="null"/> (the default)
    /// leaves the choice to the host's settings.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order is: this value, then <c>Tracon:Workflows:LaneByWorkflow</c> for the workflow's name, then
    /// <c>Tracon:Scheduling:LaneByHandlerKey</c> for the key that carries a queued workflow run
    /// (<see cref="JobHandlerKeys.WorkflowRun"/>), then <see cref="JobLanes.Default"/>. A request that names the default
    /// lane is the same as one that names none: the settings' mapping applies to both.
    /// </para>
    /// <para>
    /// Only host code names a lane on these three operations: the workflow run, resume and respond HTTP endpoints take
    /// none, so a caller cannot move its run into a lane whose budget it was not given through them. A schedule is the
    /// other way a lane is named over HTTP: <c>PUT /api/schedules/{name}</c> takes a <c>lane</c>, a workflow schedule
    /// included. A job waits in its lane until a worker serves it (<c>Tracon:Scheduling:Lanes</c> and
    /// <c>MaxConcurrentJobsPerLane</c>); a lane no worker serves leaves the job queued. A name that is not a valid lane
    /// name (<see cref="JobLanes.IsValidName"/>) is refused with <see cref="ArgumentException"/> before anything is written.
    /// </para>
    /// </remarks>
    public string? Lane { get; init; }

    /// <summary>
    /// Gets whether the call is refused when the session already has an open workflow run of the same tenant:
    /// one that is <see cref="RunStatus.Queued"/>, <see cref="RunStatus.Running"/> or
    /// <see cref="RunStatus.AwaitingInput"/> with a request nobody has answered
    /// (<see cref="TraconWorkflowSessionBusyException"/>). Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <strong>Soft.</strong> The check reads the open runs and then writes: two calls that read at the same moment
    /// both pass. It prevents the ordinary case (an event handler that fires twice a moment apart), not a race; a
    /// host that needs a hard guarantee serializes its own calls. A run that ended, in any status, never blocks, and neither
    /// does a run that waits whose requests are all answered: the engine leaves it <see cref="RunStatus.AwaitingInput"/>
    /// for ever and the work continues on the answer's own run, which is the one that counts.
    /// </remarks>
    public bool RejectIfSessionActive { get; init; }
}

/// <summary>A resume from a checkpoint, for <see cref="IWorkflowRunQueue.EnqueueResumeAsync"/>.</summary>
public sealed record WorkflowEnqueueResumeRequest
{
    /// <summary>
    /// Gets the run to resume: the source run, which is never rewritten. The new run takes its labels when the caller
    /// has none (see <see cref="IWorkflowRunQueue.EnqueueResumeAsync"/>).
    /// </summary>
    public required Guid RunId { get; init; }

    /// <summary>
    /// Gets the checkpoint to resume from. The run's most recent checkpoint is used when left empty.
    /// </summary>
    public string? CheckpointId { get; init; }

    /// <summary>
    /// Gets the version of the workflow's stored definition to resume with. <see langword="null"/> resumes with the
    /// version the source run recorded. See <see cref="WorkflowResumeRequest.DefinitionVersion"/>.
    /// </summary>
    public int? DefinitionVersion { get; init; }

    /// <summary>
    /// Gets the new run's identifier, which is also its job's identifier. A new one is made when left empty. A resume's
    /// job that already carries it is returned as written.
    /// </summary>
    /// <remarks>
    /// The queued row names the run it resumes (<see cref="RunRecord.ContinuedFromRunId"/>) from the moment it is
    /// written, so a resume's row with no job (the process stopped between the two writes) is finished by the same
    /// resume and by nothing else. A run's or an answer's job or row under the identifier is refused with
    /// <see cref="WorkflowQueueRefusal.Conflict"/>.
    /// </remarks>
    public Guid? NewRunId { get; init; }

    /// <summary>
    /// Gets the longest time one attempt of the job may run. See <see cref="WorkflowEnqueueRunRequest.MaxDuration"/>.
    /// </summary>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>
    /// Gets the lane the resume's job is queued under. <see langword="null"/> (the default) takes the lane of the job of
    /// the run being resumed, when that job exists and is not in <see cref="JobLanes.Default"/>, and otherwise decides as
    /// for a new run. See <see cref="WorkflowEnqueueRunRequest.Lane"/>.
    /// </summary>
    /// <remarks>
    /// A resume continues work the host already placed: leaving the lane out keeps it where its first run was. A run that
    /// was streamed (it had no job), or whose job retention has removed, falls back to the settings' mapping.
    /// </remarks>
    public string? Lane { get; init; }
}

/// <summary>An answer to a pending human request, for <see cref="IWorkflowRunQueue.EnqueueRespondAsync"/>.</summary>
/// <remarks>
/// The fields are not mutually exclusive. The type the request's port expects decides which one is read, and the call
/// is refused when none converts to it: see <see cref="WorkflowRespondRequest"/>.
/// </remarks>
public sealed record WorkflowEnqueueRespondRequest
{
    /// <summary>
    /// Gets the run that waits: the source run, which keeps waiting. Its status is <see cref="RunStatus.AwaitingInput"/>,
    /// and it stays so after the answer, until its requests expire or it is cancelled. The answer's run takes its labels
    /// when the caller has none (see <see cref="IWorkflowRunQueue.EnqueueRespondAsync"/>).
    /// </summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the identifier of the pending request being answered.</summary>
    public required string RequestId { get; init; }

    /// <summary>Gets the yes/no answer; for a plan approval, "approve the plan"; for a tool approval, approve or refuse the call.</summary>
    public bool? Approved { get; init; }

    /// <summary>Gets the text answer; for a plan approval the revision guidance; for a tool approval the reason the model reads.</summary>
    public string? Text { get; init; }

    /// <summary>Gets the free-form JSON answer. It is read as the type the request's port expects. A tool approval takes none.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>
    /// Gets whether an approval is saved as a rule, so the agent is not asked again for this tool. Only for a tool
    /// approval answered with <see cref="Approved"/> set to <see langword="true"/>; any other use is refused.
    /// </summary>
    public bool? Remember { get; init; }

    /// <summary>Gets the checkpoint to continue from. The run's most recent checkpoint is used when left empty.</summary>
    public string? CheckpointId { get; init; }

    /// <summary>
    /// Gets the version of the workflow's stored definition to continue with. <see langword="null"/> continues with
    /// the version the waiting run recorded.
    /// </summary>
    public int? DefinitionVersion { get; init; }

    /// <summary>
    /// Gets the answer's run identifier, which is also its job's identifier. A new one is made when left empty. The same
    /// answer under it again returns the run the first one started; any other answer is refused.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The record of the answer that names the identifier owns it, and every call under the identifier is judged by that
    /// record: the same answer to the same request returns the run the record names and writes nothing, and any other
    /// answer (a different answer, the same answer with another <see cref="Remember"/>, or an answer to another request or
    /// another run) is refused with <see cref="WorkflowQueueRefusal.Conflict"/> and closes nothing. This holds whether the
    /// two calls meet or follow one another, and a repeat is judged before the waiting run is checked: the same answer still
    /// gets its run after the waiting run was cancelled or its request expired. A repeat whose first call stopped after its
    /// record and before its job writes the missing job and returns the run.
    /// </para>
    /// <para>
    /// A run's or a resume's job under the identifier is refused as well. When the record cannot be read the call fails
    /// with the store's exception and writes nothing; call again, and the same answer gets its run. This holds for an answer
    /// queued from host code: the HTTP endpoint names no identifier of the caller's.
    /// </para>
    /// </remarks>
    public Guid? NewRunId { get; init; }

    /// <summary>
    /// Gets the longest time one attempt of the job may run. See <see cref="WorkflowEnqueueRunRequest.MaxDuration"/>.
    /// </summary>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>
    /// Gets the lane the answer's job is queued under. <see langword="null"/> (the default) takes the lane of the job of
    /// the run that waits, as <see cref="WorkflowEnqueueResumeRequest.Lane"/> does. See
    /// <see cref="WorkflowEnqueueRunRequest.Lane"/>.
    /// </summary>
    public string? Lane { get; init; }
}

/// <summary>The run and the job <see cref="IWorkflowRunQueue"/> wrote.</summary>
public sealed record WorkflowQueuedRun
{
    /// <summary>Gets the run's identifier. Read the run with <see cref="IRunStore.GetRunAsync"/>; cancel it from the queue with the job's.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the job's identifier. It is the run's identifier; an answer that follows one a stream started has no job under it.</summary>
    public required Guid JobId { get; init; }

    /// <summary>Gets the execution session the run belongs to: the one the request named, the one generated for a new run, or the source run's.</summary>
    public required string SessionId { get; init; }
}
