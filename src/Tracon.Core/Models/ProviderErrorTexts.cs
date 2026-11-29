using System.Text;
using System.Text.RegularExpressions;

namespace Tracon;

/// <summary>
/// The words a model provider gave for rejecting a call, in the bounded form a run's error message may carry when the host
/// asked for them (<see cref="TraconObservabilityOptions.RecordProviderErrorText"/>).
/// </summary>
/// <remarks>
/// <para>
/// Every place that builds a run's error from a failure calls <see cref="Append"/>, and every reader that classifies or
/// clusters a message calls <see cref="Without"/>: this class is the one place that knows the shape of the text, so a builder
/// cannot write a second shape and a classifier cannot read one. The fingerprint and the class of the built-in classifier are
/// computed from the message WITHOUT the text, so the same fault with a different request id in the provider's words is one
/// cluster, and a provider that quotes the word "timeout" in a rejected call is not a timeout.
/// </para>
/// <para>
/// What the text goes through, in this order: the call's key is replaced (before the cut, so a cut cannot leave half of a
/// key standing), the SDK's own header line (<c>HTTP 400 (invalid_request_error: code)</c>, which the status and the code
/// of the exception already carry) is dropped, every control character and line break becomes a space, runs of spaces
/// become one, and at most <see cref="MaxLength"/> characters stay, never splitting a surrogate pair. A message with nothing
/// left gives no text. The mask replaces the credential of the call and nothing else: a provider that quotes the prompt, an
/// internal address or another secret puts it in the text, which is why the setting is off by default.
/// </para>
/// </remarks>
internal static partial class ProviderErrorTexts
{
    /// <summary>The most characters of the provider's words a run's error message keeps.</summary>
    internal const int MaxLength = 200;

    /// <summary>The words that open the text in a persisted message. The fixed sentence before it never contains them.</summary>
    internal const string Marker = " Provider said: \"";

    private const char Closing = '"';

    /// <summary>Tells whether the words of a failure may be read at all, from the status the provider answered with.</summary>
    /// <param name="status">The HTTP status the failure carried, or <see langword="null"/> when it carried none.</param>
    /// <returns>
    /// <see langword="true"/> for a <c>4xx</c> answer that is not a refusal of the caller's identity.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A failure with no status got no answer: a refused connection, a name that did not resolve, a timeout or a stream
    /// that broke. What its exception says is the HTTP client's, and it names the address the call went to
    /// (<c>Connection refused (10.0.0.5:11434)</c>), which is no sentence of the provider's. Nothing is read from it.
    /// </para>
    /// <para>
    /// A <c>5xx</c> is read as little as that. A gateway or a proxy in front of the provider writes it, and its body names
    /// what it could not reach (<c>upstream connect error ... 10.0.0.7:8080</c>): an internal address, not a sentence of the
    /// provider's. The provider's own words about a call it refused are a <c>4xx</c>.
    /// </para>
    /// <para>
    /// A <c>401</c>, <c>403</c> or <c>407</c> is a refusal of the key or of the proxy credential, and the sentence that
    /// goes with it can quote part of that credential (the OpenAI client library writes the first eight and the last four
    /// characters of a refused key) while the mask replaces only the whole value. The setting exists for the answer to a
    /// setting the provider rejected (<c>400</c>, <c>404</c>, <c>409</c>, <c>422</c>), and a credential refusal is not one.
    /// </para>
    /// </remarks>
    internal static bool IsReadable(int? status) => status is >= 400 and <= 499 and not (401 or 403 or 407);

    /// <summary>Reads the provider's words from the exception a provider client threw.</summary>
    /// <param name="original">The exception the provider client threw, whole and unmasked.</param>
    /// <param name="mask">The mask of the credential the call was made with.</param>
    /// <returns>The bounded text, or <see langword="null"/> when the exception carries no words of the provider's.</returns>
    /// <remarks>
    /// <para>
    /// The words come from the first frame of the graph that carries a status of its own, and they are read only when that
    /// status passes <see cref="IsReadable"/>. A frame with no status is not read at all: in an <see cref="AggregateException"/>
    /// that holds a refused connection and a <c>400</c>, the sentence comes from the <c>400</c> and the address of the refused
    /// connection is never in it. An aggregate's own message quotes every branch, so it is never read.
    /// </para>
    /// <para>
    /// Reading the text must never fail the call: a message that cannot be read or masked gives no text, as the logger
    /// of a failure that cannot be written gives no entry.
    /// </para>
    /// </remarks>
    internal static string? Read(Exception original, ProviderSecretMask mask)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(mask);

        try
        {
            foreach (var frame in ProviderFailureGraph.Frames(original))
            {
                if (frame is AggregateException || ProviderHttpStatus.ReadFrame(frame) is not { } status)
                {
                    continue;
                }

                return IsReadable(status) ? Shape(frame.Message, mask) : null;
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Puts a message of a provider in the form a run's error message may carry.</summary>
    /// <param name="message">The message of the frame the status was read from.</param>
    /// <param name="mask">The mask of the credential the call was made with.</param>
    /// <returns>The bounded text, or <see langword="null"/> when nothing of the provider's is left.</returns>
    internal static string? Shape(string message, ProviderSecretMask mask)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(mask);

        var cleaned = Clean(SdkHeaderPattern().Replace(mask.Apply(message), string.Empty));

        return cleaned.Length == 0 ? null : SurrogateSafeText.Prefix(cleaned, MaxLength).TrimEnd();
    }

    /// <summary>Appends the provider's words to a persisted message, when the failure carries them.</summary>
    /// <param name="message">The persisted message the failure's builder chose.</param>
    /// <param name="failure">The exception the message was built from.</param>
    /// <returns>The message and its text, or <paramref name="message"/> as it is.</returns>
    internal static string Append(string message, Exception failure)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(failure);

        return failure is ProviderInvocationException { ProviderErrorText: { Length: > 0 } text }
            ? $"{message}{Marker}{text}{Closing}"
            : message;
    }

    /// <summary>Gives a persisted message back without the provider's words.</summary>
    /// <param name="message">A run's error message.</param>
    /// <returns>The message as it is when it holds no text; otherwise the message before it.</returns>
    internal static string Without(string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var start = message.IndexOf(Marker, StringComparison.Ordinal);

        return start >= 0 && message.EndsWith(Closing) ? message[..start] : message;
    }

    private static string Clean(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = true;

        foreach (var character in text)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                if (!space)
                {
                    builder.Append(' ');
                    space = true;
                }

                continue;
            }

            builder.Append(character);
            space = false;
        }

        return builder.ToString().TrimEnd();
    }

    // "HTTP 400 (invalid_request_error: invalid_value)" opens the message of the OpenAI client, and System.ClientModel's own
    // "Service request failed. Status: 400 (Bad Request)" opens the one it writes for an answer it could not read: both say
    // what StatusCode and ProviderErrorCode already say, and neither is the provider's sentence.
    [GeneratedRegex(
        @"\A\s*(?:HTTP\s+[1-5]\d{2}\s+\([^)\r\n]{0,200}\)|Service request failed\.\s*Status:\s*[1-5]\d{2}\s+\([^)\r\n]{0,100}\))\s*",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex SdkHeaderPattern();
}
