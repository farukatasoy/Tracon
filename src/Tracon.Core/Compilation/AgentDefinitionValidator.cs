using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Validates an <see cref="AgentDefinition"/> without saving it or calling a model.
/// </summary>
/// <remarks>
/// <para>
/// Validation is valuable only when it does what the real compilation path,
/// <see cref="AgentDefinitionCompiler"/>, would do. Because the compiler throws
/// on its first error, this type runs every check <strong>independently and in
/// order</strong>, gathers all findings, then calls
/// <see cref="AgentDefinitionCompiler.Compile(AgentDefinition)"/> last to find
/// remaining structural errors, such as reasoning effort or compaction settings.
/// </para>
/// <para>
/// The compiled <see cref="Microsoft.Agents.AI.AIAgent"/> is discarded. No
/// <c>runs</c> row is opened and no token is spent.
/// </para>
/// </remarks>
internal sealed partial class AgentDefinitionValidator : IAgentDefinitionValidator
{
    private readonly IModelProviderRegistry _models;
    private readonly IToolRegistry _tools;
    private readonly AgentSkillCatalog _skills;
    private readonly IAgentCatalog _catalog;
    private readonly AgentDefinitionCompiler _compiler;
    private readonly IOptions<TraconOptions> _options;
    private readonly IMcpToolRefresher? _mcpRefresher;
    private readonly IAgentDefinitionStore? _definitions;
    private readonly DefinitionOverlay? _overlay;

    /// <summary>Initializes an agent-definition validator.</summary>
    /// <param name="models">The model provider registry.</param>
    /// <param name="tools">The tool registry.</param>
    /// <param name="skills">The skill catalog.</param>
    /// <param name="catalog">The agent catalog used to validate the call graph.</param>
    /// <param name="compiler">The actual compiler run when independent validation passes.</param>
    /// <param name="options">
    /// The options that provide <see cref="TraconValidationOptions.McpTimeout"/>.
    /// </param>
    /// <param name="mcpRefresher">
    /// When registered, refreshes the MCP tool list after a missing tool name is
    /// found. When <see langword="null"/>, <c>Tracon.Mcp</c> is not registered
    /// and missing tool names are reported directly as errors.
    /// </param>
    /// <param name="definitions">
    /// The store that keeps stored agents' versions. When <see langword="null"/>, a loop reviewer's
    /// version pin is not looked up and its verdict shape is read from the catalog's current version.
    /// </param>
    /// <param name="lookup">
    /// Finds the definition of a callable agent that a definition source or the code holds; <see langword="null"/>
    /// leaves the call graph with the names the catalog reports for it.
    /// </param>
    /// <exception cref="ArgumentNullException">A required dependency is <see langword="null"/>.</exception>
    public AgentDefinitionValidator(
        IModelProviderRegistry models,
        IToolRegistry tools,
        AgentSkillCatalog skills,
        IAgentCatalog catalog,
        AgentDefinitionCompiler compiler,
        IOptions<TraconOptions> options,
        IMcpToolRefresher? mcpRefresher = null,
        IAgentDefinitionStore? definitions = null,
        AgentDefinitionLookup? lookup = null)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(skills);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentNullException.ThrowIfNull(options);

