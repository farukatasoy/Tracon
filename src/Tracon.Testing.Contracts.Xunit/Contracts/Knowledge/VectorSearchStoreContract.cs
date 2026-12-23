using System.Globalization;
using Tracon.Testing.Contracts.Internal;
using Tracon.Testing.Contracts.Storage;

namespace Tracon.Testing.Contracts.Knowledge;

/// <summary>
/// Behavior tests for the <see cref="IVectorSearchStore"/> contract: ranking by cosine distance, rewriting and
/// deleting a source, listing sources and collections, the tenant and collection boundary, and, for a store that
/// declares <see cref="IVectorSearchStore.SupportsKeywordSearch"/>, the hybrid search.
/// </summary>
/// <remarks>
/// <para>
/// Tracon's PostgreSQL store and its <c>VectorData</c> store run these scenarios; a store of your own derives this
/// class and returns it from <see cref="CreateStoreAsync(int)"/>. The embeddings are written by hand, so "near" and "far"
/// are facts of the test and not of a model.
/// </para>
/// <para>
/// Every test writes into a collection of its own, so one physical store may serve all of them; the store must hold
/// nothing in that collection when it is handed over, which a fresh name guarantees. A scenario that lists collections
/// reads only the names that start with its own. The keyword scenarios are skipped for a store without keyword
/// search.
/// </para>
/// <para>
/// A vector search store is told the tenant on every call, so there is no ambient tenant to switch: this contract
/// derives from <see cref="StoreCancellationContract{TStore}"/> and states the tenant boundary itself.
/// </para>
/// </remarks>
public abstract class VectorSearchStoreContract : StoreCancellationContract<IVectorSearchStore>
{
    private const int VectorSize = 3;
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";
    private const string Code = "ERR-9042";
    private const double Tolerance = 1e-5;

    private static readonly float[] QueryVector = [1f, 0f, 0f];

    private readonly string _collection = "contract-" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// Whether the store applies <see cref="VectorSearchRequest.MaxDistance"/> to the vector ranking of a hybrid
    /// search and still returns a chunk the keyword ranking found. A store whose engine fuses both rankings and does
    /// not say which one found a chunk returns <see langword="false"/>, and must then refuse the combination with
    /// <see cref="NotSupportedException"/> instead of dropping keyword matches or returning far chunks.
    /// </summary>
    protected virtual bool SupportsMaxDistanceWithKeywordSearch => true;

    /// <summary>Creates the store under test.</summary>
    /// <param name="dimensions">The embedding size the scenarios write; the store must expect exactly it.</param>
    /// <returns>A store ready for use.</returns>
    protected abstract ValueTask<IVectorSearchStore> CreateStoreAsync(int dimensions);

    /// <inheritdoc />
    protected sealed override ValueTask<IVectorSearchStore> CreateStoreAsync() => CreateStoreAsync(VectorSize);

    /// <inheritdoc />
    protected override async ValueTask CancellableReadAsync(CancellationToken cancellationToken)
        => await Store.SearchAsync(Request(), cancellationToken);

    /// <inheritdoc />
    protected override async ValueTask CancellableWriteAsync(CancellationToken cancellationToken)
        => await Store.UpsertAsync(TenantA, _collection, "cancelled", [Chunk(0, "a", [1f, 0f, 0f])], cancellationToken);

    /// <inheritdoc />
    protected override async ValueTask<bool> WroteAnythingAsync() => (await ListAsync(TenantA)).Count > 0;

    [Fact]
    public void The_store_expects_the_dimensions_it_was_created_with()
        => Store.Dimensions.ShouldBe(VectorSize);

    [Fact]
    public async Task Results_are_ordered_by_ascending_cosine_distance()
    {
        await UpsertAsync(TenantA, "far", "far", [0f, 1f, 0f]);
        await UpsertAsync(TenantA, "near", "near", [1f, 0f, 0f]);
        await UpsertAsync(TenantA, "between", "between", [1f, 1f, 0f]);

        var hits = await SearchAsync();

        hits.Select(static hit => hit.SourceId).ShouldBe(["near", "between", "far"]);
        hits[0].Distance.ShouldBe(0d, Tolerance);
        hits[1].Distance.ShouldBe(1d - (1d / Math.Sqrt(2)), Tolerance);
        hits[2].Distance.ShouldBe(1d, Tolerance);
        hits.ShouldAllBe(static hit => hit.Score == null);
    }

