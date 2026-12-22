using System.Text;
using System.Text.Json;

namespace Tracon;

/// <summary>
/// The JSON form of a chunk's metadata in a store: a flat object of strings. Written and read with the DOM types of
/// <c>System.Text.Json</c>, which use no reflection.
/// </summary>
internal static class KnowledgeMetadataJson
{
    /// <summary>The JSON text of the metadata; <c>{}</c> when there is none.</summary>
    /// <param name="metadata">The metadata.</param>
    /// <returns>A JSON object.</returns>
    public static string Serialize(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return "{}";
        }

        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();

            foreach (var (key, value) in metadata)
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>The metadata a JSON object holds; <see langword="null"/> when it holds none.</summary>
    /// <param name="json">The JSON text; may be <see langword="null"/> or empty.</param>
    /// <returns>The metadata.</returns>
    public static Dictionary<string, string>? Deserialize(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, string>? result = null;

        foreach (var property in document.RootElement.EnumerateObject())
        {
            (result ??= new Dictionary<string, string>(StringComparer.Ordinal))[property.Name] =
                property.Value.GetString() ?? string.Empty;
        }

        return result;
    }
}
