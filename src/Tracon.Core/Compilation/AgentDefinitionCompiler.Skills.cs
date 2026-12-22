using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// Skill provider production: database and disk sources, the named-skill filter,
/// deduplication, and tenant-isolated caching, chained by Microsoft Agent
/// Framework's own <see cref="AgentSkillsProviderBuilder"/>.
/// </summary>
public sealed partial class AgentDefinitionCompiler
{
    // A definition uses the skill chain when it names a local skill or a skill of an MCP server.
    private static bool UsesSkills(AgentDefinition definition)
        => definition.SkillNames.Count > 0 || definition.McpSkills.Count > 0;

    /// <summary>Builds the provider for the skills a definition names, for a plain agent and a harness agent alike.</summary>
    /// <remarks>
    /// <para>
    /// One chain serves both agent types. The builder orders it: the sources,
    /// then the cache, then the filter, then deduplication. The cache holds the
    /// sources' combined list and the filter runs on every call.
    /// </para>
    /// <para>
    /// The database source is added first, then the disk source, which only exists
    /// when a root is defined via <c>UseSkillScripts</c>, then the source of the remote
    /// MCP skills. Order matters: if a skill with the same name exists in two of them,
    /// deduplication keeps the first, the database record, and tenant isolation is not
    /// broken. The filter admits a remote skill by <see cref="AgentDefinition.McpSkills"/>
    /// only and every other skill by <see cref="AgentDefinition.SkillNames"/> only.
    /// </para>
    /// <para>
    /// The cache is keyed by tenant. Without a key Microsoft Agent Framework shares one
    /// list across every caller of the provider, and the database source's list
    /// depends on the tenant. A remote list must not be kept for the life of the agent
    /// (the server may be unreachable at the first run, or change the skill later), so
    /// with remote skills only the local sources are cached here and the remote source
    /// keeps its own list for <c>TraconMcpOptions.RefreshInterval</c>.
    /// </para>
    /// </remarks>
    /// <exception cref="TraconCompilationException">
    /// The skill catalog is not registered, a remote skill reference breaks a rule, or the definition names remote
    /// skills without the <c>Tracon.Mcp</c> package.
    /// </exception>
    private AgentSkillsProvider CreateSkillsProvider(AgentDefinition definition)
    {
        if (_skills is null)
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' uses skills, but the skill catalog is not registered.")
            {
                AgentName = definition.Name,
            };
        }

        var builder = new AgentSkillsProviderBuilder();

        if (_loggerFactory is not null)
        {
            builder.UseLoggerFactory(_loggerFactory);
        }

        var tenant = _skills;

        if (definition.McpSkills.Count == 0)
        {
            foreach (var source in CreateLocalSkillSources(definition, tenant))
            {
                builder.UseSource(source);
            }

            builder.UseCachingOptions(options => options.CacheIsolationKeySelector = _ => tenant.TenantId);
        }
        else
        {
            AddRemoteSkillSources(builder, definition, tenant);
        }

        return builder
            .UseOptions(options =>
            {
                // Microsoft Agent Framework wraps all three skill tools for approval. The
                // definition may turn off the two that only read text. The script tool
                // runs code, so no member of the definition reaches it: it always asks.
                var disableReadApproval = definition.Skills is { DisableReadApproval: true };
                options.DisableLoadSkillApproval = disableReadApproval;
                options.DisableReadSkillResourceApproval = disableReadApproval;
                options.DisableRunSkillScriptApproval = false;

                // The text passed DefinitionOptionRules: it holds the placeholder the framework requires.
                if (definition.Skills?.InstructionPrompt is { } instructionPrompt)
                {
                    options.SkillsInstructionPrompt = instructionPrompt;
                }
            })
            .UseFilter((skill, _) => IsNamed(definition, skill))
            .Build();
    }

    private IEnumerable<AgentSkillsSource> CreateLocalSkillSources(AgentDefinition definition, AgentSkillCatalog catalog)
    {
        yield return new TraconSkillsSource(catalog, definition, _scripts);

        if (_scripts?.CreateFileSource() is { } fileSource)
        {
            yield return new DiskSkillsBehindRecordsSource(fileSource, catalog);
        }
    }

    private void AddRemoteSkillSources(AgentSkillsProviderBuilder builder, AgentDefinition definition, AgentSkillCatalog catalog)
    {
        if (McpSkillRules.Check(definition) is [var problem, ..])
        {
            throw new TraconCompilationException(problem.Message) { AgentName = definition.Name };
        }

        if (_mcpSkills is null)
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' uses a skill of an MCP server, but the Tracon.Mcp package " +
                "is not registered (UseMcp() was not called).")
            {
                AgentName = definition.Name,
            };
        }

        // Without local names the store and disk sources have nothing to offer the filter.
        if (definition.SkillNames.Count > 0)
        {
            builder.UseSource(new CachingAgentSkillsSource(
                new AggregatingAgentSkillsSource(CreateLocalSkillSources(definition, catalog)),
                new CachingAgentSkillsSourceOptions { CacheIsolationKeySelector = _ => catalog.TenantId }));
        }

        builder.DisableCaching().UseSource(_mcpSkills.Create(definition.McpSkills, () => catalog.TenantId));
    }

    private static bool IsNamed(AgentDefinition definition, AgentSkill skill)
    {
        if (skill is not McpSkill remote)
        {
            return definition.SkillNames.Contains(skill.Frontmatter.Name, StringComparer.Ordinal);
        }

        return definition.McpSkills.Any(reference =>
            string.Equals(reference.Server, remote.Server, StringComparison.Ordinal)
            && string.Equals(reference.Name, remote.Frontmatter.Name, StringComparison.Ordinal));
    }
}
