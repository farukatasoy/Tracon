namespace Tracon;

/// <summary>
/// How Tracon governs a tool that an agent extension brings into a run, given to
/// <see cref="AgentExtensionContext.DescribeTool"/>.
/// </summary>
/// <remarks>
/// A member left at its default takes the value an undeclared tool gets: the
/// <see cref="ToolEffect.External"/> effect class, no approval requirement, and the
/// installation's tool timeout and output limit.
/// </remarks>
public sealed record ExtensionToolOptions
{
    /// <summary>
    /// Gets the effect class of the tool. The authorization handler and the run record see it.
    /// The default is <see cref="ToolEffect.External"/>.
    /// </summary>
    public ToolEffect Effect { get; init; } = ToolEffect.External;

    /// <summary>
    /// Gets a value indicating whether each call of the tool waits for a person's approval.
    /// </summary>
    /// <remarks>
    /// This member can only add the requirement. A tool that already asks for approval (an
    /// <c>ApprovalRequiredAIFunction</c>) keeps asking when this member is
    /// <see langword="false"/>.
    /// </remarks>
    public bool RequiresApproval { get; init; }

    /// <summary>
    /// Gets the time a call of the tool may take, or <see langword="null"/> for the installation's
    /// default tool timeout.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Gets the largest result of the tool in bytes, or <see langword="null"/> for the
    /// installation's default output limit. A larger result is shortened.
    /// </summary>
    public int? MaxOutputBytes { get; init; }
}
