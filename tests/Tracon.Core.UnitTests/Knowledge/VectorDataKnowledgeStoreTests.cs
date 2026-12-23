using Microsoft.Extensions.VectorData;
using InMemoryVectorStore = Tracon.Tests.Common.InMemoryVectorStore;

namespace Tracon.Core.UnitTests.Knowledge;

/// <summary>
/// What the <c>VectorData</c> knowledge store promises beyond the store contract: it trusts no connector's filter,
/// stops when a delete does not delete, keeps the collection schema and the record keys stable, and creates nothing for
/// a read.
/// </summary>
public sealed class VectorDataKnowledgeStoreTests : IDisposable
{
    private const string Physical = "tracon_knowledge";
    private const string SecretText = "tenant A's salary table";

    private readonly InMemoryVectorStore _vectors = new();

    public void Dispose() => _vectors.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_connector_that_drops_the_filter_fails_the_search_and_shows_nothing(bool hybrid)
    {
        _vectors.HybridSearch = hybrid;
        var store = Store();
        await UpsertAsync(store, "tenant-a", "secret", SecretText);
        await UpsertAsync(store, "tenant-b", "own", "tenant B's note");
        _vectors.IgnoreFilters = true;

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => store.SearchAsync(
            new VectorSearchRequest
            {
                TenantId = "tenant-b",
                Collection = "kb",
                QueryEmbedding = new float[] { 1f, 0f, 0f },
                QueryText = hybrid ? "salary" : null,
            },
            Token).AsTask());

