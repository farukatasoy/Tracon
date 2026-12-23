using System.Text.Encodings.Web;
using System.Text.Json;

namespace Tracon;

/// <summary>Finds the files of a tool result that was read back from a stored conversation.</summary>
/// <remarks>
/// A stored conversation keeps a tool result as JSON, so a file a tool returned comes back as an element with a
/// <c>data:</c> address and not as a content item. Only the shape the Microsoft.Extensions.AI serializer writes is a file
/// here: another object of a tool that happens to hold a <c>data:</c> address stays what the tool returned.
/// </remarks>
internal static class StoredToolFiles
{
    /// <summary>Builds the note that stands in for a file.</summary>
    /// <param name="name">The file's name.</param>
    /// <param name="mediaType">The file's media type.</param>
    /// <param name="bytes">The file's size.</param>
    /// <returns>The note.</returns>
    public delegate string NoteFactory(string? name, string mediaType, long bytes);

    /// <summary>Replaces the files of a stored result.</summary>
    /// <param name="result">The stored result.</param>
    /// <param name="note">Builds a note.</param>
    /// <returns>The note, the list with notes in it, or <see langword="null"/> when the result holds no file.</returns>
    public static object? WithoutFiles(JsonElement result, NoteFactory note)
    {
        if (NoteFor(result, inList: false, note) is { } only)
        {
            return only;
        }

        if (result.ValueKind != JsonValueKind.Array || !result.EnumerateArray().Any(item => NoteFor(item, inList: true, note) is not null))
        {
            return null;
        }

        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartArray();

            foreach (var item in result.EnumerateArray())
            {
                if (NoteFor(item, inList: true, note) is { } text)
                {
                    writer.WriteStartObject();
                    writer.WriteString("$type"u8, "text"u8);
                    writer.WriteString("text"u8, text);
                    writer.WriteEndObject();
                }
                else
                {
                    item.WriteTo(writer);
                }
            }

            writer.WriteEndArray();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());

        return document.RootElement.Clone();
    }

    private static string? NoteFor(JsonElement item, bool inList, NoteFactory note)
    {
        const string Scheme = "data:";
        const string Encoding = ";base64,";

        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("uri"u8, out var uri)
            || uri.ValueKind != JsonValueKind.String
            || !IsContent(item, inList)
            || uri.GetString() is not { } address
            || !address.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            || address.IndexOf(Encoding, StringComparison.OrdinalIgnoreCase) is not (> 0 and var at))
        {
            return null;
        }

        var data = address.AsSpan(at + Encoding.Length);
        var padding = data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith("=", StringComparison.Ordinal) ? 1 : 0;
        var name = item.TryGetProperty("name"u8, out var given) && given.ValueKind == JsonValueKind.String ? given.GetString() : null;

        return note(name, address[Scheme.Length..at], ((long)data.Length / 4 * 3) - padding);
    }

    // An item of a list names its type. A file that is the whole result is written without one, so its members say what it is.
    private static bool IsContent(JsonElement item, bool inList)
    {
        if (item.TryGetProperty("$type"u8, out var type))
        {
            return type.ValueKind == JsonValueKind.String && (type.ValueEquals("data"u8) || type.ValueEquals("uri"u8));
        }

        return !inList && item.EnumerateObject().All(static member =>
            member.NameEquals("uri"u8) || member.NameEquals("name"u8) || member.NameEquals("mediaType"u8)
            || member.NameEquals("annotations"u8) || member.NameEquals("additionalProperties"u8));
    }
}