    [Fact]
    public async Task The_distance_does_not_depend_on_the_length_of_the_vectors()
    {
        await UpsertAsync(TenantA, "same-direction", "a", [2f, 0f, 0f]);
        await UpsertAsync(TenantA, "opposite", "b", [-3f, 0f, 0f]);

        var hits = await SearchAsync(query: new float[] { 5f, 0f, 0f });

        hits.Select(static hit => hit.SourceId).ShouldBe(["same-direction", "opposite"]);
        hits[0].Distance.ShouldBe(0d, Tolerance);
        hits[1].Distance.ShouldBe(2d, Tolerance);
    }

    [Fact]
    public async Task MaxDistance_leaves_out_farther_chunks()
    {
        await UpsertAsync(TenantA, "near", "a", [1f, 0f, 0f]);
        await UpsertAsync(TenantA, "far", "b", [0f, 1f, 0f]);

        var hits = await SearchAsync(maxDistance: 0.5);

        hits.ShouldHaveSingleItem().SourceId.ShouldBe("near");
    }

    [Fact]
    public async Task Top_limits_the_number_of_hits()
    {
        for (var index = 0; index < 5; index++)
        {
            await UpsertAsync(TenantA, $"source-{index}", "content", [1f, 0.1f * index, 0f]);
        }

        var hits = await SearchAsync(top: 2);

        hits.Select(static hit => hit.SourceId).ShouldBe(["source-0", "source-1"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_top_below_one_is_refused(int top)
    {
        await UpsertAsync(TenantA, "doc", "a", [1f, 0f, 0f]);

        await Should.ThrowAsync<ArgumentException>(() => SearchAsync(top: top));
    }

    [Theory]
    [InlineData("", "kb", "doc")]
    [InlineData("tenant-a", "  ", "doc")]
    [InlineData("tenant-a", "kb", "")]
    public async Task A_blank_tenant_collection_or_source_is_refused(string tenant, string collection, string source)
    {
        await Should.ThrowAsync<ArgumentException>(
            () => Store.UpsertAsync(tenant, collection, source, [Chunk(0, "a", [1f, 0f, 0f])], Token).AsTask());
        await Should.ThrowAsync<ArgumentException>(
            () => Store.DeleteSourceAsync(tenant, collection, source, Token).AsTask());

        if (string.IsNullOrWhiteSpace(tenant))
        {
            await Should.ThrowAsync<ArgumentException>(() => Store.ListCollectionsAsync(tenant, Token).AsTask());
        }

        if (source.Length > 0)
        {
            await Should.ThrowAsync<ArgumentException>(
                () => Store.ListSourcesAsync(tenant, collection, Token).AsTask());
            await Should.ThrowAsync<ArgumentException>(
                () => Store.SearchAsync(
                    new VectorSearchRequest { TenantId = tenant, Collection = collection, QueryEmbedding = QueryVector },
                    Token).AsTask());
        }
    }

    [Fact]
    public async Task A_chunk_of_the_wrong_length_is_refused_and_nothing_is_written()
    {
        VectorChunk[] chunks = [Chunk(0, "a", [1f, 0f, 0f]), Chunk(1, "b", [1f, 0f])];

        await Should.ThrowAsync<ArgumentException>(
            () => Store.UpsertAsync(TenantA, _collection, "doc", chunks, Token).AsTask());

        (await ListAsync(TenantA)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Two_chunks_with_one_index_are_refused_and_nothing_is_written()
    {
        VectorChunk[] chunks = [Chunk(0, "a", [1f, 0f, 0f]), Chunk(0, "b", [0f, 1f, 0f])];

        await Should.ThrowAsync<ArgumentException>(
            () => Store.UpsertAsync(TenantA, _collection, "doc", chunks, Token).AsTask());

        (await ListAsync(TenantA)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_chunk_comes_back_as_it_was_written()
    {
        VectorChunk[] chunks =
        [
            Chunk(0, "first chunk", [1f, 0f, 0f]) with
            {
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["source-type"] = "pdf", ["quote"] = "a \"b\"" },
            },
            Chunk(1, "second chunk", [0f, 1f, 0f]),
        ];

        await Store.UpsertAsync(TenantA, _collection, "doc", chunks, Token);

        var hits = await SearchAsync();

        hits.Count.ShouldBe(2);
        hits[0].SourceId.ShouldBe("doc");
        hits[0].ChunkIndex.ShouldBe(0);
        hits[0].Content.ShouldBe("first chunk");
        var metadata = hits[0].Metadata.ShouldNotBeNull();
        metadata["source-type"].ShouldBe("pdf");
        metadata["quote"].ShouldBe("a \"b\"");
        hits[1].ChunkIndex.ShouldBe(1);
        hits[1].Metadata.ShouldBeNull();
    }

    [Fact]
    public async Task A_rewritten_source_keeps_only_the_new_chunks()
    {
        await Store.UpsertAsync(
            TenantA, _collection, "doc",
            [Chunk(0, "old-0", [1f, 0f, 0f]), Chunk(1, "old-1", [0f, 1f, 0f])],
            Token);

        await UpsertAsync(TenantA, "doc", "new", [0f, 0f, 1f]);

        (await SearchAsync(top: 10)).ShouldHaveSingleItem().Content.ShouldBe("new");
    }

    [Fact]
    public async Task A_rewrite_with_fewer_chunks_leaves_none_of_the_old_ones()
    {
        await Store.UpsertAsync(
            TenantA, _collection, "doc",
            Enumerable.Range(0, 5).Select(static index => Chunk(index, $"old-{index}", [1f, 0f, 0f])).ToArray(),
            Token);

        await Store.UpsertAsync(
            TenantA, _collection, "doc",
            [Chunk(0, "new-0", [1f, 0f, 0f]), Chunk(1, "new-1", [1f, 0f, 0f])],
            Token);

        var hits = await SearchAsync(top: 20);

        hits.Select(static hit => hit.Content).Order(StringComparer.Ordinal).ShouldBe(["new-0", "new-1"]);
        (await Store.DeleteSourceAsync(TenantA, _collection, "doc", Token)).ShouldBe(2);
    }

    [Fact]
    public async Task A_rewrite_with_no_chunk_removes_the_source()
    {
        await UpsertAsync(TenantA, "doc", "a", [1f, 0f, 0f]);
        await UpsertAsync(TenantA, "other", "b", [1f, 0f, 0f]);

        await Store.UpsertAsync(TenantA, _collection, "doc", [], Token);

        (await ListAsync(TenantA)).ShouldBe(["other"]);
    }

    [Fact]
    public async Task A_source_with_many_chunks_is_listed_once_and_deleted_whole()
    {
        const int count = 450;

        await Store.UpsertAsync(
            TenantA, _collection, "large",
            Enumerable.Range(0, count).Select(static index => Chunk(index, $"chunk {index}", [1f, 0.001f * index, 0f])).ToArray(),
            Token);

        (await ListAsync(TenantA)).ShouldBe(["large"]);
        (await Store.DeleteSourceAsync(TenantA, _collection, "large", Token)).ShouldBe(count);
        (await SearchAsync(top: 5)).ShouldBeEmpty();
        (await ListAsync(TenantA)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_source_whose_chunk_indices_start_above_zero_is_listed()
    {
        await Store.UpsertAsync(
            TenantA, _collection, "doc",
            [Chunk(7, "a", [1f, 0f, 0f]), Chunk(3, "b", [0f, 1f, 0f])],
            Token);

        (await ListAsync(TenantA)).ShouldBe(["doc"]);
        (await SearchAsync()).Select(static hit => hit.ChunkIndex).ShouldBe([7, 3]);
    }

    [Fact]
    public async Task Deleting_a_source_removes_that_source_only()
    {
        await Store.UpsertAsync(
            TenantA, _collection, "to-delete",
            [Chunk(0, "a", [1f, 0f, 0f]), Chunk(1, "b", [1f, 0f, 0f])],
            Token);
        await UpsertAsync(TenantA, "to-keep", "c", [0f, 1f, 0f]);

        (await Store.DeleteSourceAsync(TenantA, _collection, "to-delete", Token)).ShouldBe(2);
        (await Store.DeleteSourceAsync(TenantA, _collection, "to-delete", Token)).ShouldBe(0);

        (await ListAsync(TenantA)).ShouldBe(["to-keep"]);
    }

    [Fact]
    public async Task The_sources_of_a_collection_are_listed_once_each_in_order()
    {
        // Enough sources that a store which reads them a page at a time needs a second page.
        var sources = Enumerable.Range(0, 230)
            .Select(static index => "source-" + index.ToString("000", CultureInfo.InvariantCulture))
            .ToArray();

        foreach (var source in sources.Reverse())
        {
            await Store.UpsertAsync(
                TenantA, _collection, source,
                [Chunk(0, "a", [1f, 0f, 0f]), Chunk(1, "b", [0f, 1f, 0f])],
                Token);
        }

        (await ListAsync(TenantA)).ShouldBe(sources);
    }

    [Fact]
    public async Task A_collection_nobody_wrote_is_empty()
    {
        (await SearchAsync()).ShouldBeEmpty();
        (await ListAsync(TenantA)).ShouldBeEmpty();
        (await Store.DeleteSourceAsync(TenantA, _collection, "doc", Token)).ShouldBe(0);
        (await ListCollectionsAsync(TenantA)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_collections_of_a_tenant_are_listed_in_ordinal_order_with_their_source_counts()
    {
        // Ordinal order puts every upper case name before every lower case one; a database collation does not.
        await UpsertIntoAsync(_collection + "-b", TenantA, "one", "two");
        await UpsertIntoAsync(_collection + "-a", TenantA, "one");
        await UpsertIntoAsync(_collection + "-Z", TenantA, "one", "two", "three");

        (await ListCollectionsAsync(TenantA)).ShouldBe(
            [(_collection + "-Z", 3), (_collection + "-a", 1), (_collection + "-b", 2)]);
    }

    [Fact]
    public async Task A_source_of_many_chunks_is_counted_once()
    {
        // More sources than a page holds, each of several chunks, and one source of many chunks.
        foreach (var index in Enumerable.Range(0, 205))
        {
            await Store.UpsertAsync(
                TenantA, _collection, "source-" + index.ToString("000", CultureInfo.InvariantCulture),
                [Chunk(0, "a", [1f, 0f, 0f]), Chunk(1, "b", [0f, 1f, 0f])],
                Token);
        }

        await Store.UpsertAsync(
            TenantA, _collection, "large",
            Enumerable.Range(0, 300).Select(static index => Chunk(index, $"chunk {index}", [1f, 0.001f * index, 0f])).ToArray(),
            Token);

        (await ListCollectionsAsync(TenantA)).ShouldBe([(_collection, 206)]);
    }

    [Fact]
    public async Task A_collection_whose_last_source_is_gone_is_no_longer_listed()
    {
        await UpsertIntoAsync(_collection + "-deleted", TenantA, "one", "two");
        await UpsertIntoAsync(_collection + "-emptied", TenantA, "one");

        await Store.DeleteSourceAsync(TenantA, _collection + "-deleted", "one", Token);
        (await ListCollectionsAsync(TenantA)).ShouldBe(
            [(_collection + "-deleted", 1), (_collection + "-emptied", 1)]);

        await Store.DeleteSourceAsync(TenantA, _collection + "-deleted", "two", Token);
        await Store.UpsertAsync(TenantA, _collection + "-emptied", "one", [], Token);
        (await ListCollectionsAsync(TenantA)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Another_tenant_does_not_see_the_collections()
    {
        await UpsertIntoAsync(_collection, TenantA, "one", "two");
        await UpsertIntoAsync(_collection + "-private", TenantA, "one");

        (await ListCollectionsAsync(TenantB)).ShouldBeEmpty();

        // The same collection name in another tenant is another collection, counted apart.
        await UpsertIntoAsync(_collection, TenantB, "three");
        (await ListCollectionsAsync(TenantB)).ShouldBe([(_collection, 1)]);
        (await ListCollectionsAsync(TenantA)).ShouldBe([(_collection, 2), (_collection + "-private", 1)]);
    }

    [Fact]
    public async Task Collections_of_tenant_identifiers_that_differ_only_in_case_are_listed_together()
    {
        await UpsertIntoAsync(_collection + "-first", "Tenant-A", "one");
        await UpsertIntoAsync(_collection + "-second", "tenant-a", "one");
        await UpsertIntoAsync(_collection + "-first", "TENANT-A", "two");

        (await ListCollectionsAsync("tenant-A")).ShouldBe([(_collection + "-first", 2), (_collection + "-second", 1)]);
    }

    [Fact]
    public async Task Another_collection_of_the_same_tenant_is_not_read()
    {
        var other = _collection + "-other";
        await Store.UpsertAsync(TenantA, other, "elsewhere", [Chunk(0, "a", [1f, 0f, 0f])], Token);
        await UpsertAsync(TenantA, "here", "b", [0f, 1f, 0f]);

        (await SearchAsync(top: 10)).ShouldHaveSingleItem().SourceId.ShouldBe("here");
        (await ListAsync(TenantA)).ShouldBe(["here"]);
        (await Store.DeleteSourceAsync(TenantA, _collection, "elsewhere", Token)).ShouldBe(0);
        (await Store.ListSourcesAsync(TenantA, other, Token)).ShouldBe(["elsewhere"]);
    }

    [Fact]
    public async Task Another_tenant_sees_nothing_in_a_collection_of_the_same_name()
    {
        await UpsertAsync(TenantA, "secret", "tenant A's data", [1f, 0f, 0f]);

        (await SearchAsync(tenant: TenantB)).ShouldBeEmpty();
        (await ListAsync(TenantB)).ShouldBeEmpty();
        (await Store.DeleteSourceAsync(TenantB, _collection, "secret", Token)).ShouldBe(0);

        // The same source of the same collection, written and removed by tenant B, leaves tenant A's chunk alone.
        await UpsertAsync(TenantB, "secret", "tenant B's data", [1f, 0f, 0f]);
        (await SearchAsync(tenant: TenantB)).ShouldHaveSingleItem().Content.ShouldBe("tenant B's data");
        (await Store.DeleteSourceAsync(TenantB, _collection, "secret", Token)).ShouldBe(1);

        (await SearchAsync()).ShouldHaveSingleItem().Content.ShouldBe("tenant A's data");
    }

    [Fact]
    public async Task Tenant_identifiers_that_differ_only_in_case_name_one_tenant()
    {
        await UpsertAsync("Tenant-A", "doc", "a", [1f, 0f, 0f]);

        (await SearchAsync(tenant: "tenant-a")).ShouldHaveSingleItem().SourceId.ShouldBe("doc");
        (await ListAsync("TENANT-A")).ShouldBe(["doc"]);
        (await Store.DeleteSourceAsync("tenant-A", _collection, "doc", Token)).ShouldBe(1);
        (await ListAsync("tenant-a")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Uploads_of_one_source_at_once_all_succeed_and_leave_one_set_of_chunks()
    {
        const int rounds = 5;
        const int uploaders = 6;
        const int chunkCount = 4;

        for (var round = 0; round < rounds; round++)
        {
            var source = $"document-{round}";

            SimultaneousCalls.Run(
                uploaders,
                uploader => Store.UpsertAsync(
                    TenantA,
                    _collection,
                    source,
                    Enumerable.Range(0, chunkCount)
                        .Select(index => Chunk(index, $"uploader-{uploader}-chunk-{index}", [1f, index, uploader]))
                        .ToArray(),
                    Token).AsTask().GetAwaiter().GetResult());

            var indices = (await SearchAsync(top: 1_000))
                .Where(hit => string.Equals(hit.SourceId, source, StringComparison.Ordinal))
                .Select(static hit => hit.ChunkIndex)
                .Order()
                .ToList();

            indices.ShouldBe(Enumerable.Range(0, chunkCount), $"round {round}: each index once, none of an earlier upload");
        }
    }

    [Fact]
    public async Task A_cancelled_call_leaves_the_store_as_it_was()
    {
        await UpsertAsync(TenantA, "doc", "kept", [1f, 0f, 0f]);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(
            () => Store.SearchAsync(Request(), cancellation.Token).AsTask());
        await Should.ThrowAsync<OperationCanceledException>(
            () => Store.UpsertAsync(TenantA, _collection, "doc", [Chunk(0, "new", [1f, 0f, 0f])], cancellation.Token).AsTask());
        await Should.ThrowAsync<OperationCanceledException>(
            () => Store.DeleteSourceAsync(TenantA, _collection, "doc", cancellation.Token).AsTask());
        await Should.ThrowAsync<OperationCanceledException>(
            () => Store.ListSourcesAsync(TenantA, _collection, cancellation.Token).AsTask());
        await Should.ThrowAsync<OperationCanceledException>(
            () => Store.ListCollectionsAsync(TenantA, cancellation.Token).AsTask());

        (await SearchAsync()).ShouldHaveSingleItem().Content.ShouldBe("kept");
    }

    [Fact]
    public async Task A_keyword_search_finds_a_chunk_the_vector_ranking_leaves_out()
    {
        SkipWithoutKeywordSearch();
        await SeedCorpusAsync();

        var byVector = await SearchAsync(top: 3);
        var hybrid = await SearchAsync(top: 3, queryText: Code);

        byVector.ShouldNotContain(static hit => IsFrom(hit, "target"));
        var found = hybrid.Where(static hit => IsFrom(hit, "target")).ShouldHaveSingleItem();
        found.Content.ShouldContain(Code);
        found.Score.ShouldNotBeNull();

        // Distance stays the cosine distance, also for a chunk the keyword ranking brought.
        found.Distance.ShouldBe(1d, Tolerance);
    }

    [Fact]
    public async Task Keyword_search_results_are_ordered_by_score_then_distance()
    {
        SkipWithoutKeywordSearch();
        await SeedCorpusAsync();

        var hybrid = await SearchAsync(top: 8, queryText: Code);

        hybrid.Count.ShouldBe(8);
        hybrid.ShouldAllBe(static hit => hit.Score > 0);
        hybrid.Select(static hit => hit.SourceId).ShouldBe(
            hybrid.OrderByDescending(static hit => hit.Score).ThenBy(static hit => hit.Distance).Select(static hit => hit.SourceId));
    }

    [Fact]
    public async Task A_keyword_search_does_not_cross_the_tenant_or_the_collection()
    {
        SkipWithoutKeywordSearch();
        await UpsertAsync(TenantA, "near", "The error code list.", [1f, 0f, 0f]);
        await UpsertAsync(TenantB, "secret", $"A note of tenant B: code {Code}.", [0f, 0f, 1f]);
        await Store.UpsertAsync(TenantA, _collection + "-other", "elsewhere", [Chunk(0, $"{Code} is here.", [1f, 0f, 0f])], Token);

        var asA = await SearchAsync(queryText: Code);
        var asB = await SearchAsync(tenant: TenantB, queryText: Code);

        asA.Select(static hit => hit.SourceId).ShouldBe(["near"]);
        asB.Select(static hit => hit.SourceId).ShouldBe(["secret"]);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("!!! ???")]
    [InlineData("& | ! :* ' \" \\ <-> ()")]
    public async Task A_query_without_a_word_ranks_like_the_vector_search(string queryText)
    {
        SkipWithoutKeywordSearch();
        await SeedCorpusAsync();

        var byVector = await SearchAsync(top: 5);
        var hybrid = await SearchAsync(top: 5, queryText: queryText);

        hybrid.Select(static hit => hit.SourceId).ShouldBe(byVector.Select(static hit => hit.SourceId));
    }

    [Theory]
    [InlineData("error & code | !ERR-9042 :* '\"")]
    [InlineData("foo' OR 1=1; DROP TABLE chunks; --")]
    public async Task Characters_of_a_search_syntax_are_read_as_text(string queryText)
    {
        SkipWithoutKeywordSearch();
        await SeedCorpusAsync();

        var hybrid = await SearchAsync(top: 3, queryText: queryText);

        hybrid.Count.ShouldBe(3);
        (await ListAsync(TenantA)).Count.ShouldBe(11);
    }

    [Fact]
    public async Task A_maximum_distance_with_a_keyword_search_limits_the_vector_ranking_or_is_refused()
    {
        SkipWithoutKeywordSearch();
        await SeedCorpusAsync();

        if (!SupportsMaxDistanceWithKeywordSearch)
        {
            await Should.ThrowAsync<NotSupportedException>(() => SearchAsync(top: 30, queryText: Code, maxDistance: 0.5));

            return;
        }

        var hybrid = await SearchAsync(top: 30, queryText: Code, maxDistance: 0.5);

        hybrid.ShouldContain(static hit => IsFrom(hit, "target"), "the keyword ranking brings the far chunk back");
        hybrid.Where(static hit => !IsFrom(hit, "target")).ShouldAllBe(static hit => hit.Distance <= 0.5);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static bool IsFrom(VectorSearchHit hit, string source)
        => string.Equals(hit.SourceId, source, StringComparison.Ordinal);

    private static VectorChunk Chunk(int index, string content, float[] embedding)
        => new() { Index = index, Content = content, Embedding = embedding };

    private void SkipWithoutKeywordSearch()
        => Assert.SkipUnless(Store.SupportsKeywordSearch, "The store declares no keyword search.");

    private async Task SeedCorpusAsync()
    {
        // Ten chunks close to the query, each a little further than the one before, and one orthogonal chunk that
        // alone holds the code.
        for (var index = 0; index < 10; index++)
        {
            await UpsertAsync(TenantA, $"other-{index}", $"General note number {index}.", [1f, 0.02f * (index + 1), 0f]);
        }

        await UpsertAsync(TenantA, "target", $"{Code} appears when the license server cannot be reached.", [0f, 0f, 1f]);
    }

    private ValueTask UpsertAsync(string tenant, string source, string content, float[] embedding)
        => Store.UpsertAsync(tenant, _collection, source, [Chunk(0, content, embedding)], Token);

    private Task<IReadOnlyList<string>> ListAsync(string tenant)
        => Store.ListSourcesAsync(tenant, _collection, Token).AsTask();

    private async Task UpsertIntoAsync(string collection, string tenant, params string[] sources)
    {
        foreach (var source in sources)
        {
            await Store.UpsertAsync(
                tenant, collection, source, [Chunk(0, "a", [1f, 0f, 0f]), Chunk(1, "b", [0f, 1f, 0f])], Token);
        }
    }

    /// <summary>The collections of this test that the tenant has, as name and source count, in the store's order.</summary>
    private async Task<List<(string Name, int SourceCount)>> ListCollectionsAsync(string tenant)
        => [.. (await Store.ListCollectionsAsync(tenant, Token))
            .Where(collection => collection.Name.StartsWith(_collection, StringComparison.Ordinal))
            .Select(static collection => (collection.Name, collection.SourceCount))];

    private VectorSearchRequest Request(
        string tenant = TenantA,
        int top = 5,
        double? maxDistance = null,
        string? queryText = null,
        float[]? query = null)
        => new()
        {
            TenantId = tenant,
            Collection = _collection,
            QueryEmbedding = query ?? QueryVector,
            Top = top,
            MaxDistance = maxDistance,
            QueryText = queryText,
        };

    private Task<IReadOnlyList<VectorSearchHit>> SearchAsync(
        string tenant = TenantA,
        int top = 5,
        double? maxDistance = null,
        string? queryText = null,
        float[]? query = null)
        => Store.SearchAsync(Request(tenant, top, maxDistance, queryText, query), Token).AsTask();
}
