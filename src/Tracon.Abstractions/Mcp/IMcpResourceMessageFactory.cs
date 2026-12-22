using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The factory that builds the function reading <see cref="AgentDefinition.McpResourceUris"/> (Mode A) into one message
/// of reference material.
/// </summary>
/// <remarks>
/// <para>
/// The abstraction lives in <c>Tracon.Abstractions</c> because
/// <c>AgentDefinitionCompiler</c> (<c>Tracon.Core</c>) wants to add MCP
/// resources to the model calls but does not depend on the <c>Tracon.Mcp</c>
/// package: MCP stays an optional package. Same rationale as
/// <see cref="IMcpToolRefresher"/>.
/// </para>
/// <para>
/// <strong>DI lifetime — singleton.</strong> Registered as a singleton with
/// <c>TryAdd</c>. This interface is plumbing between Tracon's own packages;
/// a consumer does not implement it. <see cref="Create"/>
/// itself is a pure factory call — the returned function carries the per-agent state, not this factory.
/// </para>
/// </remarks>
internal interface IMcpResourceMessageFactory
{
    /// <summary>
    /// Builds the reader of the given resource references.
    /// </summary>
    /// <param name="resourceReferences">
    /// References in <c>"{server}:{uri}"</c> form (<see cref="AgentDefinition.McpResourceUris"/>).
    /// </param>
    /// <param name="tenantId">The tenant identifier. Resources are read only from this tenant's servers.</param>
    /// <returns>
    /// A function that reads the resources as they are now into one message; it returns <see langword="null"/> when
    /// none could be read.
    /// </returns>
    Func<CancellationToken, ValueTask<ChatMessage?>> Create(IReadOnlyList<string> resourceReferences, string tenantId);
}
