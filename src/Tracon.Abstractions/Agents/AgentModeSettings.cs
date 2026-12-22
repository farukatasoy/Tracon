namespace Tracon;

/// <summary>One operating mode of a harness agent (<c>HarnessSettings.Modes</c>).</summary>
/// <remarks>
/// The harness puts the names and instructions of every mode into the system instructions, tells the model
/// which one is current, and gives it the <c>mode_get</c> and <c>mode_set</c> tools to read and change it.
/// The current mode is kept in the session.
/// </remarks>
/// <example>
/// <code language="csharp">
/// var definition = new AgentDefinition
/// {
///     Name = "editor",
///     Model = new ModelBinding { Provider = "openai", Model = "gpt-5.4-mini" },
///     Harness = new HarnessSettings
///     {
///         Modes =
///         [
///             new AgentModeSettings { Name = "review", Instructions = "Only point out problems." },
///             new AgentModeSettings { Name = "write", Instructions = "Rewrite the text." },
///         ],
///         DefaultMode = "review",
///     },
/// };
/// </code>
/// </example>
public sealed record AgentModeSettings
{
    /// <summary>
    /// Gets the name of the mode, the value <c>mode_set</c> takes. It matches <c>[A-Za-z0-9_-]{1,64}</c>
    /// and is unique within the definition without regard to letter case.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>Gets what the agent does in this mode. It is not empty.</summary>
    public required string Instructions { get; init; }
}
