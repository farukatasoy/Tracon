using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tracon;

#pragma warning disable MCPEXP005 // ModelContextProtocol.Extensions.Skills marks its types experimental in 2.5.0.

/// <summary>
/// Serves opted-in skills from the active tenant's <see cref="AgentSkillCatalog"/>
/// over the MCP Skills extension (<c>skills/list</c>, <c>skills/get</c>, and
/// <c>resources/read</c>) with verifiable SHA-256 digests.
/// </summary>
/// <remarks>
/// <para>
/// Reads the catalog on every request so tenant isolation and runtime skill edits
/// apply immediately without rebuilding the MCP server.
/// </para>
/// <para>
/// Only skill instructions (<c>SKILL.md</c>) and readable resources are published.
/// Server-executable scripts (<see cref="AgentSkillDefinition.Scripts"/>) are never
/// exposed over MCP.
/// </para>
/// </remarks>
internal static class CatalogSkillHandlers
{
    private const string SkillSchemePrefix = "skill://";

    /// <summary>Handles <c>skills/list</c>.</summary>
    public static async ValueTask<ListSkillsResult> ListAsync(
        RequestContext<ListSkillsRequestParams> request,
        CancellationToken cancellationToken)
    {
        var services = CatalogToolListHandler.RequireServices(request);
        var options = services.GetRequiredService<IOptionsMonitor<TraconMcpServerOptions>>().CurrentValue;

        if (!options.ExposeAllSkills && options.ExposedSkills.Count == 0)
        {
            return new ListSkillsResult { Skills = [] };
        }

        var catalog = services.GetRequiredService<AgentSkillCatalog>();
        var skills = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<Skill>();

        foreach (var skill in skills)
        {
            if (!skill.Enabled || !ExternalSurfaceGuard.IsExposed(skill.Name, options.ExposedSkills, options.ExposeAllSkills))
            {
                continue;
            }

            results.Add(ToProtocolSkill(skill, options.ToolNamePrefix));
        }

        return new ListSkillsResult { Skills = results };
    }

    /// <summary>Handles <c>skills/get</c>.</summary>
    public static async ValueTask<GetSkillResult> GetAsync(
        RequestContext<GetSkillRequestParams> request,
        CancellationToken cancellationToken)
    {
        var uri = request.Params?.Uri;

        if (string.IsNullOrWhiteSpace(uri))
        {
            throw new McpProtocolException("Skill URI is required.", McpErrorCode.InvalidParams);
        }

        var services = CatalogToolListHandler.RequireServices(request);
        var options = services.GetRequiredService<IOptionsMonitor<TraconMcpServerOptions>>().CurrentValue;

        if (!TryParseSkillUri(uri, options.ToolNamePrefix, out var skillName, out var relativePath)
            || !string.Equals(relativePath, SkillsProtocol.SkillFileName, StringComparison.Ordinal))
        {
            throw new McpProtocolException($"Skill '{uri}' was not found.", McpErrorCode.ResourceNotFound);
        }

        var skill = await FindExposedSkillAsync(services, options, skillName, cancellationToken).ConfigureAwait(false)
            ?? throw new McpProtocolException($"Skill '{uri}' was not found.", McpErrorCode.ResourceNotFound);

        return new GetSkillResult { Skill = ToProtocolSkill(skill, options.ToolNamePrefix) };
    }

    /// <summary>Handles <c>resources/read</c> for published skill documents and resources.</summary>
    public static async ValueTask<ReadResourceResult> ReadResourceAsync(
        RequestContext<ReadResourceRequestParams> request,
        CancellationToken cancellationToken)
    {
        var uri = request.Params?.Uri;

        if (string.IsNullOrWhiteSpace(uri))
        {
            throw new McpProtocolException("Resource URI is required.", McpErrorCode.InvalidParams);
        }

        var services = CatalogToolListHandler.RequireServices(request);
        var options = services.GetRequiredService<IOptionsMonitor<TraconMcpServerOptions>>().CurrentValue;

        if (!TryParseSkillUri(uri, options.ToolNamePrefix, out var skillName, out var relativePath))
        {
            throw new McpProtocolException($"Resource '{uri}' was not found.", McpErrorCode.ResourceNotFound);
        }

        var skill = await FindExposedSkillAsync(services, options, skillName, cancellationToken).ConfigureAwait(false)
            ?? throw new McpProtocolException($"Resource '{uri}' was not found.", McpErrorCode.ResourceNotFound);

        if (string.Equals(relativePath, SkillsProtocol.SkillFileName, StringComparison.Ordinal))
        {
            return new ReadResourceResult
            {
                Contents =
                [
                    new TextResourceContents
                    {
                        Uri = uri,
                        MimeType = "text/markdown",
                        Text = RenderSkillMarkdown(skill),
                    },
                ],
            };
        }

        var resource = skill.Resources.FirstOrDefault(
            r => string.Equals(r.Name, relativePath, StringComparison.Ordinal))
            ?? throw new McpProtocolException($"Resource '{uri}' was not found.", McpErrorCode.ResourceNotFound);

        return new ReadResourceResult
        {
            Contents =
            [
                new TextResourceContents
                {
                    Uri = uri,
                    MimeType = string.IsNullOrWhiteSpace(resource.MediaType) ? "text/plain" : resource.MediaType,
                    Text = resource.Content,
                },
            ],
        };
    }

