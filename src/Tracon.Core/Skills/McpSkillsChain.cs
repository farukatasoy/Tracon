using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// The factory that builds the skill source for <see cref="AgentDefinition.McpSkills"/>.
/// </summary>
/// <remarks>
/// <para>
/// The abstraction lives in <c>Tracon.Core</c>, not in <c>Tracon.Mcp</c>, because the compiler adds the source to
/// the one skill chain it builds and MCP stays an optional package: <c>UseMcp()</c> registers the implementation.
/// It is not in <c>Tracon.Abstractions</c>, whose Microsoft Agent Framework reference does not carry
/// <see cref="AgentSkillsSource"/>.
/// </para>
/// <para>
/// <strong>DI lifetime — singleton.</strong> Registered with <c>TryAdd</c>. This is plumbing between Tracon's own
/// packages; a consumer does not implement it.
/// </para>
/// </remarks>
internal interface IMcpSkillsSourceFactory
{
    /// <summary>Builds a source that offers the referenced skills of the running tenant's MCP servers.</summary>
    /// <param name="references">The definition's references.</param>
    /// <param name="tenantId">The tenant whose servers are read, asked at each call.</param>
    /// <returns>The source; the skills it yields derive from <see cref="McpSkill"/>.</returns>
    AgentSkillsSource Create(IReadOnlyList<McpSkillReference> references, Func<string> tenantId);
}

/// <summary>
/// A skill read from a remote MCP server. The chain's filter admits it by <see cref="AgentDefinition.McpSkills"/>
/// only, and every other skill by <see cref="AgentDefinition.SkillNames"/> only, so a name never crosses from one
/// origin to the other.
/// </summary>
internal abstract class McpSkill : AgentSkill
{
    /// <summary>Gets the name of the MCP server the skill comes from.</summary>
    public abstract string Server { get; }
}
