namespace Tracon;

/// <summary>A single search result.</summary>
public sealed record VectorSearchHit
{
    /// <summary>The identifier of the source the chunk belongs to.</summary>
    public required string SourceId { get; init; }

    /// <summary>The sequence number within the source.</summary>
    public required int ChunkIndex { get; init; }

    /// <summary>The chunk's text.</summary>
    public required string Content { get; init; }

    /// <summary>The cosine distance. A smaller value means closer.</summary>
    public required double Distance { get; init; }

    /// <summary>
    /// The rank score of a hybrid search; a larger value ranks higher. <see langword="null"/>
    /// when the search ranked by distance only.
    /// </summary>
    /// <remarks>
    /// The value comes from reciprocal rank fusion of the vector ranking and the keyword
    /// ranking. It orders the results of one search; it is not comparable between searches
    /// and is not a similarity.
    /// </remarks>
    public double? Score { get; init; }

    /// <summary>The optional metadata given at write time.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}
