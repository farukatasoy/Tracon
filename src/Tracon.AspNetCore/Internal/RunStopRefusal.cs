namespace Tracon;

/// <summary>
/// Tells whether a run ended at a stop the request cannot change by being sent again, and what the caller is told.
/// </summary>
/// <remarks>
/// <para>
/// The request was understood. A <c>502</c> says "the provider is broken" and sends the caller to the wrong system, with no
/// error type to tell one stop from another. These are the run's own: a content guard blocked it, the loop reached its
/// ceiling with a criterion unsatisfied, the answer is not the structured response the agent asked for, the answer was cut
/// at the output limit the agent's model binding sets, the provider's filter left nothing to keep, or the model's API
/// cannot carry a file of the turn. The message of each is written for the caller; the run record holds the rest.
/// </para>
/// <para>
/// One place decides, because four non-streaming endpoints (the agent run, Chat Completions, Responses and replay) map the
/// same exceptions and each had its own copy of the list. The streamed answers tell the same stop inside the stream.
/// </para>
/// </remarks>
internal static class RunStopRefusal
{
    /// <summary>Gets whether <paramref name="exception"/> is a stop of the run's own.</summary>
    /// <param name="exception">What the run raised.</param>
    /// <returns><see langword="true"/> when the caller is answered <c>422</c> with the exception's error type.</returns>
    public static bool Matches(Exception exception)
        => exception is TraconContentBlockedException
            or TraconLoopUnsatisfiedException
            or TraconStructuredResponseException
            or TraconOutputTruncatedException
            or TraconContentFilteredException
            or TraconAttachmentUnsupportedException;

    /// <summary>Gets the title of the problem document for a stop of the run's own.</summary>
    /// <param name="exception">An exception for which <see cref="Matches"/> is <see langword="true"/>.</param>
    /// <returns>The title.</returns>
    public static string Title(Exception exception)
        => exception switch
        {
            TraconContentBlockedException => "Content blocked",
            TraconLoopUnsatisfiedException => "Loop not satisfied",
            TraconStructuredResponseException => "Structured response invalid",
            TraconOutputTruncatedException => "Output truncated",
            TraconAttachmentUnsupportedException => "Attachment not supported",
            _ => "Content filtered",
        };

    /// <summary>
    /// Gets the error type a failed stream reports: a stop of Tracon's own (this one, or the run budget) and a content
    /// guard that could not inspect the content keep their type; anything else is the upstream provider's failure.
    /// </summary>
    /// <param name="exception">What the run raised.</param>
    /// <returns>The error type.</returns>
    public static string StreamErrorType(Exception exception)
        => exception is TraconException stop
            && (Matches(stop) || stop is TraconRunBudgetExceededException or TraconContentGuardException)
            ? stop.ErrorType
            : TraconErrorTypes.UpstreamError;
}
