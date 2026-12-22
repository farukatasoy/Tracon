using CommunityToolkit.VectorData.PgVector;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using Tracon.PostgreSql.IntegrationTests.Infrastructure;
using Tracon.Testing.Contracts.Knowledge;
using Tracon.Tests.Common;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// The <c>VectorData</c> knowledge store over the real PgVector connector: the connector translates the tenant filter,
/// creates the collection and ranks, so what the in-memory double cannot show is proved here.
/// </summary>
/// <remarks>
/// The connector's store carries an embedding generator of its own, as a host that also uses conversation memory
/// configures it; the knowledge store must never make it embed.
/// </remarks>
public sealed class VectorDataKnowledgeStorePgVectorTests(PostgresSchemaFixture schema)
    : VectorSearchStoreContract, IClassFixture<PostgresSchemaFixture>
{
    private readonly ForbiddenEmbeddings _embeddings = new();
    private readonly string _table = "knowledge_" + Guid.NewGuid().ToString("N");
    private PostgresVectorStore? _vectors;
    private VectorDataKnowledgeStore? _store;

    /// <inheritdoc />
    protected override bool SupportsMaxDistanceWithKeywordSearch => false;

    /// <inheritdoc />
    protected override ValueTask<IVectorSearchStore> CreateStoreAsync(int dimensions)
    {
        _vectors = new PostgresVectorStore(
            schema.Context.Options.ConnectionString!,
            new PostgresVectorStoreOptions { Schema = schema.Context.SchemaName, EmbeddingGenerator = _embeddings });
        _store = Create(dimensions, VectorDataKnowledgeDistance.CosineSimilarity, _table);

        return new(_store);
    }

    /// <inheritdoc />
    protected override ValueTask OnDisposeAsync()
    {
        _store?.Dispose();
        _vectors?.Dispose();

        return default;
    }

    [Fact]
    public void The_connector_offers_keyword_search()
        => Store.SupportsKeywordSearch.ShouldBeTrue();

    [Fact]
    public async Task The_connector_keeps_the_tenant_filter_in_the_database_and_never_embeds()
    {
        await Store.UpsertAsync("tenant-a", "kb", "doc", [new VectorChunk { Index = 0, Content = "secret", Embedding = new float[] { 1f, 0f, 0f } }], Token);
        await Store.SearchAsync(
            new VectorSearchRequest { TenantId = "tenant-a", Collection = "kb", QueryEmbedding = new float[] { 1f, 0f, 0f }, QueryText = "secret" },
            Token);

        (await schema.Context.ScalarAsync<long>(
            $"SELECT count(*) FROM {schema.Context.SchemaName}.{_table} WHERE \"TenantId\" = 'tenant-a'")).ShouldBe(1);
        _embeddings.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task The_cosine_distance_function_of_the_connector_gives_the_same_distances()
    {
        using var distance = Create(3, VectorDataKnowledgeDistance.CosineDistance, _table + "_d");

        foreach (var store in new[] { Store, distance })
        {
            await store.UpsertAsync("tenant-a", "kb", "near", [new VectorChunk { Index = 0, Content = "a", Embedding = new float[] { 1f, 0.2f, 0f } }], Token);
            await store.UpsertAsync("tenant-a", "kb", "far", [new VectorChunk { Index = 0, Content = "b", Embedding = new float[] { 0f, 1f, 1f } }], Token);
        }

        var request = new VectorSearchRequest { TenantId = "tenant-a", Collection = "kb", QueryEmbedding = new float[] { 1f, 0f, 0f } };
        var bySimilarity = await Store.SearchAsync(request, Token);
        var byDistance = await distance.SearchAsync(request, Token);

        byDistance.Select(static hit => hit.SourceId).ShouldBe(["near", "far"]);
        byDistance[0].Distance.ShouldBe(bySimilarity[0].Distance, 1e-6);
        byDistance[1].Distance.ShouldBe(1d, 1e-6);
        bySimilarity[1].Distance.ShouldBe(1d, 1e-6);
    }

    private VectorDataKnowledgeStore Create(int dimensions, VectorDataKnowledgeDistance distance, string table)
        => new(_vectors!, dimensions, new TraconVectorDataKnowledgeOptions { CollectionName = table, Distance = distance });

    [Fact]
    public async Task The_write_time_can_be_filtered_by_range()
    {
        var clock = new ManualClock();
        using var store = new VectorDataKnowledgeStore(
            _vectors!, 3, new TraconVectorDataKnowledgeOptions { CollectionName = _table + "_t" }, clock);
        await store.UpsertAsync("tenant-a", "kb", "old", [new VectorChunk { Index = 0, Content = "a", Embedding = new float[] { 1f, 0f, 0f } }], Token);
        clock.Advance(TimeSpan.FromDays(2));
        var cutoff = clock.GetUtcNow().AddDays(-1).ToUnixTimeMilliseconds();
        await store.UpsertAsync("tenant-a", "kb", "new", [new VectorChunk { Index = 0, Content = "b", Embedding = new float[] { 1f, 0f, 0f } }], Token);

        using var collection = _vectors!.GetDynamicCollection(
            _table + "_t", VectorDataKnowledgeSchema.CreateDefinition(3, DistanceFunction.CosineSimilarity));
        var sources = new List<object?>();

        await foreach (var record in collection.GetAsync(record => (long)record["CreatedAt"]! < cutoff, 10, cancellationToken: Token))
        {
            sources.Add(record["SourceId"]);
        }

        sources.ShouldBe(["old"]);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class ForbiddenEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            throw new InvalidOperationException("The connector must not embed: Tracon embeds.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
