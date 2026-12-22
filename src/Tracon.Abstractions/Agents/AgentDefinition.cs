using System.Text.Json;

namespace Tracon;

/// <summary>
/// The full definition of an agent. The same type is used whether the agent is
/// declared in code or stored in the database; <see cref="Origin"/> tells the two apart.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ToolNames"/> is a list of <em>names</em> only, never code. A definition
/// can point only at a tool registered in <c>IToolRegistry</c> in code. This is one of
/// the security boundaries of Tracon: the user interface can create an agent, but
/// it cannot define executable code.
/// </para>
/// <para>
/// A definition never carries credentials such as an API key. Provider credentials come
/// from configuration and are not written to the database.
/// </para>
/// <para>
/// A collection member is never <see langword="null"/>. A serializer that builds the record
/// without running its initializers (a source-generated context reading a file that leaves
/// the member out, or writes <c>null</c> for it) still reads an empty collection, so a source
/// that reads definitions from JSON does not restore the members itself.
/// </para>
/// </remarks>
public sealed record AgentDefinition
{
    /// <summary>Gets the unique name of the agent, used as the key in the catalog and in API routes.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the name shown in the user interface. <c>Name</c> is used when it is empty.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets a short description of what the agent does.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the system instructions passed to the model.</summary>
    public string? Instructions { get; init; }

    /// <summary>
    /// Gets culture-keyed instructions. The key is a BCP-47 tag (<c>"en"</c>, <c>"tr"</c>);
    /// a region subtag (<c>"tr-TR"</c>) falls back to its parent (<c>"tr"</c>). A run's
    /// requested culture that matches neither falls back to <c>Instructions</c> -
    /// resolution never fails.
    /// </summary>
    public IReadOnlyDictionary<string, string>? InstructionsByCulture { get; init; }

    /// <summary>Gets the provider and model binding to use.</summary>
    public required ModelBinding Model { get; init; }

    /// <summary>
    /// Gets the names of the tools this agent may use. Every name must match a tool
    /// registered in code; otherwise building the agent fails.
    /// </summary>
    public IReadOnlyList<string> ToolNames { get => field ?? []; init; }

    /// <summary>
    /// Gets the names of the skills this agent may load at run time. Every name must
    /// match an enabled skill found in code or in the skill store.
    /// </summary>
    public IReadOnlyList<string> SkillNames { get => field ?? []; init; }

    /// <summary>
    /// Gets how this agent uses its skills. When <see langword="null"/>, all three skill
    /// tools ask for approval. Ignored when the agent has neither <c>SkillNames</c> nor <c>McpSkills</c>.
    /// </summary>
    /// <remarks>
    /// An agent exposed over A2A or MCP must turn the read approval off, or the host
    /// refuses to expose it. See <see cref="SkillSettings.DisableReadApproval"/>. An agent with
    /// <see cref="McpSkills"/> cannot turn it off, so it cannot be exposed there.
    /// </remarks>
    public SkillSettings? Skills { get; init; }

    /// <summary>
    /// Gets the skills of remote MCP servers this agent may load at run time, each named with its server.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <c>Tracon.Mcp</c> package (<c>UseMcp()</c>) reads them from the tenant's registered servers; without it,
    /// building the agent fails. They count toward the same per-agent limit as <see cref="SkillNames"/>, and no
    /// name may appear twice across both lists.
    /// </para>
    /// <para>
    /// Their text is third-party input, so the two read tools always ask for approval:
    /// <see cref="SkillSettings.DisableReadApproval"/> cannot be combined with this list, and an agent that
    /// names a remote skill cannot be exposed over A2A or MCP. See <see cref="McpSkillReference"/>.
    /// </para>
    /// </remarks>
    public IReadOnlyList<McpSkillReference> McpSkills { get => field ?? []; init; }

    /// <summary>
    /// Gets the names of the agent extensions this agent is compiled with, in call
    /// order. Every name must match an extension registered in code with
    /// <c>AddAgentExtension</c>; otherwise building the agent fails.
    /// </summary>
    /// <remarks>
    /// A list of <em>names</em> only, never code - the same boundary as
    /// <see cref="ToolNames"/>. An extension reaches the Microsoft Agent Framework
    /// options the compiler builds for this agent; it cannot change the members the
    /// definition or Tracon's tenant and security decisions own.
    /// </remarks>
    public IReadOnlyList<string> ExtensionNames { get => field ?? []; init; }

    /// <summary>
    /// Gets the other agents this agent may call, each with the version of it that runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every name must resolve to an agent in the catalog. The call graph is checked
    /// <strong>when the definition is saved</strong>: self calls and indirect cycles
    /// are rejected.
    /// </para>
    /// <para>
    /// A reference with no <see cref="CallableAgentReference.Version"/> runs the callee's current version.
    /// One with a version runs that stored version, and for an agent kept in the database its description comes from that version. The version
    /// must exist and the callee must keep a version history (an agent defined in code does not), or the
    /// definition is refused when it is saved and when it is compiled. A name appears once.
    /// </para>
    /// <para>
    /// The static check alone is not enough - a factory agent on the code side carries
    /// no graph. A depth counter therefore also runs at run time
    /// (<see cref="AgentRunBudget.MaxDepth"/>).
    /// </para>
    /// <para>
    /// A child agent runs in the <strong>same tenant</strong> and cannot change the tenant.
    /// </para>
    /// </remarks>
    public IReadOnlyList<CallableAgentReference> CallableAgents { get => field ?? []; init; }