        exception.ToString().ShouldNotContain("salary");
        exception.ToString().ShouldNotContain("tenant-a");
    }

    [Fact]
    public async Task A_connector_that_drops_the_filter_lists_and_deletes_nothing_of_another_tenant()
    {
        var store = Store();
        await UpsertAsync(store, "tenant-a", "secret", SecretText);
        await UpsertAsync(store, "tenant-b", "own", "tenant B's note");
        _vectors.IgnoreFilters = true;

        await Should.ThrowAsync<InvalidOperationException>(() => store.ListSourcesAsync("tenant-b", "kb", Token).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => store.DeleteSourceAsync("tenant-b", "kb", "own", Token).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => UpsertAsync(store, "tenant-b", "own", "a new note").AsTask());

        _vectors.Records(Physical).ShouldContain(static record => (string?)record["TenantId"] == "tenant-a");
    }

    [Fact]
    public async Task A_connector_that_drops_the_filter_fails_the_collection_list_and_names_nothing_of_another_tenant()
    {
        var store = Store();
        await store.UpsertAsync("tenant-a", "salaries", "secret", [Chunk(0, SecretText)], Token);
        await UpsertAsync(store, "tenant-b", "own", "tenant B's note");
        _vectors.IgnoreFilters = true;

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => store.ListCollectionsAsync("tenant-b", Token).AsTask());

        exception.ToString().ShouldNotContain("salar");
        exception.ToString().ShouldNotContain("secret");
        exception.ToString().ShouldNotContain("tenant-a");
    }

    [Fact]
    public async Task A_source_with_two_head_records_is_counted_once()
    {
        // A rewrite whose delete fails leaves the old head beside the new one.
        var store = Store();
        await store.UpsertAsync("tenant-a", "kb", "doc", [Chunk(3, "old")], Token);
        _vectors.FailOn = static operation =>
            string.Equals(operation, "delete", StringComparison.Ordinal) ? new TimeoutException("store is gone") : null;
        await Should.ThrowAsync<TimeoutException>(() => UpsertAsync(store, "tenant-a", "doc", "new").AsTask());
        _vectors.FailOn = null;
        _vectors.Records(Physical).Count(static record => record["Head"] is 1).ShouldBe(2);

        var collection = (await store.ListCollectionsAsync("tenant-a", Token)).ShouldHaveSingleItem();

        collection.Name.ShouldBe("kb");
        collection.SourceCount.ShouldBe(1);
    }

    [Fact]
    public async Task A_connector_that_refuses_the_filter_fails_the_search_without_a_second_unfiltered_one()
    {
        var store = Store();
        await UpsertAsync(store, "tenant-a", "secret", SecretText);
        var searches = 0;
        _vectors.FailOn = operation =>
        {
            if (!string.Equals(operation, "search", StringComparison.Ordinal))
            {
                return null;
            }

            searches++;

            return new NotSupportedException("This filter cannot be translated.");
        };

        await Should.ThrowAsync<NotSupportedException>(() => SearchAsync(store, "tenant-a").AsTask());

        searches.ShouldBe(1);
    }

    [Fact]
    public async Task A_delete_that_fails_after_the_write_fails_the_upload_and_the_next_upload_completes_it()
    {
        var store = Store();
        await store.UpsertAsync("tenant-a", "kb", "doc", [Chunk(0, "old-0"), Chunk(1, "old-1")], Token);
        _vectors.FailOn = static operation =>
            string.Equals(operation, "delete", StringComparison.Ordinal) ? new TimeoutException("store is gone") : null;

        await Should.ThrowAsync<TimeoutException>(() => UpsertAsync(store, "tenant-a", "doc", "new").AsTask());

        _vectors.FailOn = null;
        await UpsertAsync(store, "tenant-a", "doc", "new");

        (await SearchAsync(store, "tenant-a")).ShouldHaveSingleItem().Content.ShouldBe("new");
    }

    [Fact]
    public async Task A_delete_the_store_ignores_stops_instead_of_looping()
    {
        var store = Store();
        await UpsertAsync(store, "tenant-a", "doc", "a");
        _vectors.IgnoreDeletes = true;

        await Should.ThrowAsync<InvalidOperationException>(() => store.DeleteSourceAsync("tenant-a", "kb", "doc", Token).AsTask());
    }

    [Fact]
    public async Task A_cancelled_paged_delete_stops_and_a_second_call_finishes_it()
    {
        var store = Store();
        await store.UpsertAsync("tenant-a", "kb", "large", Enumerable.Range(0, 450).Select(static index => Chunk(index, "x")).ToArray(), Token);
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        _vectors.FailOn = operation =>
        {
            if (string.Equals(operation, "get", StringComparison.Ordinal) && ++reads == 2)
            {
                cancellation.Cancel();
            }

            return null;
        };

        await Should.ThrowAsync<OperationCanceledException>(
            () => store.DeleteSourceAsync("tenant-a", "kb", "large", cancellation.Token).AsTask());

        _vectors.FailOn = null;
        (await store.DeleteSourceAsync("tenant-a", "kb", "large", Token)).ShouldBe(250);
        _vectors.Records(Physical).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_two_distance_functions_give_the_same_distances_and_the_same_maximum()
    {
        using var other = new InMemoryVectorStore();
        var similarity = Store();
        var distance = new VectorDataKnowledgeStore(
            other, 3, new TraconVectorDataKnowledgeOptions { Distance = VectorDataKnowledgeDistance.CosineDistance });

        foreach (var store in new[] { similarity, distance })
        {
            await store.UpsertAsync("tenant-a", "kb", "near", [Chunk(0, "a", [1f, 0.2f, 0f])], Token);
            await store.UpsertAsync("tenant-a", "kb", "far", [Chunk(0, "b", [0f, 1f, 1f])], Token);
        }

        var request = new VectorSearchRequest
        {
            TenantId = "tenant-a",
            Collection = "kb",
            QueryEmbedding = new float[] { 1f, 0f, 0f },
        };
        var bySimilarity = await similarity.SearchAsync(request, Token);
        var byDistance = await distance.SearchAsync(request, Token);

        byDistance.Select(static hit => hit.SourceId).ShouldBe(bySimilarity.Select(static hit => hit.SourceId));
        byDistance[0].Distance.ShouldBe(bySimilarity[0].Distance, 1e-6);
        byDistance[1].Distance.ShouldBe(bySimilarity[1].Distance, 1e-6);
        bySimilarity[1].Distance.ShouldBe(1d, 1e-6);

        (await similarity.SearchAsync(request with { MaxDistance = 0.5 }, Token)).ShouldHaveSingleItem().SourceId.ShouldBe("near");
        (await distance.SearchAsync(request with { MaxDistance = 0.5 }, Token)).ShouldHaveSingleItem().SourceId.ShouldBe("near");
    }

    [Fact]
    public async Task A_read_of_a_collection_nobody_wrote_creates_nothing()
    {
        var store = Store();

        (await SearchAsync(store, "tenant-a")).ShouldBeEmpty();
        (await store.ListSourcesAsync("tenant-a", "kb", Token)).ShouldBeEmpty();
        (await store.ListCollectionsAsync("tenant-a", Token)).ShouldBeEmpty();
        (await store.DeleteSourceAsync("tenant-a", "kb", "doc", Token)).ShouldBe(0);
        await store.UpsertAsync("tenant-a", "kb", "doc", [], Token);

        (await _vectors.CollectionExistsAsync(Physical, Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task Uploads_of_one_source_in_a_process_wait_for_each_other()
    {
        var store = Store();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writes = 0;
        _vectors.FailOn = operation =>
        {
            if (string.Equals(operation, "upsert", StringComparison.Ordinal) && Interlocked.Increment(ref writes) == 1)
            {
                entered.Set();
                release.Wait(Token);
            }

            return null;
        };

        var first = Task.Run(() => UpsertAsync(store, "tenant-a", "doc", "first").AsTask(), Token);
        entered.Wait(Token);

        // Called on this thread, the second upload runs until it has to wait: it must not reach the store while the
        // first one is writing.
        var second = UpsertAsync(store, "tenant-a", "doc", "second");

        second.IsCompleted.ShouldBeFalse();
        Volatile.Read(ref writes).ShouldBe(1);

        release.Set();
        await first;
        await second;

        _vectors.Records(Physical).ShouldHaveSingleItem()["Content"].ShouldBe("second");
    }

    [Fact]
    public async Task The_collection_schema_and_the_record_keys_are_stable()
    {
        var store = new VectorDataKnowledgeStore(_vectors, 3, new TraconVectorDataKnowledgeOptions());

        await UpsertAsync(store, "Tenant-A", "doc", "a");

        var definition = _vectors.Definition.ShouldNotBeNull();
        definition.EmbeddingGenerator.ShouldBeNull();
        definition.Properties.Select(static property => property.Name).ShouldBe(
            ["Key", "TenantId", "Collection", "SourceId", "ChunkIndex", "Head", "Content", "Metadata", "CreatedAt", "Embedding"]);
        var keyProperty = definition.Properties.OfType<VectorStoreKeyProperty>().ShouldHaveSingleItem();
        keyProperty.Type.ShouldBe(typeof(Guid));
        keyProperty.IsAutoGenerated.ShouldBe(false);
        var vector = definition.Properties.OfType<VectorStoreVectorProperty>().ShouldHaveSingleItem();
        vector.Dimensions.ShouldBe(3);
        vector.DistanceFunction.ShouldBe(DistanceFunction.CosineSimilarity);
        definition.Properties.OfType<VectorStoreDataProperty>().Where(static property => property.IsFullTextIndexed)
            .ShouldHaveSingleItem().Name.ShouldBe("Content");

        definition.Properties.Single(static property => string.Equals(property.Name, "CreatedAt", StringComparison.Ordinal))
            .Type.ShouldBe(typeof(long));

        var record = _vectors.Records(Physical).ShouldHaveSingleItem();
        record["TenantId"].ShouldBe("tenant-a");
        record["Head"].ShouldBe(1);
        record["CreatedAt"].ShouldBeOfType<long>();

        // The key is persisted: a chunk written again must land on the same record.
        record["Key"].ShouldBe(VectorDataKnowledgeSchema.Key("tenant-a", "kb", "doc", 0));
        VectorDataKnowledgeSchema.Key("tenant-a", "kb", "doc", 0).ShouldBe(Guid.Parse("008a52c0-824a-d87e-498d-f1ba4bd54e45"));
        VectorDataKnowledgeSchema.Key("tenant-a", "k", "bdoc", 0)
            .ShouldNotBe(VectorDataKnowledgeSchema.Key("tenant-a", "kb", "doc", 0), "the lengths keep the parts apart");
    }

    [Fact]
    public async Task A_hybrid_search_refuses_a_maximum_distance_and_embeds_no_vector_only_search()
    {
        _vectors.HybridSearch = true;
        var store = Store();
        await UpsertAsync(store, "tenant-a", "doc", "refund policy");
        var request = new VectorSearchRequest
        {
            TenantId = "tenant-a",
            Collection = "kb",
            QueryEmbedding = new float[] { 1f, 0f, 0f },
            MaxDistance = 0.5,
        };

        store.SupportsKeywordSearch.ShouldBeTrue();
        await Should.ThrowAsync<NotSupportedException>(() => store.SearchAsync(request with { QueryText = "refund" }, Token).AsTask());
        (await store.SearchAsync(request with { QueryText = "???" }, Token)).ShouldHaveSingleItem().Score.ShouldNotBeNull();
        (await store.SearchAsync(request, Token)).ShouldHaveSingleItem().Score.ShouldBeNull();
    }

    [Fact]
    public void A_connector_without_keyword_search_says_so()
        => Store().SupportsKeywordSearch.ShouldBeFalse();

    [Fact]
    public async Task A_connector_that_returns_short_pages_keeps_no_old_chunk_and_lists_every_source()
    {
        var store = Store();
        await store.UpsertAsync("tenant-a", "kb", "doc", [Chunk(0, "old-0"), Chunk(1, "old-1"), Chunk(2, "old-2")], Token);
        await UpsertAsync(store, "tenant-a", "second", "b");
        await UpsertAsync(store, "tenant-a", "third", "c");
        _vectors.MaxPageSize = 1;

        await UpsertAsync(store, "tenant-a", "doc", "new");

        _vectors.Records(Physical).Where(static record => record["SourceId"] is "doc")
            .ShouldHaveSingleItem()["Content"].ShouldBe("new");
        (await store.ListSourcesAsync("tenant-a", "kb", Token)).ShouldBe(["doc", "second", "third"]);
        (await store.ListCollectionsAsync("tenant-a", Token)).ShouldHaveSingleItem().SourceCount.ShouldBe(3);
    }

    [Fact]
    public async Task An_upload_whose_old_chunks_survive_the_delete_fails()
    {
        var store = Store();
        await store.UpsertAsync("tenant-a", "kb", "doc", [Chunk(0, "old-0"), Chunk(1, "personal data")], Token);
        _vectors.IgnoreDeletes = true;

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => UpsertAsync(store, "tenant-a", "doc", "new").AsTask());

        exception.Message.ShouldNotContain("personal data");
    }

    [Fact]
    public async Task A_connector_that_ignores_the_skip_stops_a_paged_read_instead_of_looping()
    {
        var store = Store();
        await UpsertAsync(store, "tenant-a", "one", "a");
        await UpsertAsync(store, "tenant-a", "two", "b");
        _vectors.IgnoreSkip = true;
        var reads = 0;

        // The safety net of the test itself: without a stop of its own the store would read for ever.
        _vectors.FailOn = operation =>
            string.Equals(operation, "get", StringComparison.Ordinal) && ++reads > 20 ? new TimeoutException("looping") : null;

        await Should.ThrowAsync<InvalidOperationException>(() => store.ListSourcesAsync("tenant-a", "kb", Token).AsTask());
    }

    [Fact]
    public async Task A_delete_waits_for_the_upload_of_the_same_source()
    {
        var store = Store();
        await UpsertAsync(store, "tenant-a", "other", "creates the collection");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var reads = 0;
        _vectors.FailOn = operation =>
        {
            if (string.Equals(operation, "upsert", StringComparison.Ordinal))
            {
                entered.Set();
                release.Wait(Token);
            }
            else if (string.Equals(operation, "get", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref reads);
            }

            return null;
        };

        var upload = Task.Run(() => UpsertAsync(store, "tenant-a", "doc", "uploaded").AsTask(), Token);
        entered.Wait(Token);

        // Called on this thread, the delete runs until it has to wait: it must not read the source while it is written.
        var delete = store.DeleteSourceAsync("tenant-a", "kb", "doc", Token);

        delete.IsCompleted.ShouldBeFalse();
        Volatile.Read(ref reads).ShouldBe(0);

        release.Set();
        await upload;
        (await delete).ShouldBe(1);
        _vectors.Records(Physical).ShouldHaveSingleItem()["SourceId"].ShouldBe("other");
    }

    [Fact]
    public async Task A_connector_that_ignores_the_source_filter_deletes_nothing()
    {
        var store = Store();
        await UpsertAsync(store, "tenant-a", "one", "a");
        await UpsertAsync(store, "tenant-a", "two", "b");
        _vectors.IgnoreFilters = true;

        await Should.ThrowAsync<InvalidOperationException>(() => store.DeleteSourceAsync("tenant-a", "kb", "one", Token).AsTask());

        _vectors.Records(Physical).Select(static record => (string?)record["SourceId"]).ShouldBe(["one", "two"]);
    }

    [Fact]
    public async Task A_failed_second_batch_leaves_the_source_listed()
    {
        var store = Store();
        var batches = 0;
        _vectors.FailOn = operation =>
            string.Equals(operation, "upsert", StringComparison.Ordinal) && ++batches == 2 ? new TimeoutException("store is gone") : null;

        // The chunks arrive last index first: the source's first chunk must still be in the first batch, the one that
        // is listed.
        var chunks = Enumerable.Range(0, 450).Reverse().Select(static index => Chunk(index, "x")).ToArray();

        await Should.ThrowAsync<TimeoutException>(() => store.UpsertAsync("tenant-a", "kb", "doc", chunks, Token).AsTask());

        _vectors.FailOn = null;
        (await store.ListSourcesAsync("tenant-a", "kb", Token)).ShouldBe(["doc"]);
    }

    private VectorDataKnowledgeStore Store() => new(_vectors, 3, new TraconVectorDataKnowledgeOptions());

    private static VectorChunk Chunk(int index, string content, float[]? embedding = null)
        => new() { Index = index, Content = content, Embedding = embedding ?? [1f, 0f, 0f] };

    private static ValueTask UpsertAsync(VectorDataKnowledgeStore store, string tenant, string source, string content)
        => store.UpsertAsync(tenant, "kb", source, [Chunk(0, content)], Token);

    private static ValueTask<IReadOnlyList<VectorSearchHit>> SearchAsync(VectorDataKnowledgeStore store, string tenant)
        => store.SearchAsync(
            new VectorSearchRequest { TenantId = tenant, Collection = "kb", QueryEmbedding = new float[] { 1f, 0f, 0f } },
            Token);
}
