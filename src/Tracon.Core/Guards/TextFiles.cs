using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>Reads a text file a model call carries, so the text guards read what the model reads.</summary>
internal static class TextFiles
{
    /// <summary>The most bytes of one text file the guards read; a larger file is not let through.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>The text file a content item carries: inline bytes or a <c>data:</c> address of a <c>text/*</c> type.</summary>
    /// <param name="content">The content.</param>
    /// <returns>The file, or <see langword="null"/> when the content is not one.</returns>
    public static DataContent? Find(AIContent content) => content switch
    {
        DataContent data when data.HasTopLevelMediaType("text") => data,
        UriContent { Uri: { IsAbsoluteUri: true, Scheme: "data" } } uri when uri.HasTopLevelMediaType("text")
            => new DataContent(uri.Uri.OriginalString, uri.MediaType),
        _ => null,
    };

    /// <summary>
    /// Reads the text of a file: UTF-8, or UTF-16 or UTF-32 with a byte order mark. A file that is larger than
    /// <see cref="MaxBytes"/>, declares another character set, is not valid in its encoding or holds NUL characters
    /// cannot be read as the model reads it.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="text">The text.</param>
    /// <returns><see langword="true"/> when the file was read.</returns>
    public static bool TryRead(DataContent file, out string text)
    {
        text = string.Empty;
        var data = file.Data.Span;

        if (data.Length > MaxBytes)
        {
            return false;
        }

        Encoding? marked = data switch
        {
            [0xEF, 0xBB, 0xBF, ..] => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
            [0xFF, 0xFE, 0, 0, ..] => new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true),
            [0, 0, 0xFE, 0xFF, ..] => new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true),
            [0xFF, 0xFE, ..] => new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
            [0xFE, 0xFF, ..] => new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
            _ => null,
        };

        if (marked is null && !DeclaresUtf8(file.MediaType))
        {
            return false;
        }

        var encoding = marked ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        try
        {
            text = encoding.GetString(data[(marked?.Preamble.Length ?? 0)..]);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        return !text.Contains('\0', StringComparison.Ordinal);
    }

    private static bool DeclaresUtf8(string mediaType)
        => !MediaTypeHeaderValue.TryParse(mediaType, out var parsed)
            || parsed.CharSet is not { Length: > 0 } charset
            || charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase)
            || charset.Trim('"').Equals("us-ascii", StringComparison.OrdinalIgnoreCase);
}
