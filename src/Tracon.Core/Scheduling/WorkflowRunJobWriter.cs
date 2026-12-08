using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Writes the two things a queued workflow operation is made of: the <see cref="RunStatus.Queued"/> row of its run and
/// the <see cref="JobHandlerKeys.WorkflowRun"/> job that carries it out.
/// </summary>
/// <remarks>
/// <para>
/// The one place that builds a queued workflow job. <see cref="WorkflowRunQueue"/> (the public service, and through it
/// the three HTTP endpoints) and <see cref="WorkflowResponseGate"/> (a repeated answer whose job was never written) both
/// write through it, so the job's key, its attempt limit and its payload cannot differ between the callers.
/// </para>
/// <para>
/// The row comes first, as for a queued agent run: a reader of <c>GET /api/runs/{id}</c> sees <c>Queued</c> before a
/// worker leases the job, and the run can be cancelled from the queue. The worker's own write upserts the row, and the
/// attribution written here survives it. A queue that refuses the job closes the row as
/// <see cref="RunStatus.Failed"/> (<see cref="QueuedRunPlaceholder"/>), because a row left <see cref="RunStatus.Queued"/>
/// with no job would never move and run reconciliation does not touch queued rows.
/// </para>
/// <para>
/// The job is written with <see cref="CancellationToken.None"/> by every caller that has opened the row: a caller that
/// goes away between the row and the job must not leave one without the other.
/// </para>
/// </remarks>
internal sealed class WorkflowRunJobWriter(
    IJobStore jobs,
    IRunStore runs,
    RunClosure closure,
    IOptionsMonitor<TraconAsyncRunOptions> asyncRunOptions,
    IWorkflowRecoveryPolicy? recoveryPolicy,
    ITraconDrainState drainState,
    TimeProvider? timeProvider,
    ILogger logger,
    IWorkflowLaneSource? workflowLanes = null)
{
    /// <summary>
    /// Refuses a new queued operation when queuing is turned off or the process is draining.
    /// </summary>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.NotSupported"/> while <c>Tracon:AsyncRun:Enabled</c> is off;
    /// <see cref="WorkflowQueueRefusal.Draining"/> while the process stops.
    /// </exception>
    /// <remarks>
    /// Asked right before anything is written, after every check that can say <c>400</c>, <c>404</c> or <c>409</c>: a
    /// refusal that comes later would leave a row, an audit entry or a record behind. Turned off, the preference
    /// <c>Prefer: respond-async</c> is answered with <c>501</c>, never silently run on the stream.
    /// </remarks>
    public void EnsureAvailable()
    {
        if (!asyncRunOptions.CurrentValue.Enabled)
        {
            throw new TraconWorkflowQueueException(
                WorkflowQueueRefusal.NotSupported,
                "The 'Prefer: respond-async' header was sent, but queued runs are not enabled on this " +
                "server. Send the request without the header to run it now.",
                title: "Queuing not enabled");
        }

        if (drainState.IsDraining)
        {
            throw new TraconWorkflowQueueException(WorkflowQueueRefusal.Draining, TraconDrainRefusal.Detail, TraconDrainRefusal.Title);
        }
    }

    /// <summary>Opens the <see cref="RunStatus.Queued"/> row of a queued operation's run, unless it has left the queue.</summary>
    /// <param name="runId">The run's identifier, which names the row.</param>
    /// <param name="workflowName">The workflow the run belongs to.</param>
    /// <param name="sessionId">The execution session the run uses.</param>
    /// <param name="tenantId">The tenant of the run.</param>
    /// <param name="attribution">The user and labels the row carries; the worker's own write keeps them.</param>
    /// <param name="continuedFromRunId">
    /// The run a resume continues; <see langword="null"/> for a run and an answer. The worker's own write keeps it.
    /// </param>
    /// <param name="cancellationToken">The cancellation token; the caller's until the row is open.</param>
    /// <returns>
    /// <see langword="true"/> when the row was written: it read <see cref="RunStatus.Queued"/>, or there was none.
    /// <see langword="false"/> when the row exists and reads anything else (a worker took the run, or it ended) and was
    /// left as it is.
    /// </returns>
    /// <remarks>
    /// Written with <see cref="IRunStore.PromoteQueuedRunAsync"/>, not <see cref="IRunStore.StartRunAsync"/>: a second call
    /// under the same run id that arrives late (a redelivered event, two callers that read "no such run" together) must
    /// not write <see cref="RunStatus.Queued"/> back over a run the worker has already started or finished.
    /// <para>
    /// A resume's row names the run it continues from the start, so the row says which operation owns its id while it
    /// waits: a run under the same id does not take over a resume's row, nor a resume a run's.
    /// </para>
    /// </remarks>
    public async ValueTask<bool> OpenRowAsync(
        Guid runId,
        string workflowName,
        string? sessionId,
        string tenantId,
        (string? UserId, IReadOnlyDictionary<string, string>? Labels) attribution,
        Guid? continuedFromRunId,
        CancellationToken cancellationToken)
        => await runs.PromoteQueuedRunAsync(
            new RunStartInfo
            {
                RunId = runId,
                AgentName = workflowName,
                Kind = RunKind.Workflow,
                WorkflowName = workflowName,
                Status = RunStatus.Queued,
                StartedAt = Now(),
                TenantId = tenantId,
                UserId = attribution.UserId,
                Labels = attribution.Labels,
                SessionId = sessionId,
                IsStreaming = true,
                ContinuedFromRunId = continuedFromRunId,
            },
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Decides the lane a queued workflow job is written under.
    /// </summary>
    /// <param name="workflowName">The workflow the run belongs to.</param>
    /// <param name="tenantId">The tenant of the job.</param>
    /// <param name="requestedLane">The lane the host's call named; <see langword="null"/> or empty when it named none.</param>
    /// <param name="sourceRunId">
    /// The run a resume or an answer continues; <see langword="null"/> for a new run.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The lane to write: the call's own; for a continuation, the lane of the continued run's job when it has one outside
    /// <see cref="JobLanes.Default"/>; then <c>Tracon:Workflows:LaneByWorkflow</c> for the workflow; then
    /// <see cref="JobLanes.Default"/>, which the job store maps through <c>Tracon:Scheduling:LaneByHandlerKey</c>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Asked BEFORE the run's row is opened: a store that cannot answer must refuse the call while nothing is written.
    /// </para>
    /// <para>
    /// A lane of <see cref="JobLanes.Default"/> means "no lane chosen" here and in the job store alike, so a continued
    /// job in the default lane does not pin the continuation to it: the mapping that applies today decides. A run whose job
    /// is gone (it was streamed and never had one, or retention removed it) has no lane to keep and takes the same way.
    /// </para>
    /// </remarks>
    public async ValueTask<string> ResolveLaneAsync(
        string workflowName,
        string tenantId,
        string? requestedLane,
        Guid? sourceRunId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(requestedLane) && !string.Equals(requestedLane, JobLanes.Default, StringComparison.Ordinal))
        {
            return requestedLane;
        }

        if (sourceRunId is { } source
            && await jobs.GetAsync(tenantId, source, cancellationToken).ConfigureAwait(false) is { } sourceJob
            && string.Equals(sourceJob.HandlerKey, JobHandlerKeys.WorkflowRun, StringComparison.Ordinal)
            && !string.Equals(sourceJob.Lane, JobLanes.Default, StringComparison.Ordinal))
        {
            return sourceJob.Lane;
        }

        return workflowLanes?.LaneOf(workflowName) ?? JobLanes.Default;
    }

    /// <summary>
    /// Opens the <see cref="RunStatus.Queued"/> row of a queued operation's run, and refuses an id that another tenant holds.
    /// The one way the queue (run and resume) and the answer gate open a row.
    /// </summary>
    /// <param name="idWasChosen">Whether the caller named the run id; a generated one cannot collide.</param>
    /// <param name="runId">The run's identifier, which names the row.</param>
    /// <param name="workflowName">The workflow the run belongs to.</param>
    /// <param name="sessionId">The execution session the run uses.</param>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="attribution">The user and labels the row carries.</param>
    /// <param name="continuedFromRunId">The run a resume continues; <see langword="null"/> for a run and an answer.</param>
    /// <param name="cancellationToken">The cancellation token; the caller's until the row is open.</param>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.Conflict"/> when a chosen id is held by a run this tenant cannot read.
    /// </exception>
    /// <remarks>
    /// <para>
    /// <see cref="IRunStore.PromoteQueuedRunAsync"/> answers <see langword="false"/> for a row of another tenant (the SQL
    /// stores and the in-memory store), as it does for a row that left the queue. The two differ in what this tenant can
    /// read: its own row that moved on is there (another call under the id won, and its job answers this call), another
    /// tenant's is not. A store that leaves the promotion to the default implementation throws a
    /// <see cref="TraconException"/> instead. The caller learns the id is taken, which is all it needs and all it may
    /// learn; the store's own failure goes to the log and to the exception's inner exception, so a store that failed for
    /// another reason does not read as "id in use" in the log.
    /// </para>
    /// </remarks>
    public async ValueTask OpenRowOrConflictAsync(
        bool idWasChosen,
        Guid runId,
        string workflowName,
        string? sessionId,
        string tenantId,
        (string? UserId, IReadOnlyDictionary<string, string>? Labels) attribution,
        Guid? continuedFromRunId,
        CancellationToken cancellationToken)
    {
        bool opened;

        try
        {
            opened = await OpenRowAsync(runId, workflowName, sessionId, tenantId, attribution, continuedFromRunId, cancellationToken).ConfigureAwait(false);
        }
        catch (TraconException exception) when (idWasChosen && exception is not TraconWorkflowQueueException)
        {
            // A run of this tenant under the id is not a collision with another tenant: the store failed for its own reason.
            if (await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw;
            }

            logger.LogWarning(
                exception,
                "The store refused to open the queued row of workflow run {RunId}, and the tenant cannot read a run under that identifier; it is reported as an identifier in use.",
                runId);

            throw RunIdInUse(runId, exception);
        }

        if (!opened && idWasChosen &&
            await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false) is not { Kind: RunKind.Workflow })
        {
            throw RunIdInUse(runId);
        }
    }

    /// <summary>
    /// Puts the job's workflow, session and attribution back on the run's row while the row is still queued, when the row
    /// carries what another call under the same id wrote.
    /// </summary>
    /// <param name="job">The job the queue holds under the run's id: the authority, whoever wrote it.</param>
    /// <param name="onRow">The workflow, session and attribution the row is known to carry.</param>
    /// <param name="tenantId">The tenant of the run.</param>
    /// <param name="continuedFromRunId">The run a resume continues; <see langword="null"/> for a run and an answer.</param>
    /// <returns>The session the job names; <paramref name="onRow"/>'s when the job names none.</returns>
    /// <remarks>
    /// <para>
    /// Two calls that name one run id can both open the row before either writes the job, and the queue keeps one job. The
    /// row then carries whichever call opened it last, which need not be the call whose job the worker runs. The queue
    /// (a run, a resume) and the answer path both call this after their own job write or follow, so the last writer to the
    /// row is a repair. The write is a promotion: a row a worker has taken is left as the worker has it.
    /// </para>
    /// <para>
    /// Written on <see cref="CancellationToken.None"/>, like every write after the row is open. A user or a label set the
    /// job leaves out cannot be taken off the row: the store keeps a value a later write leaves empty.
    /// </para>
    /// </remarks>
    public async ValueTask<string> ReconcileRowAsync(JobRecord job, WorkflowRowShape onRow, string tenantId, Guid? continuedFromRunId)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(onRow);

        var stored = WorkflowRunJobPayload.Read(job.Payload, logger: null).Request;
        var storedSession = stored?.SessionId is { Length: > 0 } fromJob ? fromJob : onRow.SessionId;

        // The workflow is the job's too: a call that lost wrote its own name on the row.
        var storedWorkflow = job.TargetName is { Length: > 0 } fromTarget ? fromTarget : onRow.WorkflowName;

        if (stored is not null &&
            (!string.Equals(storedSession, onRow.SessionId, StringComparison.Ordinal) ||
             !string.Equals(storedWorkflow, onRow.WorkflowName, StringComparison.Ordinal) ||
             !SameAttribution(stored, onRow.UserId, onRow.Labels)))
        {
            _ = await OpenRowAsync(job.Id, storedWorkflow, storedSession, tenantId, (stored.UserId, stored.Labels), continuedFromRunId, CancellationToken.None)
                .ConfigureAwait(false);
        }

        return storedSession;
    }

    private static bool SameAttribution(WorkflowRunJobRequest stored, string? userId, IReadOnlyDictionary<string, string>? labels)
        => string.Equals(stored.UserId, userId, StringComparison.Ordinal) &&
           (stored.Labels?.Count ?? 0) == (labels?.Count ?? 0) &&
           (stored.Labels is null || labels is not null && stored.Labels.All(pair => labels.TryGetValue(pair.Key, out var value) && string.Equals(value, pair.Value, StringComparison.Ordinal)));

    /// <summary>The refusal of a run id that names a run which is not the queued operation being asked for.</summary>
    /// <param name="runId">The run identifier.</param>
    /// <param name="innerException">The store failure the refusal was read from; <see langword="null"/> when there is none.</param>
    /// <returns>The exception to throw.</returns>
    public static TraconWorkflowQueueException RunIdInUse(Guid runId, Exception? innerException = null)
        => new(
            WorkflowQueueRefusal.Conflict,
            $"The run identifier '{runId}' is already used by a run that is not this queued operation. " +
            "Choose another identifier, or leave it out to have one made.",
            title: "Run identifier in use",
            innerException);

    /// <summary>Reads the job a run id names, if one was written.</summary>
    /// <param name="tenantId">The tenant of the job.</param>
    /// <param name="runId">The run; its job carries the same id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The job; <see langword="null"/> when none exists.</returns>
    public ValueTask<JobRecord?> GetJobAsync(string tenantId, Guid runId, CancellationToken cancellationToken)
        => jobs.GetAsync(tenantId, runId, cancellationToken);

    /// <summary>
    /// Writes the job of a run whose <see cref="RunStatus.Queued"/> row is already open. A queue that refuses the job
    /// closes the row as <see cref="RunStatus.Failed"/>; a job another call already wrote is returned as written.
    /// </summary>
    /// <param name="operation">The operation, without the caller's attribution.</param>
    /// <param name="workflowName">The workflow the run belongs to; the job's target.</param>
    /// <param name="tenantId">The tenant of the job.</param>
    /// <param name="attribution">The user and labels the payload carries; the worker runs the job under them.</param>
    /// <param name="maxDuration">The job's own time limit; <see langword="null"/> applies the handler key's.</param>
    /// <param name="lane">The lane the job is queued under (<see cref="ResolveLaneAsync"/>).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The stored job. Its identifier is the run's.</returns>
    public async ValueTask<JobRecord> WriteJobAsync(
        WorkflowRunJobRequest operation,
        string workflowName,
        string tenantId,
        (string? UserId, IReadOnlyDictionary<string, string>? Labels) attribution,
        TimeSpan? maxDuration,
        string lane,
        CancellationToken cancellationToken)
    {
        // The job store decides whether the job is ready on the registered clock, so the time it is scheduled for is read from it.
        var now = Now();

        return await QueuedRunPlaceholder.EnqueueAsync(
            jobs,
            closure,
            new JobRecord
            {
                Id = operation.RunId,
                TenantId = tenantId,
                HandlerKey = JobHandlerKeys.WorkflowRun,
                Lane = lane,
                TargetName = workflowName,
                Status = JobStatus.Pending,
                Payload = WorkflowRunJobPayload.Write(operation with { UserId = attribution.UserId, Labels = attribution.Labels }),

                // One lease for the run and one for each continuation while recovery is on; otherwise the limit a
                // queued agent run gets.
                MaxAttempts = WorkflowRecoveryPolicy.JobAttempts(recoveryPolicy, asyncRunOptions.CurrentValue.MaxAttempts),
                MaxDuration = maxDuration,
                ScheduledFor = now,
                CreatedAt = now,
            },
            [],
            logger,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the run has written at least one event: whether a process started it.
    /// </summary>
    /// <param name="runs">The run store.</param>
    /// <param name="runId">The run.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the run has an event.</returns>
    /// <remarks>
    /// A <see cref="RunStatus.Queued"/> row with no job is not always a row whose job was never written: a streamed
    /// answer whose run waits in its own process for a concurrency slot is <see cref="RunStatus.Queued"/> too. The
    /// engine appends the run's first event the moment it writes the row, and a row nobody ever started has none.
    /// </remarks>
    public static async ValueTask<bool> HasEventAsync(IRunStore runs, Guid runId, CancellationToken cancellationToken)
    {
        await foreach (var _ in runs.ReadEventsAsync(runId, 0, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        return false;
    }

    private DateTimeOffset Now() => (timeProvider ?? TimeProvider.System).GetUtcNow();
}

/// <summary>What a queued workflow run's row carries that its job decides: the workflow, the session and the attribution.</summary>
/// <param name="WorkflowName">The workflow the run belongs to.</param>
/// <param name="SessionId">The execution session the run uses.</param>
/// <param name="UserId">The user the run is attributed to.</param>
/// <param name="Labels">The labels the run carries.</param>
internal sealed record WorkflowRowShape(
    string WorkflowName,
    string SessionId,
    string? UserId,
    IReadOnlyDictionary<string, string>? Labels);
