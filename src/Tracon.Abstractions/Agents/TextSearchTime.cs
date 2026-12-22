using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>When an agent runs its file text search (<c>MemorySettings.EnableTextSearch</c>).</summary>
/// <example>
/// <code language="csharp">
/// var definition = new AgentDefinition
/// {
///     Name = "handbook",
///     Model = new ModelBinding { Provider = "openai", Model = "gpt-5.4-mini" },
///     Memory = new MemorySettings { EnableTextSearch = true, TextSearchTime = TextSearchTime.OnDemand },
/// };
/// </code>
/// </example>
[JsonConverter(typeof(JsonStringEnumConverter<TextSearchTime>))]
public enum TextSearchTime
{
    /// <summary>Searches before every agent turn and adds what it finds as context. The default.</summary>
    BeforeEachTurn,

    /// <summary>
    /// Offers the model a search tool, <c>search_files</c>. The model decides when to search and
    /// what to ask for. The call runs through the tool chain, as a tool registered in code does.
    /// </summary>
    OnDemand,
}
