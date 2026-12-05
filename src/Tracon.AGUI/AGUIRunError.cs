namespace Tracon;

/// <summary>
/// The <c>code</c> and the <c>message</c> the host's run error resolver (<see cref="TraconAGUIOptions.ResolveRunError"/>) gives
/// an AG-UI <c>RUN_ERROR</c> event.
/// </summary>
/// <remarks>
/// A <see langword="null"/>, empty or blank value keeps Tracon's own value for that field, so a resolver may set only one of them.
/// </remarks>
public sealed class AGUIRunError
{
    /// <summary>Gets the event's <c>code</c>: a stable value the front end branches on.</summary>
    public string? Code { get; init; }

    /// <summary>Gets the event's <c>message</c>: the text the front end may show.</summary>
    public string? Message { get; init; }
}
