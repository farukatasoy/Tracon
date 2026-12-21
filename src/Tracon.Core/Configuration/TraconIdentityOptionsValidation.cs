using System.Net.Http;

namespace Tracon;

/// <summary>The start-up check of <see cref="TraconIdentityOptions"/>.</summary>
/// <remarks>
/// Every value ends up in a header name, a header value or a WebSocket sub-protocol. A value outside the rules would
/// either be refused by the HTTP stack on the first request (a host that looks healthy and cannot deliver a webhook) or
/// split a header (a line break), so the host refuses to start and names the member.
/// </remarks>
internal static class TraconIdentityOptionsValidation
{
    private const string Owner = $"{nameof(TraconOptions)}.{nameof(TraconOptions.Identity)}";

    /// <summary>The longest MCP implementation name or version.</summary>
    internal const int MaxImplementationTextLength = 64;

    /// <summary>The longest API key prefix, set or derived.</summary>
    internal const int MaxApiKeyPrefixLength = 16;

    /// <summary>Adds a failure for every value outside its rule.</summary>
    /// <param name="identity">The options to check; <see langword="null"/> is itself a failure.</param>
    /// <param name="failures">The failure list, created on the first failure.</param>
    internal static void Validate(TraconIdentityOptions? identity, ref List<string>? failures)
    {
        if (identity is null)
        {
            (failures ??= []).Add($"{Owner} cannot be null.");

            return;
        }

        if (!IsWord(identity.Name, 1, 32, upperAllowed: true, separator: '-'))
        {
            (failures ??= []).Add(
                $"{Owner}.{nameof(TraconIdentityOptions.Name)} must be 1 to 32 characters: an ASCII letter, then ASCII " +
                "letters, digits and '-'.");
        }

        if (identity.HeaderPrefix is not null && !IsWord(identity.HeaderPrefix, 1, 48, upperAllowed: true, separator: '-'))
        {
            (failures ??= []).Add(
                $"{Owner}.{nameof(TraconIdentityOptions.HeaderPrefix)} must be 1 to 48 characters: an ASCII letter, then " +
                "ASCII letters, digits and '-'.");
        }

        if (identity.ProtocolPrefix is not null && !IsWord(identity.ProtocolPrefix, 1, 32, upperAllowed: false, separator: '-'))
        {
            (failures ??= []).Add(
                $"{Owner}.{nameof(TraconIdentityOptions.ProtocolPrefix)} must be 1 to 32 characters: a lower-case ASCII " +
                "letter, then lower-case ASCII letters, digits and '-'.");
        }

        if (identity.ApiKeyPrefix is not null && !IsValidApiKeyPrefix(identity.ApiKeyPrefix))
        {
            (failures ??= []).Add(
                $"{Owner}.{nameof(TraconIdentityOptions.ApiKeyPrefix)} must be 2 to 16 characters: a lower-case ASCII " +
                "letter, then lower-case ASCII letters, digits and '_', ending in '_'.");
        }

        foreach (var legacyPrefix in identity.LegacyApiKeyPrefixes)
        {
            if (!IsValidApiKeyPrefix(legacyPrefix))
            {
                (failures ??= []).Add(
                    $"{Owner}.{nameof(TraconIdentityOptions.LegacyApiKeyPrefixes)} entry '{legacyPrefix}' must be 2 to " +
                    "16 characters: a lower-case ASCII letter, then lower-case ASCII letters, digits and '_', ending in '_'.");
            }
        }

        // A prefix derived from a long name obeys the same bound as one set on its own: a key's display prefix (the prefix
        // and nine characters) is stored in a column of 32 characters on SQL Server, and a longer one fails every insert.
        if (identity.ApiKeyPrefix is null
            && identity.Name is { Length: > 0 }
            && identity.EffectiveApiKeyPrefix.Length > MaxApiKeyPrefixLength)
        {
            (failures ??= []).Add(
                $"{Owner}.{nameof(TraconIdentityOptions.Name)} derives the API key prefix " +
                $"'{identity.EffectiveApiKeyPrefix}', longer than {MaxApiKeyPrefixLength} characters. Set " +
                $"{Owner}.{nameof(TraconIdentityOptions.ApiKeyPrefix)} to a shorter prefix.");
        }

        if (identity.UserAgent is not null && !IsUserAgent(identity.UserAgent))
        {
            (failures ??= []).Add(
                $"{Owner}.{nameof(TraconIdentityOptions.UserAgent)} must be a valid User-Agent header value, such as " +
                "'Acme/1.0'.");
        }

        AddWhenNotImplementationText(identity.McpServerName, nameof(TraconIdentityOptions.McpServerName), ref failures);
        AddWhenNotImplementationText(identity.McpServerVersion, nameof(TraconIdentityOptions.McpServerVersion), ref failures);
        AddWhenNotImplementationText(identity.McpClientName, nameof(TraconIdentityOptions.McpClientName), ref failures);
        AddWhenNotImplementationText(identity.McpClientVersion, nameof(TraconIdentityOptions.McpClientVersion), ref failures);
    }

    /// <summary>Whether the value is a valid API key prefix (2 to 16 chars, lower-case letter then letters/digits/'_', ending in '_').</summary>
    private static bool IsValidApiKeyPrefix(string? value)
        => value is not null
           && value.EndsWith('_')
           && IsWord(value, 2, MaxApiKeyPrefixLength, upperAllowed: false, separator: '_');

    /// <summary>Whether the value is a letter followed by letters, digits and the separator, within the length bounds.</summary>
    private static bool IsWord(string? value, int minLength, int maxLength, bool upperAllowed, char separator)
    {
        if (value is null || value.Length < minLength || value.Length > maxLength)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            var letter = char.IsAsciiLetterLower(ch) || (upperAllowed && char.IsAsciiLetterUpper(ch));

            if (i == 0 ? !letter : !(letter || char.IsAsciiDigit(ch) || ch == separator))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the HTTP stack accepts the value as a <c>User-Agent</c> header.</summary>
    private static bool IsUserAgent(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            return false;
        }

        using var probe = new HttpRequestMessage();

        return probe.Headers.UserAgent.TryParseAdd(value);
    }

    /// <summary>Adds the failure for an MCP name or version that is blank, too long or holds a control character.</summary>
    private static void AddWhenNotImplementationText(string? value, string member, ref List<string>? failures)
    {
        if (value is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(value)
            || value.Length > MaxImplementationTextLength
            || value.AsSpan().ContainsAnyInRange('\0', '\u001F')
            || value.Contains('\u007F', StringComparison.Ordinal))
        {
            (failures ??= []).Add(
                $"{Owner}.{member} must be 1 to {MaxImplementationTextLength} characters with no control character.");
        }
    }
}
