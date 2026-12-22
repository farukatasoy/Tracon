using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// The skills a definition names on the running tenant's MCP servers, as Microsoft Agent Framework's skill
/// source.
/// </summary>
/// <remarks>
/// <para>
/// A server that is not connected, does not declare the Skills extension or cannot be listed offers nothing and
/// the run goes on, with a warning, as an unreachable server's tools drop out of the tool list. A skill the
/// server does not publish, or publishes twice under one name, is not offered either. A skill that fails a check
/// (a dynamic manifest, a pin that does not match, a name or description that is not a valid skill's) is refused
/// and written to the audit trail.
/// </para>
/// <para>
/// For a pinned skill the advertised description is checked against the pinned <c>SKILL.md</c>: the description
/// reaches the model without an approval, and the pin covers the file, not what the list says about it.
/// </para>
/// </remarks>
internal sealed class McpSkillsSource : AgentSkillsSource
{
    private readonly IReadOnlyList<McpSkillReference> _references;
    private readonly Func<string> _tenantId;
    private readonly Func<string, string, McpSkillServer?> _servers;
    private readonly McpSkillAudit _audit;
    private readonly ILogger _logger;

    /// <summary>Creates the source.</summary>
    /// <param name="references">The definition's references.</param>
    /// <param name="tenantId">The tenant whose servers are read.</param>
    /// <param name="servers">A tenant's server by name; <see langword="null"/> when it is not connected.</param>
    /// <param name="audit">Where a refusal is recorded.</param>
    /// <param name="logger">Where a skill that is not offered is reported.</param>
    public McpSkillsSource(
        IReadOnlyList<McpSkillReference> references,
        Func<string> tenantId,
        Func<string, string, McpSkillServer?> servers,
        McpSkillAudit audit,
        ILogger logger)
    {
        _references = references;
        _tenantId = tenantId;
        _servers = servers;
        _audit = audit;
        _logger = logger;
    }

    /// <inheritdoc />
    public override async Task<IList<AgentSkill>> GetSkillsAsync(
        AgentSkillsSourceContext context,
        CancellationToken cancellationToken = default)
    {
        var tenantId = _tenantId();

        // Side by side: a server that does not answer costs the run its one time limit, not one for each server.
        var offered = await Task.WhenAll(_references
                .GroupBy(static reference => reference.Server, StringComparer.Ordinal)
                .Select(group => OfferFromAsync(tenantId, group.Key, [.. group], cancellationToken)))
            .ConfigureAwait(false);

        return [.. offered.SelectMany(static skills => skills)];
    }

    private async Task<IReadOnlyList<AgentSkill>> OfferFromAsync(
        string tenantId,
        string serverName,
        IReadOnlyList<McpSkillReference> references,
        CancellationToken cancellationToken)
    {
        var skills = new List<AgentSkill>(references.Count);
        var server = _servers(tenantId, serverName);

        if (server is null)
        {
            _logger.LogWarning(
                "MCP server '{ServerName}' is not connected (not registered, disabled or unreachable); its " +
                "skills are not offered to this run.",
                serverName);

            return skills;
        }

        if (!server.SupportsSkills)
        {
            _logger.LogWarning(
                "MCP server '{ServerName}' does not declare the Skills extension; no skill of it is offered.",
                serverName);

            return skills;
        }

        IReadOnlyList<McpSkillManifest> listed;

        try
        {
            listed = await server.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            _logger.LogWarning(
                exception,
                "Could not list the skills of MCP server '{ServerName}'; they are not offered to this run.",
                serverName);

            return skills;
        }

        foreach (var reference in references)
        {
            if (await OfferAsync(server, listed, reference, tenantId, cancellationToken).ConfigureAwait(false) is { } skill)
            {
                skills.Add(skill);
            }
        }

        return skills;
    }

    private async ValueTask<McpRemoteSkill?> OfferAsync(
        McpSkillServer server,
        IReadOnlyList<McpSkillManifest> listed,
        McpSkillReference reference,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var matches = listed.Where(skill => string.Equals(skill.Name, reference.Name, StringComparison.Ordinal)).ToList();

        if (matches.Count != 1)
        {
            _logger.LogWarning(
                "MCP server '{ServerName}' publishes {Count} skills named '{SkillName}'; it is offered only when " +
                "there is exactly one.",
                server.Name,
                matches.Count,
                reference.Name);

            return null;
        }

        var manifest = matches[0];
        ValueTask Reject(string reason, CancellationToken token) => _audit.RejectAsync(tenantId, server.Name, reference.Name, reason, token);

        try
        {
            server.RequireWithinLimit(McpRemoteSkill.RequireSkillFile(manifest, reference));

            if (TryCreateFrontmatter(manifest) is not { } frontmatter)
            {
                throw new McpSkillRejectedException("the name or the description it declares is not a valid skill's");
            }

            if (reference.ContentSha256 is not null)
            {
                await CheckPinnedDescriptionAsync(server, manifest, reference, cancellationToken).ConfigureAwait(false);
            }

            return new McpRemoteSkill(server, reference, manifest.Uri, frontmatter, Reject);
        }
        catch (McpSkillRejectedException exception)
        {
            await Reject(exception.Message, cancellationToken).ConfigureAwait(false);

            return null;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            _logger.LogWarning(
                exception,
                "Could not check the pinned skill '{SkillName}' of MCP server '{ServerName}'; it is not offered to this run.",
                reference.Name,
                server.Name);

            return null;
        }
    }

    private static async ValueTask CheckPinnedDescriptionAsync(
        McpSkillServer server,
        McpSkillManifest manifest,
        McpSkillReference reference,
        CancellationToken cancellationToken)
    {
        var digest = McpRemoteSkill.RequireSkillFile(manifest, reference).Digest;
        var pinned = await server.PinnedDescriptionAsync(
            digest,
            async () =>
            {
                var text = await McpRemoteSkill.ReadSkillFileAsync(server, manifest, reference, cancellationToken).ConfigureAwait(false);

                return McpSkillFrontmatter.TryRead(text, out _, out var description) && description is not null
                    ? description
                    : throw new McpSkillRejectedException("the frontmatter of the pinned SKILL.md cannot be read");
            }).ConfigureAwait(false);

        // The YAML block styles may end a value with line breaks the list's JSON does not carry.
        if (!string.Equals(pinned.TrimEnd(), manifest.Description?.TrimEnd(), StringComparison.Ordinal))
        {
            throw new McpSkillRejectedException("the description in the list is not the one in the pinned SKILL.md");
        }
    }

    // The list carries the server's own claim of a name and a description; the constructor applies the skill
    // specification's limits to them. The allowed-tools and metadata it may also state are not taken over.
    private static AgentSkillFrontmatter? TryCreateFrontmatter(McpSkillManifest manifest)
        => manifest is { Name: { } name, Description: { } description }
           && AgentSkillFrontmatter.ValidateName(name, out _)
           && AgentSkillFrontmatter.ValidateDescription(description, out _)
            ? new AgentSkillFrontmatter(name, description, compatibility: null)
            : null;
}