    private static async ValueTask<AgentSkillDefinition?> FindExposedSkillAsync(
        IServiceProvider services,
        TraconMcpServerOptions options,
        string skillName,
        CancellationToken cancellationToken)
    {
        if (!ExternalSurfaceGuard.IsExposed(skillName, options.ExposedSkills, options.ExposeAllSkills))
        {
            return null;
        }

        var catalog = services.GetRequiredService<AgentSkillCatalog>();
        var skill = await catalog.FindForReadAsync(skillName, cancellationToken).ConfigureAwait(false);

        return skill is { Enabled: true } ? skill : null;
    }

    private static Skill ToProtocolSkill(AgentSkillDefinition skill, string prefix)
    {
        var rootUri = BuildSkillRootUri(prefix, skill.Name);
        var skillFileUri = $"{rootUri}/{SkillsProtocol.SkillFileName}";
        var markdownBytes = Encoding.UTF8.GetBytes(RenderSkillMarkdown(skill));

        var resources = new List<SkillResource>(1 + skill.Resources.Count)
        {
            new()
            {
                Uri = skillFileUri,
                Digest = SkillVerifier.ComputeDigest(markdownBytes),
                Size = markdownBytes.LongLength,
            },
        };

        foreach (var resource in skill.Resources)
        {
            var resourceBytes = Encoding.UTF8.GetBytes(resource.Content);
            resources.Add(new SkillResource
            {
                Uri = $"{rootUri}/{EscapeRelativePath(resource.Name)}",
                Digest = SkillVerifier.ComputeDigest(resourceBytes),
                Size = resourceBytes.LongLength,
            });
        }

        var frontmatter = new JsonObject
        {
            ["name"] = skill.Name,
            ["description"] = skill.Description,
        };

        if (!string.IsNullOrWhiteSpace(skill.License))
        {
            frontmatter["license"] = skill.License;
        }

        if (!string.IsNullOrWhiteSpace(skill.Compatibility))
        {
            frontmatter["compatibility"] = skill.Compatibility;
        }

        if (!string.IsNullOrWhiteSpace(skill.AllowedTools))
        {
            frontmatter["allowed-tools"] = skill.AllowedTools;
        }

        return new Skill
        {
            Uri = skillFileUri,
            Frontmatter = frontmatter,
            Resources = SkillResources.FromResources(resources),
        };
    }

    private static string RenderSkillMarkdown(AgentSkillDefinition skill)
    {
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.Append("name: ").AppendLine(YamlScalar(skill.Name));
        builder.Append("description: ").AppendLine(YamlScalar(skill.Description));

        if (!string.IsNullOrWhiteSpace(skill.License))
        {
            builder.Append("license: ").AppendLine(YamlScalar(skill.License));
        }

        if (!string.IsNullOrWhiteSpace(skill.Compatibility))
        {
            builder.Append("compatibility: ").AppendLine(YamlScalar(skill.Compatibility));
        }

        if (!string.IsNullOrWhiteSpace(skill.AllowedTools))
        {
            builder.Append("allowed-tools: ").AppendLine(YamlScalar(skill.AllowedTools));
        }

        builder.AppendLine("---");
        builder.AppendLine();
        builder.Append(skill.Instructions);

        return builder.ToString();
    }

    private static string YamlScalar(string value)
        => $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)}\"";

    private static string BuildSkillRootUri(string prefix, string skillName)
        => $"{SkillSchemePrefix}{Uri.EscapeDataString(prefix)}/{Uri.EscapeDataString(skillName)}";

    private static string EscapeRelativePath(string path)
        => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private static bool TryParseSkillUri(string uri, string prefix, out string skillName, out string relativePath)
    {
        skillName = string.Empty;
        relativePath = string.Empty;

        var expectedPrefix = $"{SkillSchemePrefix}{Uri.EscapeDataString(prefix)}/";

        if (!uri.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var remainder = uri[expectedPrefix.Length..];
        var slash = remainder.IndexOf('/');

        if (slash <= 0 || slash == remainder.Length - 1)
        {
            return false;
        }

        skillName = Uri.UnescapeDataString(remainder[..slash]);
        relativePath = string.Join('/', remainder[(slash + 1)..].Split('/').Select(Uri.UnescapeDataString));

        return skillName.Length > 0 && relativePath.Length > 0;
    }
}
#pragma warning restore MCPEXP005
