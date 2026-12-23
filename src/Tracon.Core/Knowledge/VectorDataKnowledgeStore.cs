using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.VectorData;

namespace Tracon;

/// <summary>
/// The knowledge base in a host's <c>Microsoft.Extensions.VectorData.VectorStore</c>: one collection that holds every
/// tenant's chunks, filtered by tenant and knowledge collection on every call. Set up with
/// <c>UseVectorDataKnowledgeStore</c>.
/// </summary>
/// <remarks>
/// <para>
/// The connector translates the filter, and Tracon cannot test every connector. So every record a call reads back is
/// checked against the tenant, the collection and the source the filter named, and one outside them fails the call:
/// nothing of it is returned, logged or deleted. No search runs without a filter, and nothing is filtered in memory
/// instead.
/// </para>
/// <para>
/// The collection is used through the dynamic (dictionary) API, so no reflection over a record type is needed and the
/// store works under Native AOT.
/// </para>
/// <para>
/// A vector store has no transaction. An upload writes the new chunks first and then removes the ones the source no
/// longer has, so a search never finds a source empty while it is rewritten; uploads of one source wait for each
/// other inside one process.
/// </para>
/// </remarks>
internal sealed class VectorDataKnowledgeStore : IVectorSearchStore, IDisposable
{
    /// <summary>How many records one read returns and one write or delete carries.</summary>
    private const int PageSize = 200;

    /// <summary>The constant of reciprocal rank fusion, as the PostgreSQL store uses it.</summary>
    private const int RankFusionConstant = 60;

    private const int LockStripes = 32;

    private readonly VectorStore _store;
    private readonly string _collectionName;
    private readonly VectorStoreCollectionDefinition _definition;
    private readonly VectorDataKnowledgeDistance _distance;
    private readonly TimeProvider _time;
    private readonly Lock _collectionGate = new();

    // The gates are never disposed, on purpose: their wait handles are never read, so they hold nothing to release,
    // and a call inside one when the container disposes the store still has to release it.
    private readonly SemaphoreSlim _creation = new(1, 1);
    private readonly SemaphoreSlim[] _writes = [.. Enumerable.Range(0, LockStripes).Select(static _ => new SemaphoreSlim(1, 1))];
    private VectorStoreCollection<object, Dictionary<string, object?>>? _collection;
    private volatile bool _exists;

    /// <summary>Creates the store over a host's vector store.</summary>
    /// <param name="store">The host's vector store.</param>
    /// <param name="dimensions">The embedding size.</param>
    /// <param name="options">The settings.</param>
    /// <param name="time">The clock of the write times; the system clock when <see langword="null"/>.</param>
    public VectorDataKnowledgeStore(
        VectorStore store,
        int dimensions,
        TraconVectorDataKnowledgeOptions options,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(dimensions, 1);

        _store = store;
        _collectionName = options.CollectionName;
        _distance = options.Distance;
        _definition = VectorDataKnowledgeSchema.CreateDefinition(
            dimensions,
            options.Distance == VectorDataKnowledgeDistance.CosineDistance
                ? DistanceFunction.CosineDistance
                : DistanceFunction.CosineSimilarity);
        _time = time ?? TimeProvider.System;
        Dimensions = dimensions;
    }

    /// <summary>Builds the store a host asked for, from its container.</summary>
    /// <param name="provider">The service provider.</param>
    /// <returns>The store; never <see langword="null"/>.</returns>
    /// <exception cref="InvalidOperationException">No <see cref="VectorStore"/> is registered.</exception>
    public static VectorDataKnowledgeStore Create(IServiceProvider provider)
    {
        var store = provider.GetService<VectorStore>()
            ?? throw new InvalidOperationException(
                "UseVectorDataKnowledgeStore() needs a vector store: register a " +
                "Microsoft.Extensions.VectorData.VectorStore in the service collection.");

        return new VectorDataKnowledgeStore(
            store,
            provider.GetRequiredService<IOptions<TraconKnowledgeOptions>>().Value.Dimensions,
            provider.GetRequiredService<IOptions<TraconVectorDataKnowledgeOptions>>().Value,
            provider.GetService<TimeProvider>());
    }

    /// <inheritdoc />
    public int Dimensions { get; }

    /// <inheritdoc />
    public bool SupportsKeywordSearch => KeywordSearch() is not null;

