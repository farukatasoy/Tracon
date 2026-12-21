namespace Tracon;

/// <summary>Settings for publishing Tracon agents as MCP tools.</summary>
/// <remarks>
/// This type is deliberately <strong>not</strong> a <c>record</c>: the options
/// object carries no <c>secret</c> today, but the compiler-
/// generated <c>ToString</c> could repeat the same trap for a field added in
/// the future; the class keeps this type discipline.
/// </remarks>
public sealed class TraconMcpServerOptions
{
    /// <summary>
    /// Names of agents to expose. If empty and <see cref="ExposeAllAgents"/>
    /// is off, no agent is visible through MCP.
    /// </summary>
    public IList<string> ExposedAgents { get; } = [];

    /// <summary>
    /// Exposes every agent in the catalog. Default <see langword="false"/>;
    /// enabling it is an explicit choice.
    /// </summary>
    public bool ExposeAllAgents { get; set; }

    /// <summary>
    /// Names of enabled skills to publish through the MCP Skills extension
    /// (<c>skills/list</c>, <c>skills/get</c>, and <c>resources/read</c>).
    /// If empty and <see cref="ExposeAllSkills"/> is off, no skill is exposed.
    /// </summary>
    public IList<string> ExposedSkills { get; } = [];

    /// <summary>
    /// Publishes every enabled skill in the tenant's catalog through the MCP Skills
    /// extension. Default <see langword="false"/>; enabling it is an explicit choice.
    /// Skill scripts are never published over MCP.
    /// </summary>
    public bool ExposeAllSkills { get; set; }

    private string? _toolNamePrefix;

    /// <summary>
    /// MCP tool name prefix; the tool name becomes <c>{ToolNamePrefix}_{agent}</c>. Default the identity's protocol
    /// prefix (<see cref="TraconIdentityOptions.EffectiveProtocolPrefix"/>): <c>tracon</c>, or <c>acme</c> for the
    /// name <c>acme</c>. A value set here wins over the identity.
    /// </summary>
    public string ToolNamePrefix
    {
        get => _toolNamePrefix ?? "tracon";
        set => _toolNamePrefix = value;
    }

    /// <summary>
    /// Depth and token budget template for external calls. Each <c>tools/call</c>
    /// creates a NEW <see cref="AgentRunBudget"/> instance with these values;
    /// the object itself is not shared.
    /// </summary>
    /// <remarks>
    /// The default <see cref="AgentRunBudget.MaxDepth"/> is 1: letting an
    /// externally-called agent open its own tree makes the cost unpredictable.
    /// </remarks>
    public AgentRunBudget Budget { get; set; } = new() { MaxDepth = 1 };

    /// <summary>
    /// Serves long-running agent calls as MCP tasks instead of holding the
    /// connection open. Default <see langword="false"/>: enabling it is an
    /// explicit choice, and today's synchronous behavior is unchanged.
    /// </summary>
    public bool EnableTasks { get; set; }

    /// <summary>How long a finished task stays readable. Default 1 hour.</summary>
    /// <remarks>
    /// Advisory only: the underlying run row's lifetime is governed by the
    /// retention policy (data retention), not by this value. A task stays
    /// readable for as long as its run row does.
    /// </remarks>
    public TimeSpan TaskTimeToLive { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Poll interval advertised to the client. Default 2 seconds.</summary>
    public TimeSpan TaskPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Takes the identity's protocol prefix when the application did not name a tool prefix.</summary>
    /// <param name="identity">The installation's identity.</param>
    internal void ApplyIdentity(TraconIdentityOptions identity)
        => _toolNamePrefix ??= identity.EffectiveMcpToolNamePrefix;
}
