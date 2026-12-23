using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Management (operator) surface for document ingestion, semantic search, and source management.
/// </summary>
/// <remarks>
/// <para>
/// Not the agent's own job —
/// The agent side is the <c>search_knowledge</c> tool produced by
/// <see cref="VectorSearchToolFactory"/>.
/// </para>
/// <para>
/// While <see cref="IsSupported"/> is <see langword="false"/>, every method
/// throws <see cref="TraconException"/>; it does not silently return an
/// empty result.
/// </para>
/// </remarks>
internal sealed partial class KnowledgeIngestionService
{
    private readonly ITenantContext _tenantContext;
    private readonly TraconKnowledgeOptions _options;
    private readonly IVectorSearchStore? _store;
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddings;
    private readonly EmbeddingProviderAccess _access;

    /// <summary>Creates a new knowledge base service.</summary>
    /// <param name="tenantContext">The tenant context.</param>
    /// <param name="options">Knowledge base settings.</param>
    /// <param name="store">
    /// The vector store. If <see langword="null"/>, <see cref="IsSupported"/> is
    /// <see langword="false"/> (the replaceable-extension rule: no default implementation).
    /// </param>
    /// <param name="embeddings">
    /// The embedding generator. If <see langword="null"/>, <see cref="IsSupported"/>
    /// is <see langword="false"/>; the consumer must register its own provider.
    /// </param>
    /// <param name="access">
    /// The tenant's provider checks every embedding call passes. When
    /// <see langword="null"/>, a check that reads no policy store is used.
    /// </param>
    /// <exception cref="ArgumentNullException">A required dependency is <see langword="null"/>.</exception>
    public KnowledgeIngestionService(
        ITenantContext tenantContext,
        IOptions<TraconKnowledgeOptions> options,
        IVectorSearchStore? store = null,
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null,
        EmbeddingProviderAccess? access = null)
    {
        ArgumentNullException.ThrowIfNull(tenantContext);
        ArgumentNullException.ThrowIfNull(options);

        _tenantContext = tenantContext;
        _options = options.Value;
        _store = store;
        _embeddings = embeddings;
        _access = access ?? new EmbeddingProviderAccess(options, embeddings);
    }

    /// <summary>
    /// Whether the knowledge base is supported in this setup.
    /// </summary>
    /// <remarks>
    /// <see langword="true"/> only while both an <see cref="IVectorSearchStore"/>
    /// AND an
    /// <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c> are registered.
    /// </remarks>
    public bool IsSupported => _store is not null && _embeddings is not null;

    /// <summary>
    /// Whether a search in <paramref name="mode"/> (the host's mode when <see langword="null"/>) asks for keyword
    /// search from a store that cannot do it. Such a search is refused, never run by vector alone.
    /// </summary>
    /// <param name="mode">The mode the caller asked for.</param>
    /// <returns><see langword="true"/> when the search must be refused.</returns>
    public bool RefusesMode(KnowledgeSearchMode? mode)
        => (mode ?? _options.SearchMode) == KnowledgeSearchMode.Hybrid && _store is { SupportsKeywordSearch: false };

