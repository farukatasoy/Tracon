using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The checks of the framework provider settings a definition tunes, and of the tool names a hosted tool
/// search defers.
/// </summary>
public sealed partial class AgentDefinitionCompiler
{
    /// <summary>Stops the compilation of a definition that sets a setting which cannot take effect.</summary>
    /// <exception cref="TraconCompilationException">A rule of <see cref="DefinitionOptionRules"/> is broken.</exception>
    private static void ThrowOnOptionProblems(AgentDefinition definition)
    {
        if (DefinitionOptionRules.FindProblems(definition) is { Count: > 0 } problems)
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' has settings that cannot take effect: " +
                string.Join(" ", problems.Select(static problem => problem.Message)))
            {
                AgentName = definition.Name,
            };
        }
    }

    /// <summary>
    /// Throws when a hosted tool search cannot work: it defers a tool the agent does not have (the adapter ignores
    /// such a name, so the tool it was meant for would reach the model in full without a word), or it defers no
    /// tool at all (the provider refuses the request).
    /// </summary>
    /// <param name="definition">The definition.</param>
    /// <param name="tools">The tools of the chat options.</param>
    /// <param name="hasBackgroundAgents">Whether the background task tools are offered.</param>
    /// <exception cref="TraconCompilationException">A tool search of the agent cannot work.</exception>
    private static void ThrowOnUnusableToolSearch(AgentDefinition definition, List<AITool> tools, bool hasBackgroundAgents)
    {
        foreach (var tool in tools)
        {
            if (!ToolSearchTools.IsToolSearch(tool))
            {
                continue;
            }

            var deferred = ToolSearchTools.DeferredNames(tool);
            var offered = FunctionToolNames(definition, tools, hasBackgroundAgents);
            var unknown = deferred?.Where(name => !offered.Contains(name)).ToList() ?? [];

            if (unknown.Count > 0)
            {
                throw new TraconCompilationException(
                    $"Agent '{definition.Name}' selects a tool search that defers {string.Join(", ", unknown.Select(static name => $"'{name}'"))}, " +
                    "but the agent has no function tool of that name. Its function tools: " +
                    $"{(offered.Count == 0 ? "none" : string.Join(", ", offered.Order(StringComparer.Ordinal)))}.")
                {
                    AgentName = definition.Name,
                };
            }

            // A tool an agent extension adds is not known here, so an agent with extensions is left to the provider.
            if ((deferred?.Count ?? offered.Count) == 0 && definition.ExtensionNames.Count == 0)
            {
                throw new TraconCompilationException(
                    $"Agent '{definition.Name}' selects a tool search, but no function tool would be deferred. The provider " +
                    "refuses such a request: give the agent a function tool for the search to load, or remove the tool search.")
                {
                    AgentName = definition.Name,
                };
            }
        }
    }

    // Every function tool a model request of this agent can carry that the definition decides: the chat options'
    // own tools and the tools of the providers the definition turns on. A tool an agent extension adds while a run
    // is built is not known here, so a tool search cannot name it.
    private static HashSet<string> FunctionToolNames(AgentDefinition definition, List<AITool> tools, bool hasBackgroundAgents)
    {
        var names = new HashSet<string>(
            tools.OfType<AIFunctionDeclaration>().Select(static function => function.Name),
            StringComparer.Ordinal);

        names.UnionWith(SubAgentToolNames.FrameworkProviderTools(definition).Select(static tool => tool.Name));

        if (hasBackgroundAgents)
        {
            names.UnionWith(SubAgentToolNames.BackgroundAgentToolNames);
        }

        if (definition.Workspace is { Enabled: true })
        {
            names.UnionWith(SessionWorkspaceProvider.ToolNames);
        }

        if (definition.Memory is { EnableConversationMemory: true, ConversationMemorySearch: ConversationMemorySearch.OnDemand })
        {
            names.Add(ConversationMemoryScopeProvider.SearchToolName);
        }

        if (definition.Memory is { EnableTextSearch: true, TextSearchTime: TextSearchTime.OnDemand })
        {
            names.Add(GovernedTextSearchProvider.SearchToolName);
        }

        return names;
    }
}
