using System.Security.Claims;

namespace Tracon;

/// <summary>
/// What the host's run error resolver (<see cref="TraconAGUIOptions.ResolveRunError"/>) is given to decide the <c>code</c> and the
/// <c>message</c> of one AG-UI <c>RUN_ERROR</c> event.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Code"/> and <see cref="Message"/> are what the event carries when the resolver returns nothing. They are Tracon's
/// text for an operator: the message of a model provider failure names the provider binding and the fault type, and the message
/// of a content guard's refusal puts the guard's reason between Tracon's own sentences.
/// </para>
/// <para>
/// <see cref="Exception"/> is the failure itself and is for the host's code, never for the front end: its message and its inner
/// exceptions can hold text the front end must not see. Read the stable <see cref="ErrorType"/> to tell failures apart, and the
/// typed exception for the details (for example <see cref="TraconContentBlockedException.Reason"/> or
/// <see cref="TraconException.ErrorType"/>).
/// </para>
/// </remarks>
public sealed class AGUIRunErrorContext
{
    /// <summary>Gets the agent the request ran.</summary>
    public required string AgentName { get; init; }

    /// <summary>Gets the AG-UI thread, which is the session the run belongs to.</summary>
    public required string ThreadId { get; init; }

    /// <summary>Gets the Tracon run that failed.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the authenticated caller; an anonymous principal when the host authenticates nobody.</summary>
    public required ClaimsPrincipal User { get; init; }

    /// <summary>Gets the failure. For the host's code only; its text is not meant for the front end.</summary>
    public required Exception Exception { get; init; }

    /// <summary>
    /// Gets the stable error type of a Tracon failure (<see cref="TraconException.ErrorType"/>, one of
    /// <see cref="TraconErrorTypes"/>, for example <c>upstream_error</c> or <c>content_blocked</c>), or
    /// <see langword="null"/> when the failure is not a Tracon exception.
    /// </summary>
    public string? ErrorType { get; init; }

    /// <summary>
    /// Gets the correlation reference the server log line of this failure carries as <c>(ref: …)</c>.
    /// </summary>
    public required string CorrelationId { get; init; }

    /// <summary>
    /// Gets the <c>code</c> the event carries when the resolver decides nothing: the <see cref="TraconException.ErrorType"/> of a
    /// Tracon exception, otherwise <see cref="TraconErrorTypes.InternalError"/>.
    /// </summary>
    public required string Code { get; init; }

    /// <summary>Gets the <c>message</c> the event carries when the resolver decides nothing.</summary>
    public required string Message { get; init; }
}
