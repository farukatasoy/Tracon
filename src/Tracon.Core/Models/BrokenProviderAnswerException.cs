using System.Net;

namespace Tracon;

/// <summary>
/// A provider answered <c>200</c> and then said, inside the answer, that it failed, or stopped before it said the
/// answer was complete.
/// </summary>
/// <remarks>
/// <para>
/// A streamed answer has sent its status line long before the model fails, so the provider reports the failure as an
/// event of the stream. A client library that skips such an event ends the stream as if the model had finished, and the
/// run would be recorded as a success with a partial answer. The provider package that reads the answer throws this
/// exception instead.
/// </para>
/// <para>
/// It is an <see cref="HttpRequestException"/> so that every reader of a failure finds the status where it already looks:
/// <see cref="HttpRequestException.StatusCode"/> holds the status the error itself named or stands for, never the
/// <c>200</c> of the answer. With no status the failure is an answer that could not be read to its end
/// (<see cref="UnreadableProviderResponse"/>), which a later try or the next model of a fallback chain can change.
/// </para>
/// </remarks>
/// <param name="message">What the provider said, in the form the client library gives an HTTP error.</param>
/// <param name="statusCode">The status the error stands for, or <see langword="null"/>.</param>
internal sealed class BrokenProviderAnswerException(string message, HttpStatusCode? statusCode)
    : HttpRequestException(message, inner: null, statusCode);
