using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The reads of an agent's remote skills: a call of <c>load_skill</c> or <c>read_skill_resource</c> that names one of
/// its <see cref="AgentDefinition.McpSkills"/>.
/// </summary>
/// <remarks>
/// <para>
/// Such a call is never approved for the person: neither a standing rule nor a code policy approves it, and no rule is
/// written from an answer to it. A rule holds for a tool name, so a rule given for a local skill would also load a
/// remote one, whose text another server can change.
/// </para>
/// <para>
/// The call is matched by the skill name it asks for. The framework finds a skill by ordinal name; this match also
/// ignores case and surrounding space, and a call whose skill name cannot be read counts as remote, so the match errs
/// toward asking.
/// </para>
/// </remarks>
internal sealed class RemoteSkillReads(IReadOnlyList<McpSkillReference> skills)
{
    private const string SkillArgument = "skillName";
    private const string ServerProperty = "tracon.mcpSkill.server";
    private const string NameProperty = "tracon.mcpSkill.name";
    private const string PinnedProperty = "tracon.mcpSkill.pinned";

    /// <summary>Says whether a call reads one of the remote skills.</summary>
    /// <param name="call">The tool call.</param>
    /// <param name="skill">The reference the call reads; <see langword="null"/> when the call names no skill.</param>
    /// <returns><see langword="true"/> for a read of a remote skill, or one that may be.</returns>
    public bool Matches(FunctionCallContent call, out McpSkillReference? skill)
    {
        ArgumentNullException.ThrowIfNull(call);
        skill = null;

        if (call.Name is not ("load_skill" or "read_skill_resource"))
        {
            return false;
        }

        var named = false;

        foreach (var (key, value) in call.Arguments ?? new Dictionary<string, object?>(StringComparer.Ordinal))
        {
            if (!string.Equals(key, SkillArgument, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TextOf(value) is not { } asked)
            {
                return true;
            }

            named = true;
            skill = skills.FirstOrDefault(reference => string.Equals(reference.Name, asked.Trim(), StringComparison.OrdinalIgnoreCase));

            if (skill is not null)
            {
                return true;
            }
        }

        return !named;
    }

    /// <summary>Records on the call which remote skill it reads, for the text shown with the request.</summary>
    /// <param name="call">The tool call.</param>
    /// <param name="skill">The reference, or <see langword="null"/> when the call names none.</param>
    public static void Mark(FunctionCallContent call, McpSkillReference? skill)
    {
        ArgumentNullException.ThrowIfNull(call);

        var properties = call.AdditionalProperties ??= [];
        properties[ServerProperty] = skill?.Server ?? string.Empty;
        properties[NameProperty] = skill?.Name ?? string.Empty;
        properties[PinnedProperty] = skill?.ContentSha256 is null ? "false" : "true";
    }

    /// <summary>Says whether <see cref="Mark"/> recorded the call as a remote skill read.</summary>
    /// <param name="call">The tool call, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for a marked call.</returns>
    public static bool IsMarked(FunctionCallContent? call)
        => call?.AdditionalProperties?.ContainsKey(ServerProperty) == true;

    /// <summary>How a marked call is shown to the person who decides.</summary>
    /// <param name="call">The tool call, or <see langword="null"/>.</param>
    /// <returns>The presentation; <see langword="null"/> for a call that is not marked.</returns>
    public static ToolApprovalPresentation? Presentation(FunctionCallContent? call)
    {
        if (call?.AdditionalProperties is not { } properties || !properties.ContainsKey(ServerProperty))
        {
            return null;
        }

        var server = properties.GetValueOrDefault(ServerProperty)?.ToString();
        var name = properties.GetValueOrDefault(NameProperty)?.ToString();
        var pinned = string.Equals(properties.GetValueOrDefault(PinnedProperty)?.ToString(), "true", StringComparison.Ordinal);

        if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(name))
        {
            return new ToolApprovalPresentation
            {
                EntityType = EntityType,
                Message = "A skill read that names no skill, on an agent with remote MCP skills. No rule approves it and this approval is not remembered.",
            };
        }

        var pin = pinned ? "pinned to the SHA-256 digest of its SKILL.md" : "not pinned";

        return new ToolApprovalPresentation
        {
            EntityType = EntityType,
            EntityId = $"{server}/{name}",
            EntityName = name,
            Message = $"A skill of the remote MCP server '{server}', {pin}. Its text comes from that server. This approval is not remembered.",
        };
    }

    /// <summary>The <see cref="ToolApprovalPresentation.EntityType"/> of a remote skill read.</summary>
    public const string EntityType = "mcp-skill";

    private static string? TextOf(object? value)
        => value switch
        {
            string text => text,
            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } element => element.GetString(),
            _ => null,
        };
}

/// <summary>
/// An agent with remote skills, carrying <see cref="RemoteSkillReads"/> so that the surface that applies an answer can
/// tell whether it may be remembered.
/// </summary>
/// <param name="inner">The agent.</param>
/// <param name="reads">Its remote skill reads.</param>
internal sealed class RemoteSkillReadAgent(AIAgent inner, RemoteSkillReads reads) : DelegatingAIAgent(inner)
{
    /// <inheritdoc />
    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        return serviceKey is null && serviceType == typeof(RemoteSkillReads) ? reads : base.GetService(serviceType, serviceKey);
    }
}
