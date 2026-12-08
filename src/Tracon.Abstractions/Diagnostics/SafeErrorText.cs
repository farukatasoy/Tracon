namespace Tracon;

/// <summary>
/// Produces text that is safe to write to a persistent field or an external
/// response, from an exception that may carry provider, network, or
/// third-party detail.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="TraconException"/> is ours: its message is part of the
/// contract (<see cref="TraconException.ErrorType"/> is a stable code), and is
/// preserved as is. Any other exception's message is never written to a
/// persistent field or an external response — a foreign message can carry a
/// request detail, an internal URL, a <c>host:port</c>, or a partial credential
/// that the exception's own producer (a provider SDK, a webhook target, an OAuth
/// endpoint) put there without Tracon's control. Its type name is internal detail
/// too (a database driver's exception names the database), so the safe text
/// carries only a fixed sentence and a correlation id.
/// </para>
/// <para>
/// The full exception (<c>exception.ToString()</c>, inner chain included) still
/// goes to <c>ILogger</c> at the call site, tagged with the same correlation id
/// <see cref="NewCorrelationId"/> produced, so an operator can find it.
/// <see cref="OperationCanceledException"/> is not this method's concern — every
/// call site already filters it out before reaching here.
/// </para>
/// </remarks>
internal static class SafeErrorText
{
    /// <summary>The sentence a foreign exception is told as, before its correlation id.</summary>
    internal const string InternalErrorSentence = "An internal error occurred.";

    /// <summary>Produces text that is safe to write to a persistent field or an external response.</summary>
    /// <param name="exception">The caught exception. Never <see langword="null"/>.</param>
    /// <param name="correlationId">
    /// The id also written to the log entry that carries this exception's full detail, from
    /// <see cref="NewCorrelationId"/>.
    /// </param>
    public static string ForPersistence(Exception exception, string correlationId)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(correlationId);

        return exception is TraconException
            ? exception.Message
            : $"{InternalErrorSentence} (ref: {correlationId})";
    }

    /// <summary>Tells whether <paramref name="text"/> is the fixed text <see cref="ForPersistence"/> writes for a foreign exception.</summary>
    /// <param name="text">A recorded error message.</param>
    /// <returns><see langword="true"/> for the fixed text, whatever its correlation id.</returns>
    public static bool IsInternal(string? text)
        => text is not null && text.StartsWith(InternalErrorSentence + " (ref: ", StringComparison.Ordinal);

    /// <summary>The error code a caller is told for <paramref name="exception"/>.</summary>
    /// <param name="exception">The caught exception. Never <see langword="null"/>.</param>
    /// <returns>
    /// The <see cref="TraconException.ErrorType"/> of a Tracon exception that carries a code of its own, and
    /// <see cref="TraconErrorTypes.InternalError"/> for any other: a .NET type name is internal detail and goes only to the log.
    /// </returns>
    /// <remarks>
    /// Not the value a run row records: that is <see cref="TypeOf"/>, which the operator reads.
    /// </remarks>
    public static string CodeOf(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // A Tracon exception without a code of its own reports its type's full name as its ErrorType: that is a type
        // name all the same, and is told as the fixed code.
        return exception is TraconException traconException
               && !string.Equals(traconException.ErrorType, exception.GetType().FullName, StringComparison.Ordinal)
            ? traconException.ErrorType
            : TraconErrorTypes.InternalError;
    }

    /// <summary>The stable name a run row records for <paramref name="exception"/>.</summary>
    /// <param name="exception">The exception the run failed with.</param>
    /// <returns>
    /// The <see cref="TraconException.ErrorType"/> of a Tracon exception, so the same refusal reads the same on every path
    /// that writes it, and the full name of any other type.
    /// </returns>
    public static string TypeOf(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception is TraconException traconException
            ? traconException.ErrorType
            : exception.GetType().FullName ?? exception.GetType().Name;
    }

    /// <summary>Produces a new correlation id to tag a log entry and the safe text derived from it.</summary>
    public static string NewCorrelationId() => Guid.NewGuid().ToString("N")[..8];
}
