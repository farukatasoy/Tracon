using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Makes a recorded run re-runnable with the same input under modified
/// conditions.
/// </summary>
/// <remarks>
/// <para>
/// The service does <strong>not start</strong> the run; it only prepares it.
/// This lets the caller use the same plan on a streaming, non-streaming, or
/// queued path, and every failure condition is known before the
/// response starts.
/// </para>
/// <para>
/// <strong>Replay is sessionless.</strong> If the source run belongs to a
/// session, its input is only the messages from <em>that turn</em>; history
/// is injected by <c>ChatHistoryProvider</c> and is not part of the recorded
/// input. Running the replay in the same session would write into the
/// source's conversation (append-only); that is why a replay is
/// always a new, sessionless run. To restart a multi-turn conversation from
/// the beginning, use branching (<see cref="IConversationBranchStore"/>).
/// </para>
/// </remarks>
internal sealed class RunReplayService
{
    private readonly IRunStore _runs;
    private readonly IRunInputStore _inputs;
    private readonly IAgentDefinitionStore _definitions;
    private readonly IAgentCatalog _catalog;
    private readonly AgentDefinitionCompiler _compiler;
    private readonly IToolRegistry _tools;
    private readonly IAgentDecorator[] _decorators;
    private readonly ITenantContext _tenantContext;
    private readonly ParameterizedAgentFactory? _parameterFactory;

