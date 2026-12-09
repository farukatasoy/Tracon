namespace Tracon;

/// <summary>
/// The <c>code</c> and the <c>message</c> the host's turn error resolver (<see cref="VoiceConversationOptions.ResolveTurnError"/>)
/// gives the <c>error</c> frame of a failed voice turn.
/// </summary>
/// <remarks>
/// A <see langword="null"/>, empty or blank value keeps Tracon's own value for that field, so a resolver may set only one of them.
/// </remarks>
public sealed class VoiceTurnError
{
    /// <summary>Gets the frame's <c>code</c>: a stable value the front end branches on.</summary>
    public string? Code { get; init; }

    /// <summary>Gets the frame's <c>message</c>: the text the front end may show.</summary>
    public string? Message { get; init; }
}
