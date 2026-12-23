namespace Tracon;

/// <summary>
/// The embedding-based semantic search store.
/// </summary>
/// <remarks>
/// <para>
/// <strong>There is NO default implementation</strong>. Two are shipped, each opt-in:
/// the <c>pgvector</c> store of <c>Tracon.PostgreSql</c> (<c>EnableKnowledge</c>), and the
/// store <c>UseVectorDataKnowledgeStore()</c> builds over the host's
/// <c>Microsoft.Extensions.VectorData.VectorStore</c>. A host may also register its own.
/// Without any of them, <c>EnableVectorSearch = true</c> throws an explicit error at startup
/// instead of silently returning an empty result.
/// </para>
/// <para>
/// The interface is not <c>VectorStore</c> itself: a vector store filters by an expression
/// its connector translates, while a knowledge base must hold the tenant boundary on every
/// read, rank by cosine distance and report a source's chunks as one unit. The store over a
/// <c>VectorStore</c> does that on top of the connector. The PostgreSQL store writes vectors
/// as text through Npgsql and takes no vector package, so it does not depend on a
/// connector's translation.
/// </para>
/// <para>
/// <strong>DI lifetime — singleton, optional.</strong> No default
/// implementation is registered. Register your own as a singleton, before or
/// after <c>AddTracon()</c> — a scoped registration would be a captive
/// dependency — and it wins over both shipped stores.
/// </para>
/// <para>
/// <strong>The PostgreSQL store is not a container service.</strong>
/// <c>UsePostgreSql()</c> registers no <see cref="IVectorSearchStore"/>: its store
/// exists only while <c>TraconPostgreSqlOptions.EnableKnowledge</c> is on, which is
/// known only when the container is built, and a factory that returns
/// <see langword="null"/> for "off" fails in containers other than Microsoft's.
/// Tracon reaches the store internally, so resolving
/// <see cref="IVectorSearchStore"/> yourself returns your own registration or
/// nothing. Use the knowledge endpoints or a definition with
/// <c>EnableVectorSearch</c> to reach the PostgreSQL store.
/// </para>
/// </remarks>
public interface IVectorSearchStore
{
    /// <summary>The embedding dimensionality the store expects.</summary>
    int Dimensions { get; }

    /// <summary>
    /// Whether <see cref="SearchAsync"/> can combine a keyword search of
    /// <see cref="VectorSearchRequest.QueryText"/> with the vector search. The default is
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// A host that asks for hybrid search on a store that returns <see langword="false"/>
    /// gets an error that names the setting; it never gets a vector-only result in silence.
    /// A store that wraps another store must forward this member.
    /// </remarks>
    bool SupportsKeywordSearch => false;

    /// <summary>
    /// Writes chunks together with their embeddings. If the same source
    /// (<paramref name="sourceId"/>) is written again, the old chunks are deleted.
    /// </summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="collection">The collection name.</param>
    /// <param name="sourceId">The source identifier distinguishing the document.</param>
    /// <param name="chunks">The chunks to write.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ArgumentException">
    /// A chunk's embedding length does not match <see cref="Dimensions"/>, two chunks have the
    /// same index, or the tenant, the collection or the source is blank. Nothing is written.
    /// </exception>
    ValueTask UpsertAsync(
        string tenantId,
        string collection,
        string sourceId,
        IReadOnlyList<VectorChunk> chunks,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the chunks nearest to the embedding.</summary>
    /// <param name="request">The search request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// Results ordered by ascending distance. When the store supports keyword search and
    /// <see cref="VectorSearchRequest.QueryText"/> is set, the results are ordered by
    /// descending <see cref="VectorSearchHit.Score"/>, ties by ascending distance.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The tenant or the collection is blank, or <see cref="VectorSearchRequest.Top"/> is below 1.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The store cannot apply <see cref="VectorSearchRequest.MaxDistance"/> to the vector ranking
    /// of a hybrid search.
    /// </exception>
    ValueTask<IReadOnlyList<VectorSearchHit>> SearchAsync(
        VectorSearchRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes all chunks of a source.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="collection">The collection name.</param>
    /// <param name="sourceId">The source identifier to delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of deleted chunks.</returns>
    ValueTask<int> DeleteSourceAsync(
        string tenantId,
        string collection,
        string sourceId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the collections of a tenant and how many sources each one holds.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// Every collection that holds a source of the tenant, ordered by name, ordinal. A source of many chunks counts
    /// once, and a collection whose last source was deleted is not listed. A tenant that wrote nothing gets an empty
    /// list.
    /// </returns>
    /// <exception cref="ArgumentException">The tenant is blank.</exception>
    ValueTask<IReadOnlyList<KnowledgeCollectionSummary>> ListCollectionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists all source identifiers in a collection.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="collection">The collection name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The source identifiers, in alphabetical order.</returns>
    ValueTask<IReadOnlyList<string>> ListSourcesAsync(
        string tenantId,
        string collection,
        CancellationToken cancellationToken = default);
}
