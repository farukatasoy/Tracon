namespace Tracon;

/// <summary>
/// The checks a resume or an answer passes before it starts a run, queued or streamed: the source run exists for this
/// tenant and can be continued, nothing is still working on it, it has the checkpoint, and the definition version
/// exists.
/// </summary>
/// <remarks>
/// <para>
/// The engine makes the same judgements when the run starts and fails the run with them, but by then the HTTP answer is
/// a <c>200</c> and an error frame, and a queued run has already been promised a <c>202</c>. These checks run first, so
/// the refusal is a status code (<see cref="TraconWorkflowQueueException"/>) and no run row is opened for it.
/// </para>
/// <para>
/// Every caller shares this one class: <see cref="WorkflowRunQueue"/> (the public queue and, through it, the queued HTTP
/// endpoints), <see cref="WorkflowResponseGate"/> and the streamed HTTP resume. A rule changed here changes all of them.
/// </para>
/// </remarks>
internal sealed class WorkflowContinuationChecks(
    IRunStore runs,
    IJobStore jobs,
    IWorkflowCheckpointStore checkpoints,
    IWorkflowDefinitionStore definitions,
    ITenantContext tenants,
    IWorkflowRunner? runner)
{
    /// <summary>
    /// Reads the run a resume continues and checks it in the order the HTTP endpoint always did: the run, the chain, the
    /// checkpoint, the definition version.
    /// </summary>
    /// <param name="runId">The source run.</param>
    /// <param name="checkpointId">The checkpoint the request names; the latest when <see langword="null"/>.</param>
    /// <param name="definitionVersion">The definition version the request names; the one the run recorded when <see langword="null"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The source run.</returns>
    /// <exception cref="TraconWorkflowQueueException">The run cannot be resumed; the exception says why.</exception>
    public async ValueTask<RunRecord> CheckResumeAsync(
        Guid runId,
        string? checkpointId,
        int? definitionVersion,
        CancellationToken cancellationToken)
    {
        var source = await ReadSourceAsync(runId, "resumed", cancellationToken).ConfigureAwait(false);

        await CheckChainIsIdleAsync(source, cancellationToken).ConfigureAwait(false);
        await CheckCheckpointAsync(source, checkpointId, cancellationToken).ConfigureAwait(false);
        await CheckDefinitionVersionAsync(source, definitionVersion, cancellationToken).ConfigureAwait(false);

        return source;
    }

    /// <summary>
    /// Reads the run a resume or a response continues, with the checks the engine would otherwise make inside the stream.
    /// </summary>
    /// <param name="runId">The source run.</param>
    /// <param name="verb"><c>resumed</c> or <c>answered</c>, for the refusal text.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The source run.</returns>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.NotFound"/> for a run this tenant does not have (another tenant's run is "not
    /// found": its existence is not leaked); <see cref="WorkflowQueueRefusal.Invalid"/> for one that is not a workflow
    /// run with an execution session.
    /// </exception>
    public async ValueTask<RunRecord> ReadSourceAsync(Guid runId, string verb, CancellationToken cancellationToken)
    {
        var source = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        if (source is null || !string.Equals(source.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            throw RunNotFound(runId);
        }

        if (source.Kind != RunKind.Workflow || source.WorkflowName is not { Length: > 0 } || source.SessionId is not { Length: > 0 })
        {
            throw new TraconWorkflowQueueException(
                WorkflowQueueRefusal.Invalid,
                $"Run '{runId}' is not a workflow run with an execution session; it cannot be {verb}.",
                title: "Run cannot be continued");
        }

        return source;
    }

    /// <summary>The refusal for a run this tenant does not have.</summary>
    /// <param name="runId">The run.</param>
    /// <returns>The exception to throw.</returns>
    public static TraconWorkflowQueueException RunNotFound(Guid runId)
        => new(WorkflowQueueRefusal.NotFound, $"There is no run with id '{runId}'.", title: "Run not found");

    /// <summary>Checks that nothing is still working on the run an operator resumes.</summary>
    /// <param name="source">The source run.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.Conflict"/> when the source, or the last run of the chain of continuations that
    /// starts at it, is <see cref="RunStatus.Running"/> or <see cref="RunStatus.Queued"/>.
    /// </exception>
    /// <remarks>
    /// A queued run that an interruption stopped is continued by its job, which closes the interrupted run and opens a
    /// continuation. A resume started from the interrupted run meanwhile was taken for the newest link of that chain: the
    /// recovery closed it as interrupted while it ran and counted it against the attempts the chain has left. A run that is
    /// really running cannot be resumed either: the two would do the same work. A run that stopped without anyone closing it
    /// is cancelled first (<c>POST /api/runs/{id}/cancel</c>), or closed by run reconciliation.
    /// <para>
    /// A queued resume names its source from the moment its row opens, so it is the newest link while it waits, and a
    /// second resume of the same run is refused until the first one ends. A queued link that nothing holds is not work in
    /// progress (<see cref="IsAbandonedAsync"/>): a resume that stopped between its row and its job left it, and no worker,
    /// recovery or cancel will ever move it. It does not block the run; the same resume repeated under its id writes its job.
    /// </para>
    /// </remarks>
    public async ValueTask CheckChainIsIdleAsync(RunRecord source, CancellationToken cancellationToken)
    {
        var chain = await WorkflowContinuationChain.ReadAsync(runs, source.Id, tenants.TenantId, cancellationToken).ConfigureAwait(false);
        var last = chain.Count > 0 ? chain[^1] : source;

        // The newest continuation stopped, but an older one may still work: two exist when a lease was lost while its owner
        // was alive.
        if (last.Status is not (RunStatus.Running or RunStatus.Queued) && chain.Count > 1)
        {
            last = await WorkflowContinuationChain
                .FindContinuationAsync(runs, source.Id, tenants.TenantId, static status => status == RunStatus.Running, cancellationToken)
                .ConfigureAwait(false) ?? last;
        }

        if (last.Status is not (RunStatus.Running or RunStatus.Queued) ||
            await IsAbandonedAsync(chain, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var detail = last.Id == source.Id
            ? $"Run '{source.Id}' is still {last.Status.ToString().ToLowerInvariant()}; a resume now would do its work twice. "
            : $"Run '{last.Id}' continues run '{source.Id}' and is still {last.Status.ToString().ToLowerInvariant()}; a resume now would join work that is in progress. ";

        throw new TraconWorkflowQueueException(
            WorkflowQueueRefusal.Conflict,
            detail + $"Wait for run '{last.Id}' to end, or cancel it with POST /api/runs/{last.Id}/cancel, and resume again.",
            title: "Run is in progress");
    }

    /// <summary>
    /// Whether the last link of a chain is a queued row that nothing holds: no job carries its id, it has written no
    /// event, and no run of the chain, nor any run the chain continues, has a job that is still pending, leased or
    /// running.
    /// </summary>
    /// <param name="chain">The chain, first to last; its last run is <see cref="RunStatus.Queued"/> when this is asked.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the last link was left between its row and its job.</returns>
    /// <remarks>
    /// <para>
    /// Each condition rules out an owner. A queued resume's own job carries its id. A streamed run that waits for a
    /// concurrency slot is <see cref="RunStatus.Queued"/> with no job, but the engine writes its first event right after its
    /// row. A
    /// recovery continuation is <see cref="RunStatus.Queued"/> with no job and no event until it starts, but the job of the
    /// run its chain started from is running it, and that run may sit behind the resumed one. A row that passes all three was left by a call that stopped between its two
    /// writes, the same judgement the answer gate makes of an answer's row (<c>WorkflowResponseGate</c>).
    /// </para>
    /// <para>
    /// The cost is a window, not a lock: a second resume that lands between the first one's row and its job reads the
    /// first one as abandoned and is let through. Refusing it instead would leave a source whose resume stopped there
    /// refused for good, because nothing closes a queued workflow row that has no job. The same window opens when a
    /// streamed run's first event cannot be written: a failing event store does not stop the run, so its row reads as
    /// abandoned while it waits for its slot.
    /// </para>
    /// </remarks>
    private async ValueTask<bool> IsAbandonedAsync(List<RunRecord> chain, CancellationToken cancellationToken)
    {
        if (chain.Count < 2 || chain[^1] is not { Status: RunStatus.Queued } last)
        {
            return false;
        }

        var tenantId = tenants.TenantId;

        if (await jobs.GetAsync(tenantId, last.Id, cancellationToken).ConfigureAwait(false) is not null ||
            await WorkflowRunJobWriter.HasEventAsync(runs, last.Id, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        foreach (var run in chain)
        {
            if (await HasLiveJobAsync(tenantId, run.Id, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        // The chain is read forward from the resumed run, but a recovery continuation is driven by the job of the run
        // the whole chain started from. When the resumed run is itself a link, that run sits behind it, so the links it
        // continues are asked too.
        var seen = new HashSet<Guid>(chain.Select(static run => run.Id));
        var previous = chain[0].ContinuedFromRunId;

        while (previous is { } previousId && seen.Count < WorkflowContinuationChain.MaxLength && seen.Add(previousId))
        {
            if (await HasLiveJobAsync(tenantId, previousId, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            var run = await runs.GetRunAsync(previousId, cancellationToken).ConfigureAwait(false);

            if (run is null || !string.Equals(run.TenantId, tenantId, StringComparison.Ordinal))
            {
                break;
            }

            previous = run.ContinuedFromRunId;
        }

        return true;
    }

    private async ValueTask<bool> HasLiveJobAsync(string tenantId, Guid runId, CancellationToken cancellationToken)
        => await jobs.GetAsync(tenantId, runId, cancellationToken).ConfigureAwait(false)
            is { Status: JobStatus.Pending or JobStatus.Leased or JobStatus.Running };

    /// <summary>Checks that a resume, queued or streamed, has a checkpoint to resume from.</summary>
    /// <param name="source">The source run.</param>
    /// <param name="checkpointId">The checkpoint the request names; the latest when <see langword="null"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.Invalid"/> when the run wrote no checkpoint or does not have the one named.
    /// </exception>
    public async ValueTask CheckCheckpointAsync(RunRecord source, string? checkpointId, CancellationToken cancellationToken)
    {
        var written = await checkpoints
            .ListByRunAsync(tenants.TenantId, source.Id, cancellationToken)
            .ConfigureAwait(false);

        if (checkpointId is { Length: > 0 }
                ? written.Any(candidate => string.Equals(candidate.CheckpointId, checkpointId, StringComparison.Ordinal))
                : written.Count > 0)
        {
            return;
        }

        throw new TraconWorkflowQueueException(
            WorkflowQueueRefusal.Invalid,
            checkpointId is { Length: > 0 }
                ? $"Run '{source.Id}' has no checkpoint with id '{checkpointId}'. GET /api/workflows/runs/{source.Id}/checkpoints lists the ones it wrote."
                : $"Run '{source.Id}' has no checkpoint. A run started while checkpoint writing was disabled cannot be resumed.",
            title: "Checkpoint not found");
    }

    /// <summary>Checks that the run an answer starts has a checkpoint to continue from.</summary>
    /// <param name="source">The run that waits.</param>
    /// <param name="checkpointId">The checkpoint the answer names; the waiting run's latest when <see langword="null"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.Invalid"/> when the run wrote no checkpoint, or its session does not have the one named.
    /// </exception>
    /// <remarks>
    /// Asked before the answer is recorded, and only for an answer that would start a run: one recorded for a run that cannot
    /// start would keep the request closed to every other answer. The engine finds a named checkpoint by the session, so one
    /// of another run of the session is accepted here too.
    /// </remarks>
    public async ValueTask CheckAnswerCheckpointAsync(RunRecord source, string? checkpointId, CancellationToken cancellationToken)
    {
        var found = checkpointId is { Length: > 0 }
            ? (await checkpoints.ListAsync(tenants.TenantId, source.SessionId!, cancellationToken).ConfigureAwait(false))
                .Any(candidate => string.Equals(candidate.CheckpointId, checkpointId, StringComparison.Ordinal))
            : (await checkpoints.ListByRunAsync(tenants.TenantId, source.Id, cancellationToken).ConfigureAwait(false)).Count > 0;

        if (found)
        {
            return;
        }

        throw new TraconWorkflowQueueException(
            WorkflowQueueRefusal.Invalid,
            checkpointId is { Length: > 0 }
                ? $"The session of run '{source.Id}' has no checkpoint with id '{checkpointId}'. GET /api/workflows/runs/{source.Id}/checkpoints lists the ones the run wrote."
                : $"Run '{source.Id}' has no checkpoint, so an answer has nothing to continue from. It was not recorded.",
            title: "Checkpoint not found");
    }

    /// <summary>
    /// Checks, before the 202 and before the stream opens, that the definition version a resume or a response will run
    /// with exists.
    /// </summary>
    /// <param name="source">The run being continued.</param>
    /// <param name="requested">The version the request names; <see langword="null"/> for the one the run recorded.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="TraconWorkflowQueueException">
    /// <see cref="WorkflowQueueRefusal.Invalid"/> when the version is not one the workflow has.
    /// </exception>
    /// <remarks>
    /// The engine makes the same judgement when the run starts and fails the run with it, but by then the answer is a
    /// <c>200</c> and an error frame. A workflow that is gone is not judged here: the engine answers that as it always did.
    /// </remarks>
    public async ValueTask CheckDefinitionVersionAsync(RunRecord source, int? requested, CancellationToken cancellationToken)
    {
        if (requested is < 1)
        {
            throw new TraconWorkflowQueueException(
                WorkflowQueueRefusal.Invalid,
                $"'definitionVersion' is {requested}. Versions are numbered from 1; leave it out to continue " +
                "with the version the run recorded.",
                title: "Definition version invalid");
        }

        if ((requested ?? source.AgentVersion) is not { } version)
        {
            return;
        }

        var name = source.WorkflowName!;

        if (await definitions.GetAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false) is not { } current)
        {
            // Code-defined, or gone. A version was NAMED for a workflow that keeps none: say so,
            // instead of letting the run ignore it.
            if (requested is not null &&
                runner is not null &&
                await runner.GetAsync(name, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new TraconWorkflowQueueException(
                    WorkflowQueueRefusal.Invalid,
                    $"'{name}' is a workflow defined in code. It has no stored versions, so 'definitionVersion' " +
                    "cannot name one.",
                    title: "Definition version invalid");
            }

            return;
        }

        if (version == current.Version ||
            await definitions.GetVersionAsync(tenants.TenantId, name, version, cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }

        throw new TraconWorkflowQueueException(
            WorkflowQueueRefusal.Invalid,
            requested is not null
                ? $"Workflow '{name}' has no version {version}. GET /api/workflows/{name}/versions lists the ones it has."
                : $"Run '{source.Id}' recorded version {version} of workflow '{name}', which the workflow no longer " +
                  "has, and a run is never resumed with a different definition than the one it recorded. Name a " +
                  "version with 'definitionVersion' to resume it with that one.",
            title: "Definition version not found");
    }
}
