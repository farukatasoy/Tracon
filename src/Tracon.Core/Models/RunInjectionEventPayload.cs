using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>The <see cref="RunEventCustomTypes.RunInjected"/> event payload.</summary>
internal sealed record RunInjectionEventPayload
{
    /// <summary>Gets the identifier of the injected message.</summary>
    [JsonPropertyName("injectionId")]
    public required Guid InjectionId { get; init; }

    /// <summary>Gets the length of the injected text in characters.</summary>
    [JsonPropertyName("length")]
    public required int Length { get; init; }

    /// <summary>Gets the injected text when run input recording is enabled; omitted otherwise.</summary>
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }
}
