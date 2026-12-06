using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>Finds the directory operations of an agent file store.</summary>
/// <remarks>
/// The one place that decides between the store's own answer and a walk of it: the compiler, the eraser and the
/// workspace endpoints must reach the files the same way, or one of them reads a directory the others do not see.
/// </remarks>
// MAAI001: AgentFileStore is marked "evaluation purposes only" - the rationale is the same as in
// AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001
internal static class AgentFileTreeResolver
{
    /// <summary>Gets the directory operations of a store.</summary>
    /// <param name="store">The agent file store.</param>
    /// <returns>The store itself when it implements <see cref="IAgentFileTree"/>; otherwise a walk of it file by file.</returns>
    internal static IAgentFileTree Resolve(AgentFileStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        return store as IAgentFileTree ?? new GenericAgentFileTree(store);
    }
}
#pragma warning restore MAAI001