    /// <summary>
    /// Gets how this agent calls the agents it may call
    /// (<c>SubAgentSettings.CallMode</c>) and how long it waits for them. When
    /// <see langword="null"/>, the agent uses background tasks and
    /// <c>TraconAgentGraphOptions.ChildDeadline</c> and <c>WaitTimeout</c> apply.
    /// Ignored when <c>CallableAgents</c> is empty.
    /// </summary>
    public SubAgentSettings? SubAgents { get; init; }

    /// <summary>
    /// Gets the MCP resources added to the run context (mode A). Each item has the
    /// form <c>"{server}:{uri}"</c>. They are read at the start of the run and are
    /// predictable; every run receives the same resources.
    /// </summary>
    /// <remarks>
    /// Reading resources requires the <c>Tracon.Mcp</c> package to be registered
    /// (<c>UseMcp()</c>); otherwise building the agent fails. A size limit applies:
    /// 64 KB per resource, 256 KB in total.
    /// </remarks>
    public IReadOnlyList<string> McpResourceUris { get => field ?? []; init; }

    /// <summary>
    /// Gets the harness settings. When <see langword="null"/> a plain chat agent is
    /// produced; when populated, harness capabilities such as context compaction and
    /// todo tracking are enabled.
    /// </summary>
    public HarnessSettings? Harness { get; init; }

    /// <summary>
    /// Gets the context compaction settings. When <see langword="null"/> no compaction
    /// is applied.
    /// </summary>
    public CompactionSettings? Compaction { get; init; }

    /// <summary>
    /// Gets the memory provider settings. When <see langword="null"/> no memory provider
    /// is added.
    /// </summary>
    public MemorySettings? Memory { get; init; }

    /// <summary>
    /// Gets the session workspace settings. When <see langword="null"/> the agent has no workspace.
    /// </summary>
    /// <remarks>
    /// An agent exposed over A2A or MCP must make its workspace read-only and turn the read approval
    /// off, or the host refuses to expose it. See <see cref="WorkspaceSettings"/>.
    /// </remarks>
    public WorkspaceSettings? Workspace { get; init; }

    /// <summary>Gets the origin of the definition: code or database.</summary>
    public AgentDefinitionOrigin Origin { get; init; } = AgentDefinitionOrigin.Database;

    /// <summary>
    /// Gets the definition version. Every save increments it, and the store owns the
    /// number: the value on an incoming definition is ignored.
    /// </summary>
    /// <remarks>
    /// A version number names one content for one name, and it is not given twice: deleting a
    /// definition deletes its versions but keeps the highest number the name had, so the next
    /// save under the same name continues the numbering (a name that held versions 1 to 3 and
    /// was deleted gets <c>4</c> when it is created again). A run, a workflow node or an approval
    /// that recorded a version before the delete therefore never names the content that replaced it.
    /// A store written by hand keeps the same rule, and the contract suite checks it. The
    /// compiled agent cache does not rely on it: it compares the content itself.
    /// </remarks>
    public int Version { get; init; } = 1;

    /// <summary>Gets the tenant this definition belongs to. A single-tenant setup uses the default value.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets the time the definition last changed (UTC).</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Gets free-form, application-specific metadata.</summary>
    public IReadOnlyDictionary<string, JsonElement> Metadata
    {
        get => field ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        init;
    }

    /// <summary>
    /// Gets the schema of named placeholders (<c>{{name}}</c>) this definition's
    /// instructions may reference.
    /// </summary>
    /// <remarks>
    /// Validated at compile time: see <see cref="AgentParameter"/>. A run
    /// supplies concrete values through <c>AgentRunRequest.Parameters</c>; the
    /// definition itself carries only the schema, never a value.
    /// </remarks>
    public IReadOnlyList<AgentParameter> Parameters { get => field ?? []; init; }

    /// <summary>
    /// Gets the name of another definition whose <c>Instructions</c> text is
    /// prepended to this definition's own resolved instructions at compile time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A shared instructions block is an ordinary <see cref="AgentDefinition"/> -
    /// there is no separate type or table for it. It gets versioning, tenancy,
    /// and the audit trail for free because it is saved through the same
    /// <c>IAgentDefinitionStore</c>.
    /// </para>
    /// <para>
    /// The reference cannot be recursive: a definition whose own
    /// <c>SharedInstructionsName</c> is set cannot be referenced by
    /// another definition. This is checked at compile time and rejected
    /// outright rather than resolved through a cycle-detecting walk - a single
    /// disallowed hop is enough for the "shared block" use case and keeps the
    /// feature far from being a template engine.
    /// </para>
    /// </remarks>
    public string? SharedInstructionsName { get; init; }

    /// <summary>
    /// Gets a value indicating whether a cancelled streaming run persists the request
    /// messages and the partial reply produced so far into the session's chat history.
    /// Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Applies to chat agents compiled from this definition and is enforced as a
    /// definition-owned option (an agent extension cannot flip it). On streamed HTTP
    /// and AG-UI turns, enabling this option supersedes <c>Tracon:Sessions:KeepCanceledTurns</c>
    /// for this agent so the partial reply is written once and the session is saved.
    /// </remarks>
    public bool PersistPartialMessagesOnCancellation { get; init; }

    /// <summary>
    /// Gets a value indicating whether callers may inject user messages into a running
    /// execution of this agent between model calls. Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// When enabled, pending messages written through <see cref="IRunInjectionService"/>
    /// or <c>POST /api/runs/{runId}/inject</c> are claimed before the next model call,
    /// appended as user messages, recorded in chat history in order, and stripped from
    /// outward response and streaming surfaces.
    /// </remarks>
    public bool AllowMessageInjection { get; init; }
}