        _models = models;
        _tools = tools;
        _skills = skills;
        _catalog = catalog;
        _compiler = compiler;
        _options = options;
        _mcpRefresher = mcpRefresher;
        _definitions = definitions;
        Lookup = lookup;
    }

    /// <summary>Gets what finds the definition of an agent the store does not hold; <see langword="null"/> when none was given.</summary>
    internal AgentDefinitionLookup? Lookup { get; }

    // The same validator with the package's agents and skills laid over what the target holds. Every check
    // below reads the catalog, the store and the skill catalog through these fields, so the overlay needs no
    // second copy of any rule.
    private AgentDefinitionValidator(AgentDefinitionValidator source, DefinitionOverlay overlay)
    {
        _models = source._models;
        _tools = source._tools;
        _skills = source._skills;
        _catalog = new OverlayAgentCatalog(overlay, source._catalog);
        _compiler = source._compiler;
        _options = source._options;
        _mcpRefresher = source._mcpRefresher;
        _definitions = source._definitions is null ? null : new OverlayAgentDefinitionStore(overlay, source._definitions);
        Lookup = source.Lookup;
        _overlay = overlay;
    }

    /// <summary>
    /// Validates a definition against what the target holds together with the agents and skills of an import
    /// package, as if the package were already saved. Saves nothing and calls no model.
    /// </summary>
    /// <param name="definition">The definition to validate.</param>
    /// <param name="overlay">The package's agents and skills.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The report containing all findings.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <remarks>
    /// The rules are the ones <see cref="ValidateAsync(AgentDefinition, CancellationToken)"/> applies; only the
    /// state they read changes. A tool of an MCP server the package would create is not in the target's tool
    /// list, so the caller judges those before it asks this method.
    /// </remarks>
    internal ValueTask<AgentValidationReport> ValidateAsync(
        AgentDefinition definition,
        DefinitionOverlay overlay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(overlay);

        return new AgentDefinitionValidator(this, overlay).ValidateAsync(definition, cancellationToken);
    }

    /// <summary>Validates a definition without saving it or calling a model.</summary>
    /// <param name="definition">The definition to validate.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The report containing all findings.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is <see langword="null"/>.</exception>
    public async ValueTask<AgentValidationReport> ValidateAsync(
        AgentDefinition definition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var messages = new List<ValidationMessage>();
        var inconclusive = false;

        var modelClient = await CheckModelAsync(definition, messages, () => inconclusive = true, cancellationToken).ConfigureAwait(false);
        await CheckOutputLimitsAsync(definition, messages, modelClient, cancellationToken).ConfigureAwait(false);
        var responseSchemas = CheckResponseSchemas(definition, messages, cancellationToken);

        await CheckToolsAsync(
            definition,
            messages,
            _options.Value.Validation.McpTimeout,
            () => inconclusive = true,
            cancellationToken).ConfigureAwait(false);

        await CheckSkillsAsync(definition, messages, cancellationToken).ConfigureAwait(false);
        CheckMcpSkills(definition, messages);
        CheckSkillCount(definition, messages);
        CheckSkillSettings(definition, messages);
        await CheckCallGraphAsync(definition, messages, cancellationToken).ConfigureAwait(false);
        CheckSubAgentTools(definition, messages);
        await CheckLoopAsync(definition, messages, cancellationToken).ConfigureAwait(false);
        CheckExtensions(definition, messages);
        CheckConversationMemory(definition, messages);
        CheckOptionSettings(definition, messages);
        CheckWorkspace(definition, messages);
        CheckHostedTools(definition, messages);
        CheckParameterPlaceholders(definition, messages);

        // Compilation is not useful while the outcome is inconclusive. A tool
        // behind an unreachable MCP server cannot resolve in real compilation
        // either, which would replace unknown_tool with a misleading compilation_error.
        if (!HasError(messages) && !inconclusive)
        {
            await CheckStructureAsync(definition, messages, cancellationToken).ConfigureAwait(false);
        }

        return new AgentValidationReport
        {
            Valid = !HasError(messages),
            Inconclusive = inconclusive,
            Messages = messages,
            ResponseSchemas = responseSchemas,
        };
    }

    private static bool HasError(List<ValidationMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Severity == ValidationSeverity.Error)
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask<IChatClient?> CheckModelAsync(
        AgentDefinition definition,
        List<ValidationMessage> messages,
        Action markInconclusive,
        CancellationToken cancellationToken)
    {
        var providers = _models.List();
        var registered = false;

        foreach (var provider in providers)
        {
            if (string.Equals(provider.Name, definition.Model.Provider, StringComparison.OrdinalIgnoreCase))
            {
                registered = true;
                break;
            }
        }

        if (!registered)
        {
            // The checks that need the provider (the sampling fields it accepts, the compilation that builds its client)
            // cannot run in a process that does not register it, so the report is not the whole answer. A host that
            // validates in a process with no provider (a migrator, a script) reads Inconclusive to know that.
            markInconclusive();

            var known = providers.Count == 0
                ? "no provider is registered"
                : string.Join(", ", providers.Select(static provider => provider.Name));

            messages.Add(new ValidationMessage
            {
                Severity = ValidationSeverity.Error,
                Code = ValidationCodes.UnknownModel,
                Message = $"No model provider named '{definition.Model.Provider}' is registered. " +
                          $"Registered providers: {known}.",
                Path = "model.provider",
            });

            return null;
        }

        try
        {
            // This is the same call as the real path (including the
            // requesting tenant's own provider credential and egress policy).
            // It creates the chat client but sends no request. The output-limit check reads the limit from this same
            // client, so it is returned instead of being built a second time.
            return await _models.CreateChatClientAsync(definition.Model, cancellationToken).ConfigureAwait(false);
        }
        catch (TraconException ex)
        {
            messages.Add(new ValidationMessage
            {
                Severity = ValidationSeverity.Error,
                Code = ValidationCodes.InvalidSetting,
                Message = ex.Message,
                Path = "model.providerSettings",
            });

            return null;
        }
    }

    private async ValueTask CheckToolsAsync(
        AgentDefinition definition,
        List<ValidationMessage> messages,
        TimeSpan mcpTimeout,
        Action markInconclusive,
        CancellationToken cancellationToken)
    {
        var missing = FindMissingTools(definition);

        if (missing.Count == 0)
        {
            return;
        }

        if (_mcpRefresher is not null)
        {
            if (await TryRefreshMcpAsync(mcpTimeout, cancellationToken).ConfigureAwait(false))
            {
                missing = FindMissingTools(definition);
            }
            else
            {
                // An unreachable MCP server and a wrong tool name are not the
                // same condition. It is unknown whether remaining names are truly
                // unknown or behind the unreachable server, so unknown_tool is not
                // emitted and the result is marked Inconclusive instead.
                markInconclusive();
                messages.Add(new ValidationMessage
                {
                    Severity = ValidationSeverity.Warning,
                    Code = ValidationCodes.McpUnreachable,
                    Message = "A fresh list could not be fetched from MCP servers for missing tool names " +
                              "(timeout or connection failure). The result is inconclusive.",
                });

                return;
            }
        }

        foreach (var (index, name) in missing)
        {
            messages.Add(new ValidationMessage
            {
                Severity = ValidationSeverity.Error,
                Code = ValidationCodes.UnknownTool,
                Message = $"Agent '{definition.Name}' refers to tool '{name}', but it is not registered " +
                          "in this code.",
                Path = $"toolNames[{index}]",
            });
        }
    }

    private List<(int Index, string Name)> FindMissingTools(AgentDefinition definition)
    {
        List<(int, string)>? missing = null;

        for (var index = 0; index < definition.ToolNames.Count; index++)
        {
            var name = definition.ToolNames[index];

            if (!_compiler.GetHostedTools().Contains(name) && !_tools.TryGet(name, out _))
            {
                (missing ??= []).Add((index, name));
            }
        }

        return missing ?? [];
    }

    private async ValueTask<bool> TryRefreshMcpAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            var outcome = await _mcpRefresher!.RefreshAsync(cts.Token).ConfigureAwait(false);

            // When an MCP server actively refuses a
            // connection, McpToolCatalog does not throw. Its tools disappear from
            // the list and refresh reports success. Only a timeout throws below.
            // Both cases must behave the same; HadUnreachableServers closes the gap.
            return !outcome.HadUnreachableServers;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The MCP transport can throw several exception types, including HTTP
            // and JSON-RPC. The required guarantee is that an unreachable server
            // never breaks validation; it only makes the result Inconclusive.
            return false;
        }
    }

    private async ValueTask CheckSkillsAsync(
        AgentDefinition definition,
        List<ValidationMessage> messages,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < definition.SkillNames.Count; index++)
        {
            var name = definition.SkillNames[index];

            if (!await _skills.ExistsAsync(name, cancellationToken).ConfigureAwait(false) &&
                _overlay?.HasSkill(name) != true)
            {
                messages.Add(new ValidationMessage
                {
                    Severity = ValidationSeverity.Error,
                    Code = ValidationCodes.UnknownSkill,
                    Message = $"Agent '{definition.Name}' refers to skill '{name}', but the skill was not found.",
                    Path = $"skillNames[{index}]",
                });
            }
        }
    }

    private async ValueTask CheckCallGraphAsync(
        AgentDefinition definition,
        List<ValidationMessage> messages,
        CancellationToken cancellationToken)
    {
        if (definition.CallableAgents.Count == 0)
        {
            return;
        }

        var descriptors = await _catalog.ListAsync(cancellationToken).ConfigureAwait(false);

        if (await AgentCallGraph
            .ValidateAsync(definition.Name, definition.CallableAgents, descriptors, _definitions, Lookup, cancellationToken)
            .ConfigureAwait(false) is { } problem)
        {
            messages.Add(new ValidationMessage
            {
                Severity = ValidationSeverity.Error,
                Code = problem.Code,
                Message = problem.Message,
                Path = "callableAgents",
            });
        }

        // Each pin and each repeated name is its own finding, with the path of the entry that causes it.
        foreach (var pin in await CallableAgentPins
            .FindProblemsAsync(definition.Name, definition.CallableAgents, descriptors, _definitions, cancellationToken)
            .ConfigureAwait(false))
        {
            messages.Add(new ValidationMessage
            {
                Severity = ValidationSeverity.Error,
                Code = pin.Code,
                Message = pin.Message,
                Path = pin.Path,
            });
        }
    }

    private async ValueTask CheckStructureAsync(
        AgentDefinition definition,
        List<ValidationMessage> messages,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_overlay is null)
            {
                var callable = await _compiler.ResolveCallableAgentsAsync(definition, cancellationToken).ConfigureAwait(false);

                _ = await _compiler.CompileAsync(definition, callable, culture: null, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // _catalog and _definitions are the overlay adapters here: the callable agents and the shared
                // instructions block of a package agent resolve from the package.
                var callable = await _compiler
                    .ResolveCallableAgentsAgainstAsync(definition, _catalog, _definitions, cancellationToken)
                    .ConfigureAwait(false);

                _ = await _compiler.CompileForOverlayAsync(definition, callable, _definitions, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (TraconException ex) when (ex is TraconCompilationException or TraconTenantProviderRefusedException)
        {
            messages.Add(new ValidationMessage
            {
                Severity = ValidationSeverity.Error,
                Code = ValidationCodes.CompilationError,
                Message = ex.Message,
            });
        }
    }
}