    /// <summary>
    /// Ingests a document: chunks it (if not given), embeds it (if not given), and writes it.
    /// </summary>
    /// <param name="collection">The collection name.</param>
    /// <param name="sourceId">The source identity. Re-ingesting with the same identity replaces the old one.</param>
    /// <param name="text">
    /// Raw text. If given, it is chunked with
    /// <see cref="TraconKnowledgeOptions.ChunkSize"/>,
    /// <see cref="TraconKnowledgeOptions.ChunkOverlap"/>,
    /// <see cref="TraconKnowledgeOptions.ChunkUnit"/> and
    /// <see cref="TraconKnowledgeOptions.SplitOnMarkdownHeadings"/>, and each chunk is
    /// embedded. Cannot be given together with <paramref name="chunks"/>.
    /// </param>
    /// <param name="chunks">
    /// Ready-made chunks. Chunks with an empty <see cref="VectorChunk.Embedding"/>
    /// are embedded here; chunks that already have one are written AS IS (the
    /// consumer may bring its own embedding). Cannot be given together with
    /// <paramref name="text"/>.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of chunks written.</returns>
    /// <exception cref="TraconException"><see cref="IsSupported"/> is <see langword="false"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Neither <paramref name="text"/> nor <paramref name="chunks"/> is given,
    /// both are given, or a chunk's embedding length does not match the store's dimension.
    /// </exception>
    public async ValueTask<int> IngestAsync(
        string collection,
        string sourceId,
        string? text,
        IReadOnlyList<VectorChunk>? chunks,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        RequireValidCollectionName(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        RequireSupported();

        if (string.IsNullOrEmpty(text) == (chunks is null or []))
        {
            throw new ArgumentException(
                $"Either {nameof(text)} or {nameof(chunks)} must be given; not both, and not neither.",
                nameof(text));
        }

        var prepared = text is not null
            ? await EmbedTextAsync(text, cancellationToken).ConfigureAwait(false)
            : await EmbedMissingAsync(chunks!, cancellationToken).ConfigureAwait(false);

        foreach (var chunk in prepared)
        {
            if (chunk.Embedding.Length != _store!.Dimensions)
            {
                throw new ArgumentException(
                    $"Chunk {chunk.Index} embedding length ({chunk.Embedding.Length}) does not match " +
                    $"the store dimension ({_store.Dimensions}).",
                    nameof(chunks));
            }
        }

        await _store!.UpsertAsync(_tenantContext.TenantId, collection, sourceId, prepared, cancellationToken)
            .ConfigureAwait(false);

        return prepared.Count;
    }

    /// <summary>Embeds a query text and returns the chunks ranked for it.</summary>
    /// <param name="collection">The collection name.</param>
    /// <param name="query">The query text.</param>
    /// <param name="top">How many results to return. If not given, <see cref="TraconKnowledgeOptions.MaxResults"/>.</param>
    /// <param name="mode">How to rank. If not given, <see cref="TraconKnowledgeOptions.SearchMode"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Results sorted by ascending distance, or by descending score in hybrid mode.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="top"/> is given and is less than 1.</exception>
    /// <exception cref="TraconException">
    /// <see cref="IsSupported"/> is <see langword="false"/>, or the mode is refused (<see cref="RefusesMode"/>).
    /// </exception>
    public async ValueTask<IReadOnlyList<VectorSearchHit>> SearchAsync(
        string collection,
        string query,
        int? top = null,
        KnowledgeSearchMode? mode = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        RequireValidCollectionName(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(top ?? 1, 1, nameof(top));
        RequireSupported();

        if (RefusesMode(mode))
        {
            throw new TraconException(KnowledgeSearchRefusal.Message);
        }

        var hybrid = (mode ?? _options.SearchMode) == KnowledgeSearchMode.Hybrid;
        var queryEmbedding = await GenerateAsync(query, cancellationToken).ConfigureAwait(false);

        return await _store!.SearchAsync(
            new VectorSearchRequest
            {
                TenantId = _tenantContext.TenantId,
                Collection = collection,
                QueryEmbedding = queryEmbedding,
                QueryText = hybrid ? query : null,
                Top = top ?? _options.MaxResults,
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes all chunks of a source.</summary>
    /// <param name="collection">The collection name.</param>
    /// <param name="sourceId">The source identity to delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of chunks deleted.</returns>
    /// <exception cref="TraconException"><see cref="IsSupported"/> is <see langword="false"/>.</exception>
    public ValueTask<int> DeleteSourceAsync(string collection, string sourceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        RequireValidCollectionName(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        RequireSupported();

        return _store!.DeleteSourceAsync(_tenantContext.TenantId, collection, sourceId, cancellationToken);
    }

    /// <summary>Lists the current tenant's collections and their source counts.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The collections, ordered by name.</returns>
    /// <exception cref="TraconException"><see cref="IsSupported"/> is <see langword="false"/>.</exception>
    public ValueTask<IReadOnlyList<KnowledgeCollectionSummary>> ListCollectionsAsync(CancellationToken cancellationToken = default)
    {
        RequireSupported();

        return _store!.ListCollectionsAsync(_tenantContext.TenantId, cancellationToken);
    }

    /// <summary>Lists all sources in a collection.</summary>
    /// <param name="collection">The collection name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The source identities.</returns>
    /// <exception cref="TraconException"><see cref="IsSupported"/> is <see langword="false"/>.</exception>
    public ValueTask<IReadOnlyList<string>> ListSourcesAsync(string collection, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        RequireValidCollectionName(collection);
        RequireSupported();

        return _store!.ListSourcesAsync(_tenantContext.TenantId, collection, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<VectorChunk>> EmbedTextAsync(string text, CancellationToken cancellationToken)
    {
        var pieces = TextChunker.Split(
            text,
            _options.ChunkSize,
            _options.ChunkOverlap,
            _options.ChunkUnit,
            _options.SplitOnMarkdownHeadings);

        if (pieces.Count == 0)
        {
            return [];
        }

        var generated = await EmbedAsync(pieces, cancellationToken).ConfigureAwait(false);
        var result = new List<VectorChunk>(pieces.Count);

        for (var index = 0; index < pieces.Count; index++)
        {
            result.Add(new VectorChunk
            {
                Index = index,
                Content = pieces[index],
                Embedding = generated[index].Vector,
            });
        }

        return result;
    }

    private async ValueTask<IReadOnlyList<VectorChunk>> EmbedMissingAsync(
        IReadOnlyList<VectorChunk> chunks,
        CancellationToken cancellationToken)
    {
        var toEmbed = new List<int>();

        for (var i = 0; i < chunks.Count; i++)
        {
            if (chunks[i].Embedding.IsEmpty)
            {
                toEmbed.Add(i);
            }
        }

        if (toEmbed.Count == 0)
        {
            return chunks;
        }

        var generated = await EmbedAsync(toEmbed.Select(i => chunks[i].Content), cancellationToken).ConfigureAwait(false);

        var result = chunks.ToArray();

        for (var i = 0; i < toEmbed.Count; i++)
        {
            var chunk = result[toEmbed[i]];
            result[toEmbed[i]] = chunk with { Embedding = generated[i].Vector };
        }

        return result;
    }

    private async ValueTask<ReadOnlyMemory<float>> GenerateAsync(string text, CancellationToken cancellationToken)
    {
        var generated = await EmbedAsync([text], cancellationToken).ConfigureAwait(false);
        return generated[0].Vector;
    }

    /// <summary>The one place this service embeds text: the tenant's provider checks run first.</summary>
    private async ValueTask<GeneratedEmbeddings<Embedding<float>>> EmbedAsync(
        IEnumerable<string> values,
        CancellationToken cancellationToken)
    {
        await _access.EnsureAllowedAsync(_tenantContext.TenantId, cancellationToken).ConfigureAwait(false);

        return await _embeddings!.GenerateAsync(values, options: null, cancellationToken).ConfigureAwait(false);
    }

    private void RequireSupported()
    {
        if (!IsSupported)
        {
            throw new TraconException(
                "Knowledge base not supported: a vector search store (the Tracon.PostgreSql package: UsePostgreSql() with EnableKnowledge on, " +
                "UseVectorDataKnowledgeStore() over your VectorData store, or your own IVectorSearchStore) AND an " +
                "IEmbeddingGenerator<string, Embedding<float>> must both be registered.");
        }
    }

    /// <summary>
    /// Confirms that the collection name is a safe identifier. The name is
    /// passed to the query as a PARAMETER (not a SQL injection path), but since
    /// it may come from the interface it is NOT ACCEPTED as free-form text.
    /// </summary>
    /// <exception cref="ArgumentException">The name does not match the pattern.</exception>
    internal static void RequireValidCollectionName(string collection)
    {
        if (!ValidCollectionName().IsMatch(collection))
        {
            throw new ArgumentException(
                $"'{collection}' is not a valid collection name. It may only contain letters, digits, " +
                "underscores, and hyphens.",
                nameof(collection));
        }
    }

    [GeneratedRegex("^[a-zA-Z0-9_-]+\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ValidCollectionName();
}
