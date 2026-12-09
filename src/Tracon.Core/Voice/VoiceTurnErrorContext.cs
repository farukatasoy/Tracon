using System.Security.Claims;

namespace Tracon;

/// <summary>
/// What the host's turn error resolver (<see cref="VoiceConversationOptions.ResolveTurnError"/>) is given to decide the
/// <c>code</c> and the <c>message</c> of one <c>error</c> frame of a voice conversation.
/// </summary>
/// <remarks>
/// <para>
/// The resolver is asked when a turn, or the opening of the conversation, ends with an exception: a transcription, a model or a
/// speech failure. <see cref="Code"/> and <see cref="Message"/> are what the frame carries when the resolver returns nothing.
/// They are Tracon's text for an operator: the message of a model provider failure names the provider binding and the fault type.
/// </para>
/// <para>
/// <see cref="Exception"/> is the failure itself and is for the host's code, never for the front end: its message and its inner
/// exceptions can hold text the front end must not see. Read the stable <see cref="ErrorType"/> to tell failures apart, and the
/// typed exception for the details (for example <see cref="TraconContentBlockedException.Reason"/>).
/// </para>
/// </remarks>
public sealed class VoiceTurnErrorContext
{
    /// <summary>Gets the agent the conversation talks to.</summary>
    public required string AgentName { get; init; }

    /// <summary>Gets the agent session the conversation runs on.</summary>
    public required string SessionId { get; init; }

    /// <summary>Gets the tenant the connection was opened in.</summary>
    public required string TenantId { get; init; }

    /// <summary>Gets the authenticated caller; an anonymous principal when the host authenticates nobody.</summary>
    public required ClaimsPrincipal User { get; init; }

    /// <summary>
    /// Gets the run the failed turn started, or <see langword="null"/> when the turn failed before a run started (a transcription
    /// failure, or a greeting that could not be spoken).
    /// </summary>
    public Guid? RunId { get; init; }

    /// <summary>
    /// Gets a value that indicates whether the opening of the conversation failed (the greeting or the opening prompt the
    /// connection resolver set), rather than a turn the user spoke.
    /// </summary>
    public bool IsOpening { get; init; }

    /// <summary>Gets the failure. For the host's code only; its text is not meant for the front end.</summary>
    public required Exception Exception { get; init; }

    /// <summary>
    /// Gets the stable error type of a Tracon failure (<see cref="TraconException.ErrorType"/>, for example
    /// <c>upstream_error</c> or <c>content_blocked</c>), or <see langword="null"/> when the failure is not a Tracon exception.
    /// </summary>
    public string? ErrorType { get; init; }

    /// <summary>Gets the correlation reference the server log line of this failure carries as <c>(ref: …)</c>.</summary>
    public required string CorrelationId { get; init; }

    /// <summary>
    /// Gets the <c>code</c> the frame carries when the resolver decides nothing: the <see cref="TraconException.ErrorType"/> of a
    /// Tracon exception, otherwise <see cref="TraconErrorTypes.InternalError"/>.
    /// </summary>
    public required string Code { get; init; }

    /// <summary>Gets the <c>message</c> the frame carries when the resolver decides nothing.</summary>
    public required string Message { get; init; }
}
