using System.Text;
using Npgsql;
using NpgsqlTypes;

namespace Tracon;

/// <summary>
/// The single concrete <c>pgvector</c>-backed implementation of
/// <see cref="IVectorSearchStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Unlike the other 20 stores, this one does NOT go through
/// <c>Tracon.Sql.Shared</c>'s provider-independent layer: it exists
/// <strong>only</strong> for PostgreSQL, so a <see cref="SqlDialect"/> abstraction
/// is unnecessary; it uses Npgsql directly. It does open its transaction through the
/// <see cref="SqlStoreContext"/> of the other stores, which runs the whole upload again when the
/// server picks it as a deadlock victim.
/// </para>
/// <para>
/// With <see cref="VectorSearchRequest.QueryText"/> the search is hybrid: one statement ranks the
/// chunks by cosine distance and, apart, by <c>ts_rank</c> over the <c>document_embedding_terms</c>
/// table, which a trigger fills from each chunk's text, then fuses the two rankings by reciprocal
/// rank. Both legs filter the tenant and the collection themselves. Writes and deletes of this store
/// name only <c>document_embeddings</c>: the trigger and the cascading foreign key keep the terms.
/// </para>
/// <para>
/// The embedding is sent as <strong>text</strong> (<c>@embedding::vector</c> cast).
/// No vector package dependency was added;
/// AOT compatibility is therefore unaffected.
/// </para>
/// </remarks>
internal sealed class PgVectorSearchStore : IVectorSearchStore
{
    /// <summary>Each leg of a hybrid search takes this many times <c>Top</c> candidates.</summary>
    private const int CandidatesPerResult = 4;

    /// <summary>The constant of reciprocal rank fusion; 60 is the value of the original paper.</summary>
    private const int RankFusionConstant = 60;

    private readonly SqlStoreContext _context;
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _schema;

