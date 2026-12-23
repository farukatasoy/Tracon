using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Handles <see cref="JobHandlerKeys.RunContinuation"/> jobs: resumes an interrupted
/// run, in the SAME session, as a new run.
/// </summary>
/// <remarks>
/// <para>
/// Triggered by <see cref="RunReconciliationService"/> right after it claims
/// an orphaned run — never by a client request. The interrupted run's row
/// stays <see cref="RunStatus.Failed"/> and never changes again (the same
/// principle as <see cref="RunStatus.AwaitingApproval"/>); this handler opens
/// a NEW <c>runs</c> row whose <see cref="RunRecord.ContinuedFromRunId"/>
/// points at it.
/// </para>
/// <para>
/// The interrupted turn's ORIGINAL input is re-sent into the session — the
/// session itself never advanced past its pre-turn state, because
/// <c>AgentSessionManager.SaveSessionAsync</c> is an explicit call that runs
/// only AFTER an agent call returns, and the process crashed before that. The
/// model runs its turn again from the start, but a <see cref="RecordedToolPlayback"/>
/// wrapper (built from the interrupted run's own tool ledger, with
/// <see cref="ToolPlaybackMismatchPolicy.RunLive"/>) makes every call that
/// already completed before the crash a no-op replay instead of a repeat —
/// only calls past the interruption point actually run.
/// </para>
/// <para>
/// Only a root agent run is continued (<see cref="RunContinuationEligibility"/>):
/// a workflow run resumes from its checkpoints, and a sub-run has nobody
/// waiting for its answer.
/// </para>
/// <para>
/// A code-defined agent (no persistent <see cref="AgentDefinition"/>) cannot
/// be continued: there is no definition to recompile with the playback
/// wrapper. The same limit applies to an agent that uses skills, callable
/// sub-agents or agent extensions — all three can run through an
/// <c>AIContextProvider</c> that the tool wrapper never sees, so a completed
/// skill, sub-agent or extension tool call could not be told apart from one
/// past the interruption point; continuation is refused rather than risk a
/// silent repeat.
/// </para>
/// <para>
/// The file tools of a session workspace, the conversation memory search and the file text search
/// also come from a context provider, but the compiler hands those
/// providers the wrapper as well, so their calls are played back like a
/// registry tool's. A played-back call that waits for approval is let
/// through the approval step (<see cref="RecordedCallApproval"/>): it runs
/// nothing, and its approval is the interrupted run's. A call with no record
/// asks for approval as it always does.
/// </para>
/// <para>
/// The continued turn runs under the user and labels of the interrupted run,
/// through <see cref="AmbientRunAttributionScope"/>, so its row, its tools and
/// its sub-agents carry them. It ends like any queued turn
/// (<see cref="QueuedTurn"/>): a turn that asks for approval puts the request in
/// the mailbox after the session is saved, and a store error on that save is
/// tried again, never the turn.
/// </para>
/// </remarks>
internal sealed class RunContinuationJobHandler(
    RunClosure closure,
    IRunInputStore inputStore,
    IAgentDefinitionStore definitions,
    AgentDefinitionCompiler compiler,
    AgentSessionManager sessions,
    IEnumerable<IAgentDecorator> decorators,
    IPendingApprovalStore approvalStore,
    IOptions<TraconOptions> options,
    TimeProvider? timeProvider = null,
    ILogger<RunContinuationJobHandler>? logger = null,
    ParameterizedAgentFactory? parameterFactory = null,
    IOptionsMonitor<TraconApprovalOptions>? approvalOptionsMonitor = null,
    IWebhookPublisher? webhookPublisher = null) : IJobHandler
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    // The closer is the one the container registers: it reaches the run event sinks. Its store is the run store of this
    // class, so that the two can never be different stores.
    private readonly IRunStore _runStore = closure.Store;
    private readonly RunClosure _closure = closure;

    // Same ordering rationale as RunReplayService/CompositeAgentCatalog: the
    // decorator with the larger Order runs first, so the recording wrapper
    // (Order = 0) ends up outermost.
    private readonly IAgentDecorator[] _decorators = [.. decorators.OrderByDescending(static decorator => decorator.Order)];

    /// <inheritdoc />
    public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var (sourceRunId, continuationRunId) = ParsePayload(context.Job.Payload);

        RunRecord source;

        try
        {
            source = await _runStore.GetRunAsync(sourceRunId, cancellationToken).ConfigureAwait(false)
                ?? throw new TraconException(
                    $"There is no run with id '{sourceRunId}'; it cannot be continued. The job will be marked as failed.");

            // The reconciler no longer queues a continuation for a workflow
            // run or a sub-run, but a job queued before that rule - or by hand -
            // still arrives here. Refused on the kind first: a workflow named like
            // an agent would otherwise run that agent in the workflow's session.
            if (RunContinuationEligibility.Refusal(source) is { } refusal)
            {
                throw new TraconException($"Automatic continuation was refused: {refusal}");
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            await FailQueuedRunAsync(continuationRunId, context.Job.TenantId, exception, cancellationToken)
                .ConfigureAwait(false);

            throw;
        }

        // 🚨 Opened in THIS method's own body, before the
        // session is opened (a session the crash left unsaved is claimed here)
        // and around the run and its save. Without it the continued turn ran
        // under no user and no labels: its row, its tools and its sub-agents.
        var (userId, labels) = QueuedRunAttribution.FromRecord(source);
        using var attribution = AmbientRunAttributionScope.Begin(userId, labels);

        Microsoft.Agents.AI.AIAgent agent;
        Microsoft.Agents.AI.AgentSession session;
        RunInputRecord input;
        string sessionId;
        int? agentVersion;
        Guid? experimentId;
        string? variant;
        IReadOnlyDictionary<string, string>? parameterValues = null;
        var definitionOrigin = AgentDefinitionOrigin.Database;

        try
        {
            sessionId = source.SessionId
                ?? throw new TraconException(
                    $"Run '{sourceRunId}' has no session; a sessionless run has no turn to continue.");

            var recordedInput = await inputStore.GetAsync(context.Job.TenantId, sourceRunId, cancellationToken).ConfigureAwait(false);

            // The same rules the reconciler applies before it queues this job (a job queued earlier, or by hand, comes
            // here without them).
            if (RunContinuationEligibility.InputRefusal(sourceRunId, recordedInput) is { } inputRefusal)
            {
                throw new TraconException(inputRefusal);
            }

            input = recordedInput!;

            agentVersion = source.AgentVersion;

            // The version was pinned but the arm was dropped,
            // so the second half of an experiment run counted in no arm.
            experimentId = source.ExperimentId;
            variant = source.Variant;

            // The definition the catalog runs for the name, not the store's copy: a source that outranks the store
            // is continued from its own definition.
            var found = await CompilableDefinitionReader
                .ReadAsync(definitions, parameterFactory, source.AgentName, agentVersion, cancellationToken)
                .ConfigureAwait(false);

            // The same rules the reconciler applies before it queues this job (a job queued earlier, or by hand, comes
            // here without them).
            if (RunContinuationEligibility.DefinitionRefusal(found.Definition, source.AgentName, agentVersion) is { } definitionRefusal)
            {
                throw new TraconException(definitionRefusal);
            }

            var definition = found.Definition!;
            definitionOrigin = found.Origin;

            // The source run recorded the values it was bound with, and the turn continues with the SAME ones.
            var (parameterRefusal, recordedValues) = RunContinuationEligibility.ParameterDecision(
                sourceRunId, source.AgentName, input, definition, parameterFactory);

            if (parameterRefusal is not null)
            {
                throw new TraconException(parameterRefusal);
            }

            parameterValues = recordedValues;

            var invocations = await _runStore.ListToolInvocationsAsync(sourceRunId, cancellationToken).ConfigureAwait(false);
            var playback = new RecordedToolPlayback(invocations, ToolPlaybackMismatchPolicy.RunLive);

            // 🚨 The cache (CompiledAgentCache) is DELIBERATELY skipped, the
            // same reason as RunReplayService: the played-back tools are
            // specific to this call, and caching them would corrupt later
            // normal runs of the same agent.
            Microsoft.Agents.AI.AIAgent compiled;

            if (parameterValues is not null)
            {
                compiled = await compiler
                    .CompileParameterizedAsync(definition, source.Culture, parameterValues, playback.Wrap, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var callable = await compiler.ResolveCallableAgentsAsync(definition, cancellationToken).ConfigureAwait(false);

                compiled = await compiler
                    .CompileAsync(definition, callable, playback.Wrap, source.Culture, cancellationToken)
                    .ConfigureAwait(false);
            }

            agent = Decorate(compiled, ToDescriptor(definition, definitionOrigin));
            session = await sessions.GetOrCreateSessionAsync(agent, sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            // The agent never resolved and RunRecordingAgent never engaged, so
            // the placeholder 'runs' row (Queued) this job's caller opened
            // must be closed here — the same rationale as AgentRunJobHandler.
            await FailQueuedRunAsync(continuationRunId, context.Job.TenantId, exception, cancellationToken)
                .ConfigureAwait(false);

            throw;
        }

        // A continued turn can ask for approval, and nothing
        // but the mailbox can answer it. Session first, approvals second, both
        // before AwaitingApproval is published; a store error on the save is
        // tried again, never the turn.
        var turn = new QueuedTurn(
            sessions, approvalStore, options, approvalOptionsMonitor, webhookPublisher, _clock, logger,
            context, continuationRunId, agent, session);

        try
        {
            await agent.RunAsync(
                input.Messages,
                session,
                new TraconRunOptions
                {
                    RunId = continuationRunId,
                    SessionId = sessionId,
                    AgentVersion = agentVersion,
                    ExperimentId = experimentId,
                    Variant = variant,
                    ContinuedFromRunId = sourceRunId,
                    ParameterValues = parameterValues,
                    Culture = source.Culture,
                    BeforePendingApprovalIsPublished = turn.BeforePendingApprovalIsPublishedAsync,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RunStartRefusedException)
        {
            // The run was cancelled after this job was taken and before the run began; the run is over and so is the job.
            return;
        }

        await turn.SaveSessionAsync(cancellationToken).ConfigureAwait(false);
    }

    private Microsoft.Agents.AI.AIAgent Decorate(Microsoft.Agents.AI.AIAgent agent, AgentDescriptor descriptor)
        => AgentDecoratorPipeline.Apply(agent, descriptor, _decorators);

    // Skill names, callable agents and extensions are zeroed on purpose: a continuation
    // compiles the definition without them (the extension gate above refuses before that).
    // The skill settings stay: without skill names they change nothing.
    private static AgentDescriptor ToDescriptor(AgentDefinition definition, AgentDefinitionOrigin origin)
        => AgentDescriptorProjection.FromDefinition(definition, origin, "continuation") with
        {
            SkillNames = [],
            McpSkills = [],
            ExtensionNames = [],
            CallableAgentNames = [],
        };

    private async ValueTask FailQueuedRunAsync(
        Guid runId,
        string tenantId,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var correlationId = SafeErrorText.NewCorrelationId();

        if (logger is not null && logger.IsEnabled(LogLevel.Error))
        {
            logger.LogError(exception, "Continuation run {RunId} failed. (ref: {CorrelationId})", runId, correlationId);
        }

        try
        {
            await _closure.CloseAsync(
                new RunClosureRequest
                {
                    RunId = runId,
                    TenantId = tenantId,
                    Status = RunStatus.Failed,
                    Error = ClosingRunError.From(exception, correlationId),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception storeException) when (OperationCancellation.IsFailure(storeException, cancellationToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    storeException,
                    "Could not close the continuation run to Failed status: {RunId}.",
                    runId);
            }
        }
    }

    private static (Guid SourceRunId, Guid ContinuationRunId) ParsePayload(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("sourceRunId", out var sourceElement) ||
            sourceElement.ValueKind != JsonValueKind.String ||
            !Guid.TryParse(sourceElement.GetString(), out var sourceRunId))
        {
            throw new TraconException("The RunContinuation job payload must contain a valid 'sourceRunId' field.");
        }

        if (!payload.TryGetProperty("continuationRunId", out var continuationElement) ||
            continuationElement.ValueKind != JsonValueKind.String ||
            !Guid.TryParse(continuationElement.GetString(), out var continuationRunId))
        {
            throw new TraconException("The RunContinuation job payload must contain a valid 'continuationRunId' field.");
        }

        return (sourceRunId, continuationRunId);
    }
}
