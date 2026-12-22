namespace Tracon;

/// <summary>A semantic search request.</summary>
public sealed record VectorSearchRequest
{
    /// <summary>The tenant identifier.</summary>
    public required string TenantId { get; init; }

    /// <summary>The collection name.</summary>
    public required string Collection { get; init; }

    /// <summary>The embedding of the query text.</summary>
    public required ReadOnlyMemory<float> QueryEmbedding { get; init; }

    /// <summary>The number of results to return.</summary>
    public int Top { get; init; } = 5;

    /// <summary>
    /// The largest cosine distance accepted (0 = identical, 2 = opposite).
    /// No distance filter is applied when <see langword="null"/>.
    /// </summary>
    public double? MaxDistance { get; init; }

    /// <summary>
    /// The text of the query, for a keyword search that runs next to the vector search.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <see langword="null"/>, the store ranks by embedding distance only. When it is
    /// set and the store declares <see cref="IVectorSearchStore.SupportsKeywordSearch"/>,
    /// the search is hybrid: the store combines the vector ranking with a keyword ranking
    /// of this text and fills <see cref="VectorSearchHit.Score"/>. <see cref="MaxDistance"/>
    /// then limits the vector ranking only, so a chunk that holds the exact word is not
    /// dropped because its embedding is far; a store whose engine cannot tell the two
    /// rankings apart refuses the combination instead.
    /// </para>
    /// <para>
    /// Tracon sets this only when the host asks for hybrid search and the store declares
    /// support for it.
    /// </para>
    /// </remarks>
    public string? QueryText { get; init; }
}