    /// <summary>Creates a new replay service.</summary>
    /// <param name="runs">The run store.</param>
    /// <param name="inputs">The input store.</param>
    /// <param name="definitions">The agent definition store.</param>
    /// <param name="catalog">The agent catalog.</param>
    /// <param name="compiler">The definition compiler.</param>
    /// <param name="tools">The tool registry. The approval-required tool check is read from here.</param>
    /// <param name="decorators">The wrappers to apply to the resolved agent.</param>
    /// <param name="tenantContext">The tenant context.</param>
    /// <param name="parameterFactory">
    /// Decides the values a replay is bound with. When <see langword="null"/>, an
    /// agent that declares parameters cannot be replayed.
    /// </param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public RunReplayService(
        IRunStore runs,
        IRunInputStore inputs,
        IAgentDefinitionStore definitions,
        IAgentCatalog catalog,
        AgentDefinitionCompiler compiler,
        IToolRegistry tools,
        IEnumerable<IAgentDecorator> decorators,
        ITenantContext tenantContext,
        ParameterizedAgentFactory? parameterFactory = null)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(decorators);
        ArgumentNullException.ThrowIfNull(tenantContext);

        _runs = runs;
        _inputs = inputs;
        _definitions = definitions;
        _catalog = catalog;
        _compiler = compiler;
        _tools = tools;

        // The order is the SAME as CompositeAgentCatalog: the decorator with
        // the larger Order is applied first, so the recording wrapper
        // (Order = 0) ends up outermost.
        _decorators = [.. decorators.OrderByDescending(static decorator => decorator.Order)];
        _tenantContext = tenantContext;
        _parameterFactory = parameterFactory;
    }

    /// <summary>Prepares a replay.</summary>
    /// <param name="runId">The identity of the source run.</param>
    /// <param name="request">The conditions to modify.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The preparation result.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public async ValueTask<RunReplayPreparation> PrepareAsync(
        Guid runId,
        RunReplayRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var source = await _runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        // "Not found" and "belongs to a different tenant" give the SAME
        // result; a distinct response would leak existence.
        if (source is null || !string.Equals(source.TenantId, _tenantContext.TenantId, StringComparison.Ordinal))
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.RunNotFound,
                $"There is no run with id '{runId}'.");
        }

        // A workflow run is continued from its checkpoints, never replayed. Its
        // run_inputs row (parameter values only, no message) would otherwise
        // read as "no recorded input" below, which points at the wrong cause.
        if (source.Kind == RunKind.Workflow)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.NotSupported,
                $"Run '{runId}' is a workflow run. A workflow run is continued from its checkpoints " +
                "(POST /api/workflows/runs/{runId}/resume), not replayed.");
        }

        // A step run is the host's own code: there is no input to run again.
        if (source.Kind == RunKind.Step)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.NotSupported,
                $"Run '{runId}' is a step run of the host's own code. It records no input and cannot be replayed.");
        }

        var input = await _inputs
            .GetAsync(_tenantContext.TenantId, runId, cancellationToken)
            .ConfigureAwait(false);

        if (input is null || input.Messages.Count == 0)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.InputNotFound,
                $"Run '{runId}' has no recorded input. It may have started while input recording " +
                "was disabled (run input recording is off), or been deleted by " +
                "a retention policy; this run cannot be replayed.");
        }

        var found = await ResolveDefinitionAsync(source.AgentName, request.AgentVersion, cancellationToken)
            .ConfigureAwait(false);
        var definition = found.Definition;

        if (definition is null)
        {
            return await PrepareFromCatalogAsync(source, request, input, cancellationToken).ConfigureAwait(false);
        }

        if (request.ToolMode == ReplayToolMode.LiveTools && FindApprovalTool(definition.ToolNames) is { } approvalTool)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.ApprovalRequired,
                $"Agent '{definition.Name}' carries the tool '{approvalTool}', which requires approval, " +
                "and cannot run in 'LiveTools' mode. A replay may start in the background; the approval " +
                "request would find no client to answer it at that moment (the same limit applies to " +
                "sub-agents). Use 'ReplayTools' or 'NoTools'.");
        }

        if (FindClientTool(definition.ToolNames) is { } clientTool)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.ClientToolNotReplayable,
                $"Agent '{definition.Name}' carries the client-side tool '{clientTool}' (AddClientTool). " +
                "Its body runs in the caller's browser, not on the server, and no call to it was " +
                "recorded — there is no result to play back and no client waiting to answer it live. " +
                "This run cannot be replayed in any tool mode.");
        }

        var effective = ApplyOverrides(definition, request);

        // The replay is bound with the values the source run recorded, the
        // request's overrides laid over them, checked against the schema of the
        // version the replay runs.
        var values = DecideValues(definition, source.Id, input, request);

        if (values.Failure is { } valuesFailure)
        {
            return valuesFailure;
        }

        var playback = request.ToolMode == ReplayToolMode.ReplayTools
            ? new RecordedToolPlayback(
                await _runs.ListToolInvocationsAsync(runId, cancellationToken).ConfigureAwait(false))
            : null;

        // 🚨 The cache (CompiledAgentCache) is DELIBERATELY skipped: the
        // overridden model and played-back tools are specific to this call;
        // letting them enter the cache would also corrupt later normal runs.
        // The async overload is used so a replay honors the run's own
        // tenant's provider credential and egress policy the same
        // way the original run did, instead of silently falling back to the
        // global setup-time credential.
        AIAgent agent;

        if (values.Values is not null)
        {
            agent = await _compiler
                .CompileParameterizedAsync(
                    effective,
                    source.Culture,
                    values.Values,
                    playback is null ? null : playback.Wrap,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var callable = await _compiler
                .ResolveCallableAgentsAsync(effective, cancellationToken)
                .ConfigureAwait(false);

            agent = await _compiler
                .CompileAsync(effective, callable, playback is null ? null : playback.Wrap, source.Culture, cancellationToken)
                .ConfigureAwait(false);
        }

        if (UnboundParameters(agent, definition.Name) is { } unbound)
        {
            return unbound;
        }

        // 🚨 The guard sits INSIDE the decorators; the rationale is in the
        // note on ReplayMismatchGuard (the exception must land in the
        // recording wrapper's catch block).
        if (playback is not null)
        {
            agent = new ReplayMismatchGuard(agent, playback);
        }

        return RunReplayPreparation.Ready(
            Decorate(agent, ToDescriptor(effective, found.Origin)),
            input.Messages,
            source,
            effective.Version,
            effective.Model.Model,
            values.Values);
    }

    /// <summary>
    /// Decides the values a replay is bound with, or the refusal that says why
    /// it cannot be.
    /// </summary>
    private (IReadOnlyDictionary<string, string>? Values, RunReplayPreparation? Failure) DecideValues(
        AgentDefinition definition,
        Guid sourceRunId,
        RunInputRecord input,
        RunReplayRequest request)
    {
        if (definition.Parameters.Count == 0 && request.Parameters is not { Count: > 0 })
        {
            return (null, null);
        }

        var decided = _parameterFactory?.ResolveRecorded(definition.Parameters, input.Parameters, request.Parameters)
            ?? new RecordedValues(null, RecordedValuesProblem.NotRecorded, null);

        return decided.Problem switch
        {
            RecordedValuesProblem.None => (decided.Values, null),
            RecordedValuesProblem.NotRecorded => (null, RunReplayPreparation.Failed(
                RunReplayOutcome.NotSupported,
                $"Agent '{definition.Name}' declares parameters, and run '{sourceRunId}' did not record the values " +
                "it was bound with (run input recording was off, the run predates parameter " +
                "recording, or it came from an entry point that carries no values, such as the OpenAI-compatible " +
                "endpoints, MCP, A2A or voice). A replay on the defaults would run with different instructions " +
                "from the source run's, so this run cannot be replayed.")),
            _ => (null, RunReplayPreparation.Failed(
                RunReplayOutcome.NotSupported,
                $"The parameter values for the replay of run '{sourceRunId}' are not valid for agent " +
                $"'{definition.Name}' version {definition.Version}. {decided.Detail}")),
        };
    }

    /// <summary>
    /// Builds a plan for an agent (code-defined) that has no counterpart in
    /// the definition store.
    /// </summary>
    /// <remarks>
    /// A code-defined agent has no <see cref="AgentDefinition"/>
    /// counterpart; there is also no definition to recompile for model
    /// override or tool substitution. Silently falling back to
    /// <see cref="ReplayToolMode.LiveTools"/> would violate the no-surprises rule — the user
    /// would believe no side effect was produced. So the request is
    /// explicitly rejected instead.
    /// </remarks>
    private async ValueTask<RunReplayPreparation> PrepareFromCatalogAsync(
        RunRecord source,
        RunReplayRequest request,
        RunInputRecord input,
        CancellationToken cancellationToken)
    {
        if (request.AgentVersion is not null)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.NotSupported,
                $"Agent '{source.AgentName}' has no version {request.AgentVersion}. " +
                "Code-defined agents have no version history.");
        }

        if (request.ModelId is not null || request.ToolMode != ReplayToolMode.LiveTools)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.NotSupported,
                $"Agent '{source.AgentName}' has no persistent definition (code-defined or deleted). " +
                "Model overrides and 'NoTools'/'ReplayTools' modes require recompiling the definition. " +
                "This agent can only be replayed with 'toolMode: LiveTools' and no override — tools " +
                "ACTUALLY run and produce side effects.");
        }

        var agent = await _catalog
            .ResolveAsync(source.AgentName, new AgentResolveOptions { Culture = source.Culture }, cancellationToken)
            .ConfigureAwait(false);

        if (agent is null)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.NotSupported,
                $"There is no longer an agent named '{source.AgentName}'; the run cannot be replayed.");
        }

        // A code-defined agent carries no AgentDefinition (the check above
        // already rejected every mode except LiveTools), but the same
        // approval-tool protection is still needed here: otherwise a
        // code-defined agent carrying a tool that requires approval would,
        // unlike a DB-defined one, silently end in "nothing happened" with
        // no 409. Tool names are read from the catalog
        // descriptor (the same data that also feeds the UI's agent list),
        // not from AgentDefinition.
        var descriptors = await _catalog.ListAsync(cancellationToken).ConfigureAwait(false);
        var descriptor = descriptors.FirstOrDefault(
            candidate => string.Equals(candidate.Name, source.AgentName, StringComparison.Ordinal));

        if (descriptor is not null && FindApprovalTool(descriptor.ToolNames) is { } approvalTool)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.ApprovalRequired,
                $"Agent '{source.AgentName}' carries the tool '{approvalTool}', which requires approval, " +
                "and cannot run in 'LiveTools' mode. A replay may start in the background; the approval " +
                "request would find no client to answer it at that moment (the same limit applies to " +
                "sub-agents). This agent has no persistent definition (code-defined or deleted), so " +
                "'ReplayTools'/'NoTools' are not available either — this run cannot be replayed.");
        }

        if (descriptor is not null && FindClientTool(descriptor.ToolNames) is { } clientTool)
        {
            return RunReplayPreparation.Failed(
                RunReplayOutcome.ClientToolNotReplayable,
                $"Agent '{source.AgentName}' carries the client-side tool '{clientTool}' (AddClientTool). " +
                "Its body runs in the caller's browser, not on the server, and no call to it was " +
                "recorded — there is no result to play back and no client waiting to answer it live. " +
                "This run cannot be replayed in any tool mode.");
        }

        IReadOnlyDictionary<string, string>? catalogValues = null;

        // A code-defined agent that declares parameters replays with the
        // recorded values too. The catalog's own copy bound the defaults, so the
        // agent is rebuilt with the recorded ones - through the same factory, which
        // applies the decorator chain the catalog would have.
        if (agent.GetService<UnboundParameterGuard>() is not null && _parameterFactory is { } factory)
        {
            var found = await factory
                .FindAsync(source.AgentName, version: null, cancellationToken)
                .ConfigureAwait(false);

            found.ThrowIfSourceFailed();

            if (found.Definition is { Parameters.Count: > 0 } codeDefinition)
            {
                var decided = DecideValues(codeDefinition, source.Id, input, request);

                if (decided.Failure is { } failure)
                {
                    return failure;
                }

                agent = await factory
                    .CompileAsync(found, source.Culture, decided.Values, cancellationToken)
                    .ConfigureAwait(false);
                catalogValues = decided.Values;

                return RunReplayPreparation.Ready(agent, input.Messages, source, agentVersion: null, modelId: source.ModelId, catalogValues);
            }
        }

        if (UnboundParameters(agent, source.AgentName) is { } unbound)
        {
            return unbound;
        }

        // The catalog applies its own wrappers; wrapping a second time would
        // record the run twice.
        return RunReplayPreparation.Ready(agent, input.Messages, source, agentVersion: null, modelId: source.ModelId);
    }

    /// <summary>
    /// Refuses a replay of an agent that declares parameters when no values could
    /// be decided for it. Reached only by a
    /// path that never decided any: a host without the parameter factory, or a
    /// catalog agent the lookup cannot see a definition for.
    /// </summary>
    private static RunReplayPreparation? UnboundParameters(AIAgent agent, string agentName)
        => agent.GetService<UnboundParameterGuard>() is not null
            ? RunReplayPreparation.Failed(
                RunReplayOutcome.NotSupported,
                $"Agent '{agentName}' declares parameters, and a replay does not carry the source run's " +
                "parameter values; it would run with different instructions. This run cannot be replayed.")
            : null;

    /// <summary>
    /// Reads the definition the replay compiles: the one the catalog would run for the name, so a source that outranks
    /// the store is replayed from its own definition and never from an older stored copy of the same name.
    /// </summary>
    private ValueTask<FoundDefinition> ResolveDefinitionAsync(
        string agentName,
        int? version,
        CancellationToken cancellationToken)
        => CompilableDefinitionReader.ReadAsync(_definitions, _parameterFactory, agentName, version, cancellationToken);

    /// <summary>
    /// Applies the request's overrides to a definition.
    /// </summary>
    /// <remarks>
    /// In <see cref="ReplayToolMode.NoTools"/> and
    /// <see cref="ReplayToolMode.ReplayTools"/> modes, the skill,
    /// callable-sub-agent and agent-extension surfaces are also
    /// <strong>disabled</strong>. All three can expose tools through an
    /// <c>AIContextProvider</c> and do not go
    /// through the tool wrapping; if left open, a skill script would run and
    /// a sub-agent would spend a real model call (and real money) — breaking
    /// the "no tool actually runs" promise. A hosted tool is the fourth: the provider runs
    /// it inside the model call and the replay transform cannot reach it, so a web search would run
    /// and bill again. Its name leaves the tool list in both modes, and so does the harness's own
    /// web search (<c>HarnessSettings.EnableWebSearch</c>), which is the same hosted tool without a name.
    /// </remarks>
    private AgentDefinition ApplyOverrides(AgentDefinition definition, RunReplayRequest request)
    {
        var effective = definition;

        if (request.ModelId is { Length: > 0 } modelId)
        {
            effective = AgentModelOverride.Apply(effective, modelId);
        }

        if (request.ToolMode != ReplayToolMode.LiveTools)
        {
            effective = effective with { SkillNames = [], McpSkills = [], CallableAgents = [], ExtensionNames = [] };

            var hostedTools = _compiler.GetHostedTools();

            if (hostedTools.Selected(effective).Count > 0)
            {
                effective = effective with { ToolNames = [.. effective.ToolNames.Where(name => !hostedTools.Contains(name))] };
            }

            if (effective.Harness is { EnableWebSearch: true } harness)
            {
                effective = effective with { Harness = harness with { EnableWebSearch = false } };
            }
        }

        if (request.ToolMode == ReplayToolMode.NoTools)
        {
            effective = effective with { ToolNames = [] };
        }

        return effective;
    }

    private string? FindApprovalTool(IReadOnlyList<string> toolNames)
    {
        if (toolNames.Count == 0)
        {
            return null;
        }

        foreach (var descriptor in _tools.List())
        {
            if (descriptor.RequiresApproval &&
                toolNames.Contains(descriptor.Name, StringComparer.Ordinal))
            {
                return descriptor.Name;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the first client-side tool (<c>AddClientTool</c>) among the
    /// given names, or <see langword="null"/> if none carries one.
    /// </summary>
    /// <remarks>
    /// A client-side tool has no server-side body and its result is never
    /// recorded — no replay mode can answer a call to it.
    /// </remarks>
    private string? FindClientTool(IReadOnlyList<string> toolNames)
    {
        if (toolNames.Count == 0)
        {
            return null;
        }

        foreach (var descriptor in _tools.List())
        {
            if (descriptor.RunsOnClient &&
                toolNames.Contains(descriptor.Name, StringComparer.Ordinal))
            {
                return descriptor.Name;
            }
        }

        return null;
    }

    private AIAgent Decorate(AIAgent agent, AgentDescriptor descriptor)
        => AgentDecoratorPipeline.Apply(agent, descriptor, _decorators);

    private static AgentDescriptor ToDescriptor(AgentDefinition definition, AgentDefinitionOrigin origin)
        => AgentDescriptorProjection.FromDefinition(definition, origin, "replay");
}

/// <summary>Represents the outcome of a replay preparation.</summary>
internal enum RunReplayOutcome
{
    /// <summary>The plan is ready.</summary>
    Ready = 0,

    /// <summary>The source run does not exist or belongs to a different tenant.</summary>
    RunNotFound = 1,

    /// <summary>The source run has no recorded input.</summary>
    InputNotFound = 2,

    /// <summary>The requested conditions cannot be applied to this agent.</summary>
    NotSupported = 3,

    /// <summary>A tool that requires approval cannot run with <see cref="ReplayToolMode.LiveTools"/>.</summary>
    ApprovalRequired = 4,

    /// <summary>
    /// The agent carries a client-side tool (<c>AddClientTool</c>). The tool
    /// has no server-side body and no recorded result, so no replay mode can
    /// answer a call to it.
    /// </summary>
    ClientToolNotReplayable = 5,
}

/// <summary>Represents a prepared replay plan.</summary>
internal sealed record RunReplayPreparation
{
    private RunReplayPreparation()
    {
    }

    /// <summary>Gets the outcome of the preparation.</summary>
    public required RunReplayOutcome Outcome { get; init; }

    /// <summary>Gets the human-readable reason for a failure. Empty when <see cref="RunReplayOutcome.Ready"/>.</summary>
    public string? Detail { get; init; }

    /// <summary>Gets the agent to run.</summary>
    public AIAgent? Agent { get; init; }

    /// <summary>Gets the recorded input of the source run.</summary>
    public IReadOnlyList<ChatMessage> Messages { get; init; } = [];

    /// <summary>Gets the source run.</summary>
    public RunRecord? SourceRun { get; init; }

    /// <summary>Gets the definition version to use in the replay. <see langword="null"/> for a code-defined agent.</summary>
    public int? AgentVersion { get; init; }

    /// <summary>Gets the model to use in the replay. <see langword="null"/> if unknown.</summary>
    public string? ModelId { get; init; }

    /// <summary>
    /// Gets the parameter values the replay is bound with.
    /// <see langword="null"/> when the agent declares none.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ParameterValues { get; init; }

    /// <summary>Produces a failed preparation.</summary>
    /// <param name="outcome">The outcome.</param>
    /// <param name="detail">The reason.</param>
    /// <returns>The preparation.</returns>
    public static RunReplayPreparation Failed(RunReplayOutcome outcome, string detail)
        => new() { Outcome = outcome, Detail = detail };

    /// <summary>Produces a ready plan.</summary>
    /// <param name="agent">The agent to run.</param>
    /// <param name="messages">The recorded input.</param>
    /// <param name="sourceRun">The source run.</param>
    /// <param name="agentVersion">The definition version to use.</param>
    /// <param name="modelId">The model to use.</param>
    /// <param name="parameterValues">The values the replay is bound with, if its agent declares parameters.</param>
    /// <returns>The preparation.</returns>
    public static RunReplayPreparation Ready(
        AIAgent agent,
        IReadOnlyList<ChatMessage> messages,
        RunRecord sourceRun,
        int? agentVersion,
        string? modelId,
        IReadOnlyDictionary<string, string>? parameterValues = null)
        => new()
        {
            Outcome = RunReplayOutcome.Ready,
            Agent = agent,
            Messages = messages,
            SourceRun = sourceRun,
            AgentVersion = agentVersion,
            ModelId = modelId,
            ParameterValues = parameterValues,
        };
}