    private VectorStoreCollection<object, Dictionary<string, object?>> Collection
    {
        get
        {
            lock (_collectionGate)
            {
                return _collection ??= _store.GetDynamicCollection(_collectionName, _definition);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask UpsertAsync(
        string tenantId,
        string collection,
        string sourceId,
        IReadOnlyList<VectorChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        var tenant = AmbientTenantScope.Normalize(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(chunks);
        RequireWritable(chunks);
        cancellationToken.ThrowIfCancellationRequested();

        var records = Records(tenant, collection, sourceId, chunks);
        var gate = WriteGate(tenant, collection, sourceId);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (records.Count == 0)
            {
                await DeleteRecordsAsync(tenant, collection, sourceId, cancellationToken).ConfigureAwait(false);

                return;
            }

            await EnsureCollectionAsync(cancellationToken).ConfigureAwait(false);

            foreach (var batch in records.Chunk(PageSize))
            {
                await Collection.UpsertAsync(batch, cancellationToken).ConfigureAwait(false);
            }

            await DeleteOtherRecordsAsync(
                tenant,
                collection,
                sourceId,
                records.Select(KeyOf).ToHashSet(),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<VectorSearchHit>> SearchAsync(
        VectorSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tenant = AmbientTenantScope.Normalize(request.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Collection, nameof(request));
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Top, 1, nameof(request));
        cancellationToken.ThrowIfCancellationRequested();

        var hybrid = request.QueryText is null ? null : KeywordSearch();
        var words = hybrid is null ? [] : KeywordQueryTerms.From(request.QueryText!);

        // The keyword ranking of a connector cannot be told apart from its vector ranking, so a maximum distance
        // could only drop keyword matches or let far chunks through. Neither is what the request asked for.
        if (words.Length > 0 && request.MaxDistance is not null)
        {
            throw new NotSupportedException(
                "A hybrid search over a VectorData store takes no MaxDistance: the connector returns one combined " +
                "score and does not say which ranking found a chunk. Set MaxDistance to null, or search by vector.");
        }

        if (!await ExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        if (words.Length > 0)
        {
            return await HybridSearchAsync(hybrid!, request, tenant, words, cancellationToken).ConfigureAwait(false);
        }

        var hits = await VectorSearchAsync(request, tenant, cancellationToken).ConfigureAwait(false);

        // A hybrid request whose text holds no word ranks by vector alone and still carries a score: the score the
        // vector ranking alone would give in reciprocal rank fusion.
        return hybrid is null
            ? hits
            : [.. hits.Select(static (hit, rank) => hit with { Score = 1d / (RankFusionConstant + rank + 1) })];
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteSourceAsync(
        string tenantId,
        string collection,
        string sourceId,
        CancellationToken cancellationToken = default)
    {
        var tenant = AmbientTenantScope.Normalize(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        cancellationToken.ThrowIfCancellationRequested();

        var gate = WriteGate(tenant, collection, sourceId);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await DeleteRecordsAsync(tenant, collection, sourceId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> ListSourcesAsync(
        string tenantId,
        string collection,
        CancellationToken cancellationToken = default)
    {
        var tenant = AmbientTenantScope.Normalize(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        cancellationToken.ThrowIfCancellationRequested();

        if (!await ExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var sources = new SortedSet<string>(StringComparer.Ordinal);

        await foreach (var record in ReadAsync(VectorDataKnowledgeSchema.Heads(tenant, collection), cancellationToken)
            .ConfigureAwait(false))
        {
            RequireInside(record, tenant, collection, sourceId: null);
            sources.Add(Text(record, VectorDataKnowledgeSchema.SourceField));
        }

        return [.. sources];
    }

    /// <inheritdoc />
    /// <remarks>
    /// A vector store has no grouping, so the head record of every source of the tenant is read and counted: the cost
    /// grows with the number of sources.
    /// </remarks>
    public async ValueTask<IReadOnlyList<KnowledgeCollectionSummary>> ListCollectionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var tenant = AmbientTenantScope.Normalize(tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!await ExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        // A rewrite that failed can leave two head records of one source, so the sources are counted, not the records.
        var collections = new SortedDictionary<string, HashSet<string>>(StringComparer.Ordinal);

        await foreach (var record in ReadAsync(VectorDataKnowledgeSchema.TenantHeads(tenant), cancellationToken)
            .ConfigureAwait(false))
        {
            RequireInside(record, tenant, collection: null, sourceId: null);

            var name = Text(record, VectorDataKnowledgeSchema.CollectionField);

            if (!collections.TryGetValue(name, out var sources))
            {
                collections.Add(name, sources = new HashSet<string>(StringComparer.Ordinal));
            }

            sources.Add(Text(record, VectorDataKnowledgeSchema.SourceField));
        }

        return [.. collections.Select(static entry => new KnowledgeCollectionSummary { Name = entry.Key, SourceCount = entry.Value.Count })];
    }

    /// <inheritdoc />
    public void Dispose() => _collection?.Dispose();

    private static string Text(Dictionary<string, object?> record, string field)
        => record.TryGetValue(field, out var value) && value is string text ? text : string.Empty;

    /// <summary>
    /// Fails the call when a record is not one the filter asked for. The message carries nothing of the record: its
    /// content may belong to another tenant.
    /// </summary>
    private static void RequireInside(Dictionary<string, object?> record, string tenant, string? collection, string? sourceId)
    {
        if (!string.Equals(Text(record, VectorDataKnowledgeSchema.TenantField), tenant, StringComparison.Ordinal)
            || (collection is not null
                && !string.Equals(Text(record, VectorDataKnowledgeSchema.CollectionField), collection, StringComparison.Ordinal))
            || (sourceId is not null
                && !string.Equals(Text(record, VectorDataKnowledgeSchema.SourceField), sourceId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The vector store returned a knowledge record outside the tenant, collection or source the filter " +
                "names. The operation stopped and the record was not used. Check how the connector translates the filter.");
        }
    }

    private static VectorSearchHit Hit(Dictionary<string, object?> record, double distance, double? score)
        => new()
        {
            SourceId = Text(record, VectorDataKnowledgeSchema.SourceField),
            ChunkIndex = Convert.ToInt32(record[VectorDataKnowledgeSchema.ChunkIndexField], CultureInfo.InvariantCulture),
            Content = Text(record, VectorDataKnowledgeSchema.ContentField),
            Metadata = KnowledgeMetadataJson.Deserialize(record.GetValueOrDefault(VectorDataKnowledgeSchema.MetadataField) as string),
            Distance = distance,
            Score = score,
        };

    // A connector that hands a key back as something else would make every key look new or gone; the write paths
    // delete by these keys, so such a connector stops the call instead.
    private static Guid KeyOf(Dictionary<string, object?> record)
        => record.GetValueOrDefault(VectorDataKnowledgeSchema.KeyField) is Guid key
            ? key
            : throw new InvalidOperationException("The vector store returned a knowledge record without its Guid key.");

    private static double Score(VectorSearchResult<Dictionary<string, object?>> result)
        => result.Score
            ?? throw new InvalidOperationException("The vector store returned a search result without a score.");

    private static ReadOnlyMemory<float> Embedding(Dictionary<string, object?> record)
        => record.GetValueOrDefault(VectorDataKnowledgeSchema.EmbeddingField) switch
        {
            ReadOnlyMemory<float> vector => vector,
            Embedding<float> embedding => embedding.Vector,
            float[] array => array,
            _ => throw new InvalidOperationException("The vector store did not return the embedding of a search result."),
        };

    private static double CosineDistanceOf(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        if (left.Length != right.Length)
        {
            throw new InvalidOperationException("The vector store returned an embedding of another size.");
        }

        double dot = 0, leftNorm = 0, rightNorm = 0;

        for (var i = 0; i < left.Length; i++)
        {
            dot += (double)left[i] * right[i];
            leftNorm += (double)left[i] * left[i];
            rightNorm += (double)right[i] * right[i];
        }

        return 1d - (dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm)));
    }

    private IKeywordHybridSearchable<Dictionary<string, object?>>? KeywordSearch()
        => Collection.GetService(typeof(IKeywordHybridSearchable<Dictionary<string, object?>>))
            as IKeywordHybridSearchable<Dictionary<string, object?>>;

    private async ValueTask<IReadOnlyList<VectorSearchHit>> VectorSearchAsync(
        VectorSearchRequest request,
        string tenant,
        CancellationToken cancellationToken)
    {
        var options = new VectorSearchOptions<Dictionary<string, object?>>
        {
            Filter = VectorDataKnowledgeSchema.InCollection(tenant, request.Collection),
        };
        var hits = new List<VectorSearchHit>();

        await foreach (var result in Collection
            .SearchAsync(request.QueryEmbedding, request.Top, options, cancellationToken)
            .ConfigureAwait(false))
        {
            RequireInside(result.Record, tenant, request.Collection, sourceId: null);

            var distance = _distance == VectorDataKnowledgeDistance.CosineDistance ? Score(result) : 1d - Score(result);

            hits.Add(Hit(result.Record, distance, score: null));
        }

        return
        [
            .. hits
                .Where(hit => request.MaxDistance is not { } maximum || hit.Distance <= maximum)
                .OrderBy(static hit => hit.Distance)
                .ThenBy(static hit => hit.SourceId, StringComparer.Ordinal)
                .ThenBy(static hit => hit.ChunkIndex),
        ];
    }

    private static async ValueTask<IReadOnlyList<VectorSearchHit>> HybridSearchAsync(
        IKeywordHybridSearchable<Dictionary<string, object?>> hybrid,
        VectorSearchRequest request,
        string tenant,
        string[] words,
        CancellationToken cancellationToken)
    {
        var options = new HybridSearchOptions<Dictionary<string, object?>>
        {
            Filter = VectorDataKnowledgeSchema.InCollection(tenant, request.Collection),

            // The combined score is no distance, so the distance is computed from the stored embedding.
            IncludeVectors = true,
        };
        var hits = new List<VectorSearchHit>();

        await foreach (var result in hybrid
            .HybridSearchAsync(request.QueryEmbedding, words, request.Top, options, cancellationToken)
            .ConfigureAwait(false))
        {
            RequireInside(result.Record, tenant, request.Collection, sourceId: null);

            var distance = CosineDistanceOf(request.QueryEmbedding.Span, Embedding(result.Record).Span);

            hits.Add(Hit(result.Record, distance, Score(result)));
        }

        return
        [
            .. hits
                .OrderByDescending(static hit => hit.Score)
                .ThenBy(static hit => hit.Distance)
                .ThenBy(static hit => hit.SourceId, StringComparer.Ordinal)
                .ThenBy(static hit => hit.ChunkIndex),
        ];
    }

    private void RequireWritable(IReadOnlyList<VectorChunk> chunks)
    {
        var indices = new HashSet<int>();

        foreach (var chunk in chunks)
        {
            if (chunk.Embedding.Length != Dimensions)
            {
                throw new ArgumentException(
                    $"Chunk {chunk.Index} embedding length ({chunk.Embedding.Length}) does not match the " +
                    $"store dimensions ({Dimensions}).",
                    nameof(chunks));
            }

            if (!indices.Add(chunk.Index))
            {
                throw new ArgumentException($"Chunk index {chunk.Index} appears more than once in the upload.", nameof(chunks));
            }
        }
    }

    private List<Dictionary<string, object?>> Records(
        string tenant,
        string collection,
        string sourceId,
        IReadOnlyList<VectorChunk> chunks)
    {
        if (chunks.Count == 0)
        {
            return [];
        }

        var head = chunks.Min(static chunk => chunk.Index);
        var createdAt = _time.GetUtcNow().ToUnixTimeMilliseconds();

        // In index order, so the chunk that lists the source is in the first batch written.
        return
        [
            .. chunks.OrderBy(static chunk => chunk.Index).Select(chunk => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [VectorDataKnowledgeSchema.KeyField] = VectorDataKnowledgeSchema.Key(tenant, collection, sourceId, chunk.Index),
                [VectorDataKnowledgeSchema.TenantField] = tenant,
                [VectorDataKnowledgeSchema.CollectionField] = collection,
                [VectorDataKnowledgeSchema.SourceField] = sourceId,
                [VectorDataKnowledgeSchema.ChunkIndexField] = chunk.Index,
                [VectorDataKnowledgeSchema.HeadField] = chunk.Index == head ? 1 : 0,
                [VectorDataKnowledgeSchema.ContentField] = chunk.Content,
                [VectorDataKnowledgeSchema.MetadataField] = KnowledgeMetadataJson.Serialize(chunk.Metadata),
                [VectorDataKnowledgeSchema.CreatedAtField] = createdAt,
                [VectorDataKnowledgeSchema.EmbeddingField] = chunk.Embedding,
            }),
        ];
    }

    private SemaphoreSlim WriteGate(string tenant, string collection, string sourceId)
        => _writes[(uint)HashCode.Combine(tenant, collection, sourceId) % LockStripes];

    private async ValueTask EnsureCollectionAsync(CancellationToken cancellationToken)
    {
        if (_exists)
        {
            return;
        }

        await _creation.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (!_exists)
            {
                await Collection.EnsureCollectionExistsAsync(cancellationToken).ConfigureAwait(false);
                _exists = true;
            }
        }
        finally
        {
            _creation.Release();
        }
    }

    /// <summary>Whether the collection exists; a read of a collection nobody wrote finds nothing and creates nothing.</summary>
    private async ValueTask<bool> ExistsAsync(CancellationToken cancellationToken)
    {
        if (!_exists && await Collection.CollectionExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            _exists = true;
        }

        return _exists;
    }

    /// <summary>Deletes every record of a source, a page at a time, until the filter finds none.</summary>
    /// <returns>The number of records deleted.</returns>
    /// <exception cref="InvalidOperationException">
    /// The store returned a record outside the filter, or one it was told to delete.
    /// </exception>
    private async ValueTask<int> DeleteRecordsAsync(
        string tenant,
        string collection,
        string sourceId,
        CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        var filter = VectorDataKnowledgeSchema.OfSource(tenant, collection, sourceId);
        var deleted = new HashSet<Guid>();

        while (true)
        {
            var keys = new List<Guid>(PageSize);

            await foreach (var record in Collection.GetAsync(filter, PageSize, options: null, cancellationToken).ConfigureAwait(false))
            {
                RequireInside(record, tenant, collection, sourceId);

                var key = KeyOf(record);

                // A store that reports a delete and still returns the record would otherwise loop forever.
                if (deleted.Contains(key))
                {
                    throw new InvalidOperationException(
                        "The vector store returned a knowledge record again after Tracon deleted it. The deletion " +
                        "stopped; records of the source may still exist.");
                }

                keys.Add(key);
            }

            if (keys.Count == 0)
            {
                return deleted.Count;
            }

            await Collection.DeleteAsync(keys.Cast<object>(), cancellationToken).ConfigureAwait(false);

            deleted.UnionWith(keys);
        }
    }

    /// <summary>
    /// Deletes the records of a source that are not among <paramref name="kept"/>, then reads the source again: the
    /// upload does not succeed while a chunk it replaced is still there.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The store returned a record outside the filter, or a replaced chunk after it was told to delete it.
    /// </exception>
    private async ValueTask DeleteOtherRecordsAsync(
        string tenant,
        string collection,
        string sourceId,
        HashSet<Guid> kept,
        CancellationToken cancellationToken)
    {
        var stale = await ReadOtherKeysAsync(tenant, collection, sourceId, kept, cancellationToken).ConfigureAwait(false);

        if (stale.Count == 0)
        {
            return;
        }

        foreach (var batch in stale.Chunk(PageSize))
        {
            await Collection.DeleteAsync(batch, cancellationToken).ConfigureAwait(false);
        }

        if ((await ReadOtherKeysAsync(tenant, collection, sourceId, kept, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            throw new InvalidOperationException(
                "The vector store still returns chunks an upload replaced, after Tracon deleted them. The new chunks " +
                "are written; check that the store applies deletes, and upload the document again.");
        }
    }

    private async ValueTask<List<object>> ReadOtherKeysAsync(
        string tenant,
        string collection,
        string sourceId,
        HashSet<Guid> kept,
        CancellationToken cancellationToken)
    {
        var others = new List<object>();

        await foreach (var record in ReadAsync(VectorDataKnowledgeSchema.OfSource(tenant, collection, sourceId), cancellationToken)
            .ConfigureAwait(false))
        {
            RequireInside(record, tenant, collection, sourceId);

            var key = KeyOf(record);

            if (!kept.Contains(key))
            {
                others.Add(key);
            }
        }

        return others;
    }

    /// <summary>Reads every record the filter finds, a page at a time, without the embeddings.</summary>
    /// <remarks>A connector may return fewer records than a page asks for, so only an empty page ends the read.</remarks>
    /// <exception cref="InvalidOperationException">The store returned a page it had just returned.</exception>
    private async IAsyncEnumerable<Dictionary<string, object?>> ReadAsync(
        Expression<Func<Dictionary<string, object?>, bool>> filter,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        object? previousFirst = null;

        for (var skip = 0; ;)
        {
            var read = 0;

            await foreach (var record in Collection
                .GetAsync(filter, PageSize, new FilteredRecordRetrievalOptions<Dictionary<string, object?>>
                {
                    Skip = skip,

                    // A page needs a stable order: without one, a connector may repeat or skip a record between pages.
                    OrderBy = static order => order.Ascending(static record => record[VectorDataKnowledgeSchema.KeyField]),
                }, cancellationToken)
                .ConfigureAwait(false))
            {
                if (read == 0)
                {
                    var first = record.GetValueOrDefault(VectorDataKnowledgeSchema.KeyField);

                    // A store that does not apply Skip returns its first page for ever.
                    if (first is not null && first.Equals(previousFirst))
                    {
                        throw new InvalidOperationException(
                            "The vector store returned the same page of knowledge records twice: it does not apply Skip.");
                    }

                    previousFirst = first;
                }

                read++;

                yield return record;
            }

            if (read == 0)
            {
                yield break;
            }

            skip += read;
        }
    }
}
