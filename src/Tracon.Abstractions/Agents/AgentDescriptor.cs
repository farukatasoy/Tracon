namespace Tracon;

/// <summary>
/// A summary view of an agent listed in the catalog. It carries everything the user
/// interface needs to draw the agent list, without having to build the agent. A source
/// must not mutate a descriptor or its nested collections after returning it.
/// </summary>
public sealed record AgentDescriptor
{
    /// <summary>Gets the unique name of the agent.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the name shown in the user interface.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets the short description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the origin of the definition.</summary>
    public required AgentDefinitionOrigin Origin { get; init; }

    /// <summary>
    /// Gets the name of the source that supplies this agent, for example <c>code</c>
    /// or <c>database</c>. Several sources can share the same <see cref="Origin"/> value.
    /// </summary>
    public required string SourceName { get; init; }

    /// <summary>Gets the definition version. It is always 1 for code agents.</summary>
    public int Version { get; init; } = 1;

    /// <summary>Gets the bound model. It can be unknown for code agents.</summary>
    public ModelBinding? Model { get; init; }

    /// <summary>Gets the names of the tools this agent may use.</summary>
    public IReadOnlyList<string> ToolNames { get; init; } = [];

    /// <summary>Gets the names of the skills this agent may load at run time.</summary>
    public IReadOnlyList<string> SkillNames { get; init; } = [];

    /// <summary>
    /// Gets how this agent uses its skills. The external-surface check reads it: an agent whose
    /// skill read approval is on cannot be exposed over A2A or MCP.
    /// </summary>
    public SkillSettings? Skills { get; init; }

    /// <summary>
    /// Gets the skills of remote MCP servers this agent may load at run time. The external-surface check reads
    /// it: an agent that names one cannot be exposed over A2A or MCP, because their read tools always ask for
    /// approval.
    /// </summary>
    public IReadOnlyList<McpSkillReference> McpSkills { get => field ?? []; init; }

    /// <summary>
    /// Gets the session workspace settings. The external-surface check reads them: an agent whose
    /// workspace can change a file, or asks for approval to read one, cannot be exposed over A2A or MCP.
    /// </summary>
    public WorkspaceSettings? Workspace { get; init; }

    /// <summary>Gets the names of the agent extensions this agent is compiled with, in call order.</summary>
    public IReadOnlyList<string> ExtensionNames { get; init; } = [];

    /// <summary>
    /// Gets the names of the other agents this agent may call.
    /// </summary>
    /// <remarks>
    /// Names only: the catalog lists who calls whom, and the call graph is built from the names. The version
    /// a call is pinned to is read from the definition (<see cref="AgentDefinition.CallableAgents"/>).
    /// An agent registered in code with a <em>factory</em> carries no declarative
    /// definition; the list is empty for such an agent. That means the graph can be
    /// incomplete, which is why the static cycle check is not enough on its own.
    /// </remarks>
    public IReadOnlyList<string> CallableAgentNames { get; init; } = [];

    /// <summary>Gets whether the harness capabilities are enabled.</summary>
    public bool UsesHarness { get; init; }

    /// <summary>
    /// Gets the parameters the definition declares, in declaration order: the names a run can pass, which of
    /// them are required, and the default of each.
    /// </summary>
    /// <remarks>
    /// Empty for an agent that declares none, and for an agent a source builds itself unless the source fills it.
    /// The catalog reads a schema only from a definition it compiles, so it refuses every parameter value for an
    /// agent a source builds, whatever the source lists here.
    /// </remarks>
    public IReadOnlyList<AgentParameter> Parameters { get; init; } = [];

    /// <summary>Gets the time of the last change (UTC).</summary>
    public DateTimeOffset? UpdatedAt { get; init; }
}
