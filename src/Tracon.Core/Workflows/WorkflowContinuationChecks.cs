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
    /// </remarks>
    public async ValueTask CheckChainIsIdleAsync(RunRecord source, CancellationToken cancellationToken)
    {
        var chain = await WorkflowContinuationChain.ReadAsync(runs, source.Id, tenants.TenantId, cancellationToken).ConfigureAwait(false);
        var last = chain.Count > 0 ? chain[^1] : source;

        if (last.Status is not (RunStatus.Running or RunStatus.Queued))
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
