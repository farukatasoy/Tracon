using System.Globalization;
using Anthropic.Exceptions;

namespace Tracon;

/// <summary>
/// Turns the error the Anthropic client throws for an HTTP error answer into the failure the model pipeline reads a status from.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="AnthropicApiException"/> carries the status as a property of its own and does not derive from
/// <see cref="HttpRequestException"/>. Core knows no provider SDK type: it reads <see cref="HttpRequestException.StatusCode"/>,
/// then the text of the message. The SDK's message is not a contract (it read <c>Status Code: BadRequest</c> in one release and
/// <c>400 ...</c> in the next), so the status is handed over as a value here and no layer has to find it in a sentence.
/// </para>
/// <para>
/// The translated failure is a plain <see cref="HttpRequestException"/> with the status set and the original error as its
/// inner exception, so a log still shows what the SDK threw. Its message is the SDK's without the status number the SDK
/// puts in front: the status travels as the property, and the text that is left is the service's own sentence.
/// </para>
/// </remarks>
internal static class AnthropicApiFailure
{
    /// <summary>Translates an error answer of the Anthropic API.</summary>
    /// <param name="exception">The error the Anthropic client threw.</param>
    /// <returns>The failure the model pipeline reads the status from.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    internal static HttpRequestException Translate(AnthropicApiException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return new HttpRequestException(WithoutStatusPrefix(exception), exception, exception.StatusCode);
    }

    /// <summary>The SDK's message without the status number it starts with.</summary>
    private static string WithoutStatusPrefix(AnthropicApiException exception)
    {
        var message = exception.Message;
        var prefix = ((int)exception.StatusCode).ToString(CultureInfo.InvariantCulture) + " ";

        return message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : message;
    }
}