    /// <summary>Creates a new vector search store.</summary>
    /// <param name="context">The shared store context, whose data source is the PostgreSQL one.</param>
    /// <param name="postgresOptions">The PostgreSQL settings carrying the schema name.</param>
    /// <param name="knowledgeOptions">The knowledge base settings carrying the embedding dimensions.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public PgVectorSearchStore(
        SqlStoreContext context,
        TraconPostgreSqlOptions postgresOptions,
        TraconKnowledgeOptions knowledgeOptions)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(postgresOptions);
        ArgumentNullException.ThrowIfNull(knowledgeOptions);

        _context = context;

        // The data source of this provider's context is always an NpgsqlDataSource.
        _dataSource = (NpgsqlDataSource)context.DataSource;
        _schema = SqlIdentifier.RequireSchemaName(postgresOptions.SchemaName);
        Dimensions = knowledgeOptions.Dimensions;
    }

    /// <inheritdoc />
    public int Dimensions { get; }

    /// <inheritdoc />
    public bool SupportsKeywordSearch => true;

    /// <inheritdoc />
    public async ValueTask UpsertAsync(
        string tenantId,
        string collection,
        string sourceId,
        IReadOnlyList<VectorChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(chunks);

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

        var normalizedTenant = AmbientTenantScope.Normalize(tenantId);

        await _context.ExecuteInTransactionAsync(
            async (dbConnection, transaction) =>
            {
                var connection = (NpgsqlConnection)dbConnection;

                // Two uploads of one source at once would both delete what they can see and then insert the same
                // (tenant, collection, source, chunk index) keys: the second to commit meets the first one's rows and
                // fails on the unique key. The lock makes the second wait for the first's commit, and its delete then
                // removes the first's rows. It is released at the end of the transaction and costs nothing for another
                // source. A hash collision between two sources only makes them wait for each other.
                var lockCommand = new NpgsqlCommand(
                    "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0));",
                    connection,
                    (NpgsqlTransaction)transaction);

                await using (lockCommand.ConfigureAwait(false))
                {
                    lockCommand.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text)
                    {
                        Value = $"{normalizedTenant}/{collection}/{sourceId}",
                    });

                    await lockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await DeleteSourceAsync(connection, transaction, tenantId, collection, sourceId, cancellationToken)
                    .ConfigureAwait(false);

                var now = DateTimeOffset.UtcNow;

                foreach (var chunk in chunks)
                {
                    var insert = new NpgsqlCommand(
                        $"""
                         INSERT INTO {_schema}.document_embeddings
                             (id, tenant_id, collection, source_id, chunk_index, content, metadata, embedding, created_at)
                         VALUES
                             (@id, @tenant_id, @collection, @source_id, @chunk_index, @content, @metadata::jsonb, @embedding::vector, @now);
                         """,
                        connection,
                        (NpgsqlTransaction)transaction);

                    await using (insert.ConfigureAwait(false))
                    {
                        insert.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = TraconId.NewId(now) });
                        insert.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = AmbientTenantScope.Normalize(tenantId) });
                        insert.Parameters.Add(new NpgsqlParameter("collection", NpgsqlDbType.Text) { Value = collection });
                        insert.Parameters.Add(new NpgsqlParameter("source_id", NpgsqlDbType.Text) { Value = sourceId });
                        insert.Parameters.Add(new NpgsqlParameter("chunk_index", NpgsqlDbType.Integer) { Value = chunk.Index });
                        insert.Parameters.Add(new NpgsqlParameter("content", NpgsqlDbType.Text) { Value = chunk.Content });
                        insert.Parameters.Add(new NpgsqlParameter("metadata", NpgsqlDbType.Text) { Value = KnowledgeMetadataJson.Serialize(chunk.Metadata) });
                        insert.Parameters.Add(new NpgsqlParameter("embedding", NpgsqlDbType.Text) { Value = FormatVector(chunk.Embedding) });
                        insert.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });

                        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<VectorSearchHit>> SearchAsync(
        VectorSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TenantId, nameof(request));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Collection, nameof(request));
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Top, 1, nameof(request));

        var command = _dataSource.CreateCommand(request.QueryText is null ? VectorSql() : HybridSql());

        if (request.QueryText is { } queryText)
        {
            command.Parameters.Add(new NpgsqlParameter("words", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = KeywordQueryTerms.From(queryText),
            });
            command.Parameters.Add(new NpgsqlParameter("candidates", NpgsqlDbType.Bigint)
            {
                Value = Math.Max(0L, request.Top) * CandidatesPerResult,
            });
            command.Parameters.Add(new NpgsqlParameter("rank_constant", NpgsqlDbType.Integer) { Value = RankFusionConstant });
        }

        command.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = AmbientTenantScope.Normalize(request.TenantId) });
        command.Parameters.Add(new NpgsqlParameter("collection", NpgsqlDbType.Text) { Value = request.Collection });
        command.Parameters.Add(new NpgsqlParameter("query", NpgsqlDbType.Text) { Value = FormatVector(request.QueryEmbedding) });
        command.Parameters.Add(new NpgsqlParameter("top", NpgsqlDbType.Integer) { Value = request.Top });
        command.Parameters.Add(new NpgsqlParameter("max_distance", NpgsqlDbType.Double)
        {
            Value = request.MaxDistance is { } maxDistance ? maxDistance : DBNull.Value,
        });

        var results = new List<VectorSearchHit>();

        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(new VectorSearchHit
                {
                    SourceId = reader.GetString(0),
                    ChunkIndex = reader.GetInt32(1),
                    Content = reader.GetString(2),
                    Metadata = KnowledgeMetadataJson.Deserialize(reader.GetString(3)),
                    Distance = reader.GetDouble(4),
                    Score = request.QueryText is null ? null : reader.GetDouble(5),
                });
            }
        }

        return results;
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteSourceAsync(
        string tenantId,
        string collection,
        string sourceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);

        var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using (connection.ConfigureAwait(false))
        {
            return await DeleteSourceAsync(connection, transaction: null, tenantId, collection, sourceId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<KnowledgeCollectionSummary>> ListCollectionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        var command = _dataSource.CreateCommand(
            $"""
             SELECT collection, COUNT(DISTINCT source_id)
             FROM {_schema}.document_embeddings
             WHERE tenant_id = @tenant_id
             GROUP BY collection;
             """);

        command.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = AmbientTenantScope.Normalize(tenantId) });

        var results = new List<KnowledgeCollectionSummary>();

        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(new KnowledgeCollectionSummary
                {
                    Name = reader.GetString(0),
                    SourceCount = checked((int)reader.GetInt64(1)),
                });
            }
        }

        // Ordered here: the database orders by its collation, the contract orders ordinally.
        results.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));

        return results;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> ListSourcesAsync(
        string tenantId,
        string collection,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);

        var command = _dataSource.CreateCommand(
            $"""
             SELECT DISTINCT source_id
             FROM {_schema}.document_embeddings
             WHERE tenant_id = @tenant_id AND collection = @collection
             ORDER BY source_id;
             """);

        command.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = AmbientTenantScope.Normalize(tenantId) });
        command.Parameters.Add(new NpgsqlParameter("collection", NpgsqlDbType.Text) { Value = collection });

        var results = new List<string>();

        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(reader.GetString(0));
            }
        }

        return results;
    }

    private async ValueTask<int> DeleteSourceAsync(
        NpgsqlConnection connection,
        System.Data.Common.DbTransaction? transaction,
        string tenantId,
        string collection,
        string sourceId,
        CancellationToken cancellationToken)
    {
        var command = new NpgsqlCommand(
            $"""
             DELETE FROM {_schema}.document_embeddings
             WHERE tenant_id = @tenant_id AND collection = @collection AND source_id = @source_id;
             """,
            connection,
            (NpgsqlTransaction?)transaction);

        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlDbType.Text) { Value = AmbientTenantScope.Normalize(tenantId) });
            command.Parameters.Add(new NpgsqlParameter("collection", NpgsqlDbType.Text) { Value = collection });
            command.Parameters.Add(new NpgsqlParameter("source_id", NpgsqlDbType.Text) { Value = sourceId });

            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private string VectorSql()
        => $"""
            SELECT source_id, chunk_index, content, metadata, embedding <=> @query::vector AS distance
            FROM {_schema}.document_embeddings
            WHERE tenant_id = @tenant_id AND collection = @collection
              AND (@max_distance::double precision IS NULL OR embedding <=> @query::vector <= @max_distance)
            ORDER BY embedding <=> @query::vector
            LIMIT @top;
            """;

    /// <summary>
    /// Both rankings and their fusion in one statement, so they read one snapshot.
    /// </summary>
    /// <remarks>
    /// The keyword query is built from <c>phraseto_tsquery</c> of each word, which accepts any text; user text never
    /// reaches <c>to_tsquery</c>. A word the parser reads as nothing adds no term, and with no term the keyword leg is
    /// empty, so the result is the vector ranking.
    /// </remarks>
    private string HybridSql()
        => $"""
            WITH terms AS (
                SELECT string_agg('(' || phrases.query::text || ')', ' | ')::tsquery AS query
                FROM (
                    SELECT DISTINCT phraseto_tsquery('pg_catalog.simple', word) AS query
                    FROM unnest(@words) AS word
                ) AS phrases
                WHERE numnode(phrases.query) > 0
            ),
            vector_leg AS (
                SELECT id, row_number() OVER (ORDER BY distance, id) AS leg_rank
                FROM (
                    SELECT id, embedding <=> @query::vector AS distance
                    FROM {_schema}.document_embeddings
                    WHERE tenant_id = @tenant_id AND collection = @collection
                      AND (@max_distance::double precision IS NULL OR embedding <=> @query::vector <= @max_distance)
                    ORDER BY embedding <=> @query::vector
                    LIMIT @candidates
                ) AS nearest
            ),
            keyword_leg AS (
                SELECT id, row_number() OVER (ORDER BY relevance DESC, distance, id) AS leg_rank
                FROM (
                    SELECT chunk.id,
                           ts_rank(keyword.content_tsv, (SELECT query FROM terms)) AS relevance,
                           chunk.embedding <=> @query::vector AS distance
                    FROM {_schema}.document_embedding_terms AS keyword
                    JOIN {_schema}.document_embeddings AS chunk ON chunk.id = keyword.chunk_id
                    WHERE keyword.tenant_id = @tenant_id AND chunk.tenant_id = @tenant_id AND chunk.collection = @collection
                      AND keyword.content_tsv @@ (SELECT query FROM terms)
                    ORDER BY relevance DESC, distance, chunk.id
                    LIMIT @candidates
                ) AS matched
            ),
            fused AS (
                SELECT id, sum(1.0::double precision / (@rank_constant + leg_rank)) AS score
                FROM (
                    SELECT id, leg_rank FROM vector_leg
                    UNION ALL
                    SELECT id, leg_rank FROM keyword_leg
                ) AS legs
                GROUP BY id
            )
            SELECT source_id, chunk_index, content, metadata, embedding <=> @query::vector AS distance, fused.score
            FROM fused
            JOIN {_schema}.document_embeddings AS chunk USING (id)
            WHERE chunk.tenant_id = @tenant_id AND chunk.collection = @collection
            ORDER BY fused.score DESC, distance, source_id, chunk_index
            LIMIT @top;
            """;

    /// <summary>Converts the embedding to <c>pgvector</c>'s text form: <c>[0.1,0.2,...]</c>.</summary>
    private static string FormatVector(ReadOnlyMemory<float> vector)
    {
        var span = vector.Span;
        var builder = new StringBuilder(span.Length * 10 + 2);
        builder.Append('[');

        for (var i = 0; i < span.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(span[i].ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        }

        builder.Append(']');
        return builder.ToString();
    }
}
