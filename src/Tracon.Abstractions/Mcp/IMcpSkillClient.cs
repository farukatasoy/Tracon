using System.ComponentModel;

namespace Tracon;

[Description("A skill that a remote MCP server publishes.")]
internal sealed record McpSkillSummary
{
    [Description("The skill name that an agent refers to in `mcpSkills`.")]
    public required string Name { get; init; }

    [Description("The description the server gives. It reaches the model without an approval.")]
    public required string Description { get; init; }

    [Description("The URI of the skill's `SKILL.md`.")]
    public required string Uri { get; init; }

    [Description(
        "The SHA-256 digest the server declares for `SKILL.md`, as 64 hex characters: the value of a reference's\n" +
        "`contentSha256` pin. `null` when the server declares no digest; such a skill is never loaded.")]
    public string? ContentSha256 { get; init; }
}

/// <summary>The result of listing a server's skills.</summary>
internal sealed record McpSkillListResult
{
    /// <summary>The result status.</summary>
    public required McpOperationStatus Status { get; init; }

    /// <summary>The skills. Empty when <see cref="Status"/> is not <see cref="McpOperationStatus.Ok"/>.</summary>
    public IReadOnlyList<McpSkillSummary> Skills { get; init; } = [];
}

/// <summary>The client that lists the skills an MCP server publishes.</summary>
/// <remarks>
/// <para>
/// The server must declare the MCP Skills extension; otherwise no request is sent.
/// </para>
/// <para>
/// <strong>DI lifetime — singleton.</strong> Registered as a singleton with <c>TryAdd</c>. This interface is
/// plumbing between Tracon's own packages; a consumer does not implement it. Each call opens its own short-lived
/// connection.
/// </para>
/// </remarks>
internal interface IMcpSkillClient
{
    /// <summary>Fetches a server's skill list.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="serverName">The server name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    ValueTask<McpSkillListResult> ListSkillsAsync(
        string tenantId,
        string serverName,
        CancellationToken cancellationToken = default);
}
