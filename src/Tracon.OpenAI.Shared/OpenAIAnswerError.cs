using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Tracon;

/// <summary>Reads the error object an OpenAI-shaped answer can carry, and names the status it stands for.</summary>
internal static class OpenAIAnswerError
{
    /// <summary>Throws when a buffered answer carries an error object.</summary>
    /// <param name="answer">The body of a <c>200</c> answer.</param>
    /// <exception cref="BrokenProviderAnswerException">The answer says the generation failed.</exception>
    internal static void ThrowWhenFailed(ReadOnlyMemory<byte> answer)
    {
        if (HasValue(answer.Span, "\"error\""u8) && Read(answer) is { } failure)
        {
            throw failure;
        }
    }

    /// <summary>Tells whether some member of this name has a value other than <c>null</c>, without parsing the text.</summary>
    /// <param name="json">The JSON text.</param>
    /// <param name="quotedName">The member name with its quotes.</param>
    /// <returns><see langword="true"/> when one does. A quote inside a JSON string is escaped, so a value never matches.</returns>
    internal static bool HasValue(ReadOnlySpan<byte> json, ReadOnlySpan<byte> quotedName)
    {
        while (json.IndexOf(quotedName) is var index and >= 0)
        {
            json = json[(index + quotedName.Length)..].TrimStart(" \t\r\n"u8);

            if (json is [(byte)':', ..])
            {
                json = json[1..].TrimStart(" \t\r\n"u8);

                if (json is not [] && !json.StartsWith("null"u8))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Reads the failure an answer or one event of a stream reports.</summary>
    /// <param name="json">The JSON text of a whole answer or of one event.</param>
    /// <returns>The failure, or <see langword="null"/> when the text is not JSON or reports none.</returns>
    /// <remarks>
    /// Four places, all at a fixed depth: <c>error</c> at the top (a Chat Completions event, a buffered answer of either
    /// API, a Responses <c>error</c> event of a compatible server), the top of the event itself (a Responses
    /// <c>error</c> event), and <c>response.error</c> (a <c>response.failed</c> event). An <c>error</c> anywhere else is
    /// part of the answer: a failed tool call of a hosted tool does not fail the response.
    /// </remarks>
    internal static BrokenProviderAnswerException? Read(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("error"u8, out var error) && error.ValueKind is JsonValueKind.Object or JsonValueKind.String)
            {
                return Describe(error);
            }

            return Text(root, "type"u8) switch
            {
                "error" => Describe(root),
                "response.failed" => root.TryGetProperty("response"u8, out var response)
                    && response.ValueKind == JsonValueKind.Object
                    && response.TryGetProperty("error"u8, out var failed)
                    && failed.ValueKind == JsonValueKind.Object
                        ? Describe(failed)
                        : new BrokenProviderAnswerException("The provider reported that the response failed and gave no reason.", statusCode: null),
                _ => null,
            };
        }
        catch (JsonException)
        {
            // Not JSON: the client library reads the same text and reports it as an unreadable answer.
            return null;
        }
    }

    private static BrokenProviderAnswerException Describe(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String)
        {
            return new BrokenProviderAnswerException(
                $"The provider ended its answer with an error.\n\n{error.GetString()}",
                statusCode: null);
        }

        // A Responses error event is called "error" itself; that is the event's name, not a kind of error.
        var type = Text(error, "type"u8) is { } named and not "error" ? named : null;
        var code = Text(error, "code"u8);
        var message = Text(error, "message"u8);
        var status = StatusOf(error, type, code);

        // The form the client library gives an HTTP error: "HTTP 429 (type: code)", an empty line, the message. The reader of the
        // provider's code and the reader of its words know that form.
        var kind = string.Join(": ", new[] { type, code }.Where(static part => !string.IsNullOrEmpty(part)));
        var head = status is { } known
            ? $"HTTP {((int)known).ToString(CultureInfo.InvariantCulture)}"
            : "The provider ended its answer with an error";

        return new BrokenProviderAnswerException(
            (kind.Length > 0 ? $"{head} ({kind})" : head) + (message is { Length: > 0 } ? $"\n\n{message}" : string.Empty),
            status);
    }

    // The status is the one the error names (a gateway writes a number into "code" or "status") or the one the API answers
    // for the same kind of error when it fails before the stream starts. A server error and an unknown word get none: the
    // answer broke off, and nobody said with which status.
    private static HttpStatusCode? StatusOf(JsonElement error, string? type, string? code)
    {
        foreach (var name in (ReadOnlySpan<string>)["status", "code"])
        {
            if (error.TryGetProperty(name, out var value)
                && (value.ValueKind == JsonValueKind.Number ? value.TryGetInt32(out var number) : int.TryParse(Text(value), NumberStyles.None, CultureInfo.InvariantCulture, out number))
                && number is >= 400 and <= 599)
            {
                return (HttpStatusCode)number;
            }
        }

        foreach (var word in (ReadOnlySpan<string?>)[code, type])
        {
            switch (word)
            {
                case "rate_limit_exceeded" or "rate_limit_error" or "insufficient_quota" or "tokens" or "requests":
                    return HttpStatusCode.TooManyRequests;
                case TraconErrorTypes.InvalidRequestError or "invalid_prompt" or "context_length_exceeded" or "content_policy_violation":
                    return HttpStatusCode.BadRequest;
                case "authentication_error" or "invalid_api_key":
                    return HttpStatusCode.Unauthorized;
                case "permission_error" or "permission_denied":
                    return HttpStatusCode.Forbidden;
                case TraconErrorTypes.NotFoundError or TraconErrorTypes.ModelNotFound:
                    return HttpStatusCode.NotFound;
                default:
                    continue;
            }
        }

        return null;
    }

    private static string? Text(JsonElement owner, ReadOnlySpan<byte> name)
        => owner.TryGetProperty(name, out var value) ? Text(value) : null;

    private static string? Text(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
}
