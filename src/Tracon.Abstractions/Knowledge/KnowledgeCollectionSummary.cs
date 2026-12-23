namespace Tracon;

/// <summary>A knowledge collection of one tenant and how many sources it holds.</summary>
/// <remarks>
/// A collection exists while it holds a source: the first upload creates it, and deleting its last source removes it.
/// </remarks>
public sealed record KnowledgeCollectionSummary
{
    /// <summary>The collection name.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The number of sources in the collection. A source of many chunks counts once.
    /// </summary>
    public required int SourceCount { get; init; }
}
