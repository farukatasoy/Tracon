namespace Tracon;

/// <summary>
/// Settings for the harness capabilities. It mirrors a safe subset of the
/// <c>HarnessAgentOptions</c> structure of Microsoft Agent Framework.
/// </summary>
/// <remarks>
/// Shell access and background agents are <em>deliberately absent</em> from these
/// settings. Those two capabilities open a code execution surface on the server and
/// need a separate security review.
/// </remarks>
/// <example>
/// <code language="csharp">
/// var definition = new AgentDefinition
/// {
///     Name = "editor",
///     Model = new ModelBinding { Provider = "openai", Model = "gpt-5.4-mini" },
///     Harness = new HarnessSettings
///     {
///         Modes = [new AgentModeSettings { Name = "review", Instructions = "Only point out problems." }],
///         DefaultMode = "review",
///     },
/// };
/// </code>
/// </example>
public sealed record HarnessSettings
{
    /// <summary>Gets the token limit of the context window. Compaction starts once it is exceeded.</summary>
    public int? MaxContextWindowTokens { get; init; }

    /// <summary>Gets the upper token limit produced in a single response.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>Gets the upper number of iterations allowed within a single request.</summary>
    public int? MaximumIterationsPerRequest { get; init; }

    /// <summary>Gets the extra instructions passed to the harness.</summary>
    public string? HarnessInstructions { get; init; }

    /// <summary>Gets a value that turns off context compaction.</summary>
    public bool DisableCompaction { get; init; }

    /// <summary>Gets a value that turns off todo tracking.</summary>
    public bool DisableTodoProvider { get; init; }

    /// <summary>Gets a value that turns off file memory.</summary>
    /// <remarks>
    /// File memory is off unless <c>MemorySettings.EnableFileMemory</c> turns
    /// it on; it then uses the registered <c>AgentFileStore</c>, never a
    /// directory of the server. A definition that sets both is refused when
    /// the agent is compiled.
    /// </remarks>
    public bool DisableFileMemory { get; init; }

    /// <summary>Gets a value that turns off web search.</summary>
    /// <remarks>
    /// Web search is off unless <see cref="EnableWebSearch"/> turns it on. A
    /// definition that sets both is refused when the agent is compiled.
    /// </remarks>
    public bool DisableWebSearch { get; init; }

    /// <summary>Gets a value that turns on the model provider's hosted web search.</summary>
    /// <remarks>
    /// The search runs at the model provider and is billed by it. Not every
    /// provider surface offers it: the OpenAI Chat Completions surface accepts
    /// it only for search models and answers <c>400</c> otherwise, while the
    /// Responses surface (<c>openai-responses</c>) offers it to every model.
    /// </remarks>
    public bool EnableWebSearch { get; init; }

    /// <summary>
    /// Gets a value that turns off automatic tool approval. Once turned off, every tool
    /// call waits for an explicit approval.
    /// </summary>
    public bool DisableToolAutoApproval { get; init; }

    /// <summary>Gets a value that turns off the agent skills provider.</summary>
    /// <remarks>
    /// The provider is on only when the definition names skills
    /// (<c>AgentDefinition.SkillNames</c> or <c>AgentDefinition.McpSkills</c>), and it offers only those skills;
    /// it never reads skills from the server's working directory. A definition
    /// that names skills and sets this value is refused when the agent is
    /// compiled.
    /// </remarks>
    public bool DisableAgentSkillsProvider { get; init; }

    /// <summary>Gets a value that turns off the agent mode provider.</summary>
    public bool DisableAgentModeProvider { get; init; }

    /// <summary>
    /// Gets the operating modes of the agent, 1 to 16 of them. <see langword="null"/>, the default, keeps the
    /// framework's modes (<c>plan</c> and <c>execute</c>).
    /// </summary>
    /// <remarks>
    /// The names are unique without regard to letter case. A definition that sets this and
    /// <see cref="DisableAgentModeProvider"/> is refused. A session whose saved mode is no longer in the list
    /// continues in <see cref="DefaultMode"/>. While the definition names modes, an agent extension cannot
    /// change the framework's mode options.
    /// </remarks>
    public IReadOnlyList<AgentModeSettings>? Modes { get; init; }

    /// <summary>
    /// Gets the mode a new session starts in. It names one of <see cref="Modes"/>; the first one is used when
    /// it is not given. A definition that sets it without <see cref="Modes"/> is refused.
    /// </summary>
    public string? DefaultMode { get; init; }

    /// <summary>
    /// Gets the loop (run-until-done) settings. <see langword="null"/>, the
    /// default, leaves the loop off.
    /// </summary>
    /// <remarks>
    /// Not to be confused with <c>MaximumIterationsPerRequest</c>, which
    /// bounds the harness's INNER tool-calling loop within a single invocation.
    /// <c>LoopSettings</c> bounds the OUTER loop that re-invokes the whole
    /// agent until a stop criterion is satisfied. See <c>LoopSettings</c>
    /// for the comparison in full.
    /// </remarks>
    public LoopSettings? Loop { get; init; }
}
