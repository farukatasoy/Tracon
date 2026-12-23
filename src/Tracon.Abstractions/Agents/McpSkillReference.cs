namespace Tracon;

/// <summary>
/// A skill of a remote MCP server that an agent may load: the server it comes from and the skill's name.
/// </summary>
/// <remarks>
/// <para>
/// The server publishes the skill through the MCP Skills extension. Tracon reads it with the <c>Tracon.Mcp</c>
/// package (<c>UseMcp()</c>) through the tenant's own registration of that server, at run time: nothing is copied
/// into the skill store, and a change on the server reaches the next run.
/// </para>
/// <para>
/// The skill text is third-party input. Its name and description reach the model's instructions without an
/// approval, as the descriptions of an MCP server's tools do. <c>load_skill</c> and <c>read_skill_resource</c>
/// always ask for approval for a remote skill, its scripts are never run, and every file is checked against the
/// SHA-256 digest the server declares for it. <see cref="ContentSha256"/> also pins the <c>SKILL.md</c> itself.
/// </para>
/// </remarks>
/// <example>
/// <code language="csharp">
/// var definition = new AgentDefinition
/// {
///     Name = "support",
///     Model = new ModelBinding { Provider = "openai", Model = "gpt-5.4-mini" },
///     McpSkills = [new McpSkillReference { Server = "company-skills", Name = "refund-policy" }],
/// };
/// </code>
/// </example>
public sealed record McpSkillReference
{
    /// <summary>Gets the name of the MCP server, as the tenant registered it.</summary>
    public required string Server { get; init; }

    /// <summary>Gets the name of the skill, as the server's skill frontmatter gives it.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Gets the SHA-256 digest that the skill's <c>SKILL.md</c> must have, as 64 hex characters.
    /// <see langword="null"/> accepts whatever the server currently publishes.
    /// </summary>
    /// <remarks>
    /// A skill whose <c>SKILL.md</c> no longer has this digest is not offered to the model and is not loaded. Every
    /// refusal writes a warning and counts on the <c>tracon.mcp.skill.rejections</c> metric; the audit trail holds a
    /// <c>mcp.skill.rejected</c> entry for it once an hour from each instance, not once a run. The skill list of a
    /// server (<c>GET /api/mcp-servers/{name}/skills</c>) gives the current digest.
    /// </remarks>
    public string? ContentSha256 { get; init; }
}
