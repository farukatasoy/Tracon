using System.Globalization;
using System.Text;
using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// The hybrid search of <see cref="PgVectorSearchStore"/>: a keyword leg over the
/// <c>document_embedding_terms</c> table next to the vector leg, fused by reciprocal rank.
/// </summary>
/// <remarks>
/// Embeddings are written by hand (three dimensions), so "far" and "near" are facts of the test
/// and not of a model. The query embedding is always the first axis.
/// </remarks>
public sealed class PgVectorSearchStoreHybridTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Code = "ERR-9042";

    private static readonly float[] Query = [1f, 0f, 0f];

    /// <summary>
    /// The other chunks of the fixed corpus: each carries words of the sentence query (and other codes), and none of them
    /// carries the code the sentence asks about.
    /// </summary>
    private static readonly string[] Others =
    [
        "Open an error report with the support form.",
        "How do I find the tracking code of a parcel: see the order page.",
        "How is a password problem resolved: reset your password.",
        "The error code list is in the appendix of the manual.",
        "Error code ERR-1001 appears when a payment is refused.",
        "A connection error is usually resolved by restarting the modem.",
        "How is a discount code used: enter the code at checkout.",
        "Error code ERR-2002 appears when the session has expired.",
        "How is an invoice error corrected: write to accounting.",
        "If the application closes, clearing the cache resolves it.",
        "The activation code is sent by email.",
        "How is an error report sent: open the settings menu.",
        "How is an update problem resolved: charge the device first.",
        "An expired coupon code raises an error.",
        "Error code ERR-3003 appears when stock runs out.",
        "If there is no sound, check how the speaker is set up.",
        "A locked account is resolved by the support line.",
        "Scan the QR code with the camera.",
        "How is a printer error cleared: check for a paper jam.",
        "Write the return code on the parcel before you ship it.",
        "How notifications are turned off.",
        "A sync error is resolved once the network is back.",
        "Confirm the payment code in your banking app.",
    ];

    private PostgresTestContext _context = null!;

    public async ValueTask InitializeAsync() => _context = await PostgresTestContext.CreateAsync(fixture);

    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void The_store_declares_keyword_search()
        => ((IVectorSearchStore)_context.Vectors).SupportsKeywordSearch.ShouldBeTrue();

    [Theory]
    [InlineData(Code)]
    [InlineData("How is error code ERR-9042 resolved")]
    public async Task A_chunk_that_holds_the_code_is_outside_the_vector_top_and_inside_the_hybrid_top(string queryText)
    {
        await SeedCorpusAsync();

        var vector = await SearchAsync(queryText: null, top: 3);
        var hybrid = await SearchAsync(queryText, top: 3);

        Sources(vector).ShouldNotContain("target", StringComparer.Ordinal);
        vector.ShouldAllBe(static hit => hit.Score == null);

        var found = hybrid.Where(static hit => IsSource(hit, "target")).ShouldHaveSingleItem();
        found.Content.ShouldContain(Code);
        found.Score.ShouldNotBeNull();

        // Distance stays the cosine distance, also for a chunk only the keyword leg brought: the target is orthogonal.
        found.Distance.ShouldBe(1d, tolerance: 1e-6);
    }

    [Theory]
    [InlineData("err-9042")]
    [InlineData("What is ERR-9042's cause")]
    [InlineData("ERR-9042\u2019s meaning?")]
    [InlineData("(ERR-9042), please")]
    public async Task A_code_is_matched_whatever_surrounds_it(string queryText)
    {
        await SeedCorpusAsync();

        var hybrid = await SearchAsync(queryText, top: 3);

        Sources(hybrid).ShouldContain("target", StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_query_without_a_code_searches_its_words()
    {
        await SeedCorpusAsync();
        await UpsertAsync("default", "zephyr", "Reset steps of the Zephyr module.", [0f, 0f, 1f]);

        var vector = await SearchAsync(queryText: null, top: 3);
        var hybrid = await SearchAsync("Zephyr module steps", top: 3);

        Sources(vector).ShouldNotContain("zephyr", StringComparer.Ordinal);
        Sources(hybrid).ShouldContain("zephyr", StringComparer.Ordinal);
    }

    [Fact]
    public async Task Hybrid_results_are_ordered_by_score_then_distance()
    {
        await SeedCorpusAsync();

        var hybrid = await SearchAsync("How is an error code resolved", top: 10);

        hybrid.Count.ShouldBe(10);
        hybrid.ShouldAllBe(static hit => hit.Score > 0);

        var ordered = hybrid
            .OrderByDescending(static hit => hit.Score)
            .ThenBy(static hit => hit.Distance)
            .Select(static hit => hit.SourceId)
            .ToList();

        hybrid.Select(static hit => hit.SourceId).ToList().ShouldBe(ordered);
    }

    [Fact]
    public async Task MaxDistance_limits_the_vector_leg_only()
    {
        await SeedCorpusAsync();

        // Cosine distance about 0.71 from the query.
        await UpsertAsync("default", "beyond", "General information.", [0.3f, 1f, 0f]);

        var hybrid = await SearchAsync(Code, top: 30, maxDistance: 0.5);

        // The target is at distance 1: the vector leg drops it, the keyword leg brings it back. A chunk beyond the
        // limit that holds no searched word has no way in.
        Sources(hybrid).ShouldContain("target", StringComparer.Ordinal);
        Sources(hybrid).ShouldNotContain("beyond", StringComparer.Ordinal);
        hybrid.Where(static hit => !IsSource(hit, "target")).ShouldAllBe(static hit => hit.Distance <= 0.5);
    }

    [Fact]
    public async Task A_code_that_only_another_tenant_holds_is_not_returned()
    {
        await UpsertAsync("tenant-a", "near", "The error code list.", [1f, 0f, 0f]);
        await UpsertAsync("tenant-b", "secret", $"A note of tenant B: code {Code}.", [0f, 0f, 1f]);

        var asA = await SearchAsync($"error code {Code}", top: 5, tenant: "tenant-a");

        asA.Select(static hit => hit.SourceId).ShouldBe(["near"]);

        // The control: the same search as tenant B does find it.
        var asB = await SearchAsync(Code, top: 5, tenant: "tenant-b");
        Sources(asB).ShouldContain("secret", StringComparer.Ordinal);
    }

    [Fact]
    public async Task Another_tenants_rows_do_not_take_the_candidates()
    {
        // Each leg takes four times Top candidates. If a leg did not filter the tenant itself, tenant B's thirty nearer
        // and better-ranked rows would fill it, and tenant A's own chunk would fall out, although the final join still
        // hides B's rows. Thirty stays under the HNSW default of forty candidates, whatever plan the server picks.
        for (var index = 0; index < 30; index++)
        {
            await UpsertAsync("tenant-b", $"b-{index}", $"{Code} {Code} {Code}", [1f, 0f, 0f]);
        }

        for (var index = 0; index < 10; index++)
        {
            await UpsertAsync("tenant-a", $"a-{index}", "General information.", [1f, 0.01f * (index + 1), 0f]);
        }

        await UpsertAsync("tenant-a", "a-code", $"Tenant A's note on {Code}.", [0f, 0f, 1f]);

        var asA = await SearchAsync(Code, top: 2, tenant: "tenant-a");

        // a-0 comes from the vector leg, a-code from the keyword leg.
        Sources(asA).ShouldBe(["a-0", "a-code"]);
    }

    [Fact]
    public async Task Another_collections_rows_do_not_take_the_candidates()
    {
        for (var index = 0; index < 30; index++)
        {
            await _context.Vectors.UpsertAsync(
                "default", "other", $"o-{index}", [Chunk($"{Code} {Code} {Code}", [1f, 0f, 0f])]);
        }

        for (var index = 0; index < 10; index++)
        {
            await UpsertAsync("default", $"k-{index}", "General information.", [1f, 0.01f * (index + 1), 0f]);
        }

        await UpsertAsync("default", "k-code", $"A note on {Code}.", [0f, 0f, 1f]);

        var hybrid = await SearchAsync(Code, top: 2);

        Sources(hybrid).ShouldBe(["k-0", "k-code"]);
    }

    [Fact]
    public async Task Another_collection_is_not_searched_by_keyword()
    {
        await UpsertAsync("default", "near", "General information.", [1f, 0f, 0f]);
        await _context.Vectors.UpsertAsync("default", "other", "elsewhere", [Chunk($"{Code} is here.", [1f, 0f, 0f])]);

        var hybrid = await SearchAsync(Code, top: 5);

        hybrid.Select(static hit => hit.SourceId).ShouldBe(["near"]);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("!!! ???")]
    [InlineData("& | ! :* ' \" \\ <-> ()")]
    [InlineData("\0\0")]
    public async Task A_query_without_a_word_ranks_like_the_vector_search(string queryText)
    {
        await SeedCorpusAsync();

        var vector = await SearchAsync(queryText: null, top: 5);
        var hybrid = await SearchAsync(queryText, top: 5);

        hybrid.Select(static hit => hit.SourceId).ToList().ShouldBe(vector.Select(static hit => hit.SourceId).ToList());
    }

    [Theory]
    [InlineData("error & code | !ERR-9042 :* '\"")]
    [InlineData("foo' OR 1=1; DROP TABLE document_embeddings; --")]
    public async Task Operators_of_the_search_syntax_are_read_as_text(string queryText)
    {
        await SeedCorpusAsync();

        var hybrid = await SearchAsync(queryText, top: 3);

        hybrid.Count.ShouldBe(3);
        (await _context.Vectors.ListSourcesAsync("default", "kb")).Count.ShouldBe(Others.Length + 1);
    }

    [Fact]
    public async Task A_very_long_query_is_searched()
    {
        await SeedCorpusAsync();

        var words = string.Join(' ', Enumerable.Range(0, 20_000).Select(static index => "word" + index.ToString(CultureInfo.InvariantCulture)));
        var oneWord = new string('x', 100_000);
        var chain = string.Join('-', Enumerable.Range(0, 5_000).Select(static index => "p" + index.ToString(CultureInfo.InvariantCulture)));

        var hybrid = await SearchAsync($"{Code} {words} {oneWord} {chain} \ud800", top: 3);

        Sources(hybrid).ShouldContain("target", StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_huge_top_is_searched()
    {
        await SeedCorpusAsync();

        var hybrid = await SearchAsync(Code, top: int.MaxValue);

        hybrid.Count.ShouldBe(Others.Length + 1);
    }

    [Fact]
    public async Task A_chunk_too_large_for_one_tsvector_is_written_and_found()
    {
        // 150 000 distinct words are about 1.2 MB of text and would exceed the 1 MiB a tsvector holds; the column
        // indexes a bounded prefix, so the insert succeeds. The head word is inside the prefix, the tail word after it.
        var builder = new StringBuilder("head-word ");

        for (var index = 0; index < 150_000; index++)
        {
            builder.Append('w').Append(index.ToString(CultureInfo.InvariantCulture)).Append(' ');
        }

        builder.Append("tail-word");
        var content = builder.ToString();
        content.Length.ShouldBeGreaterThan(1_000_000);

        await UpsertAsync("default", "huge", content, [1f, 0f, 0f]);
        await UpsertAsync("default", "far", "Short text.", [0f, 0f, 1f]);

        var byVector = await SearchAsync(queryText: null, top: 1);
        byVector.ShouldHaveSingleItem().SourceId.ShouldBe("huge");

        var byHead = await SearchAsync("head-word", top: 1);
        byHead.ShouldHaveSingleItem().SourceId.ShouldBe("huge");

        (await _context.ScalarAsync<bool>(
            $"SELECT k.content_tsv @@ phraseto_tsquery('simple', 'tail-word') " +
            $"FROM {_context.SchemaName}.document_embedding_terms AS k JOIN {_context.SchemaName}.document_embeddings AS c ON c.id = k.chunk_id " +
            "WHERE c.source_id = 'huge';"))
            .ShouldBeFalse("only the prefix of a very long chunk is indexed for keywords");
    }

    [Theory]
    [InlineData("\u0130NV-42")]
    [InlineData("inv-42")]
    [InlineData("INV-42")]
    [InlineData("\u0131nv-42")]
    public async Task A_dotted_capital_i_folds_with_the_databases_locale(string queryText)
    {
        // The store adds no folding of its own, so the database's lower() says what matches. On en_US.UTF-8 the dotted
        // capital I (U+0130) and the plain I both become i; on a Turkish ICU locale the plain I becomes the dotless i
        // (U+0131), and then INV-42 is another word.
        var expected = await _context.ScalarAsync<bool>($"SELECT lower('{queryText}') = lower('\u0130NV-42');");

        // The two answers that hold on every locale of the test matrix, so the comparison above cannot be vacuous.
        if (string.Equals(queryText, "inv-42", StringComparison.Ordinal))
        {
            expected.ShouldBeTrue();
        }
        else if (string.Equals(queryText, "\u0131nv-42", StringComparison.Ordinal))
        {
            expected.ShouldBeFalse();
        }

        await UpsertAsync("default", "near", "General information.", [1f, 0f, 0f]);
        await UpsertAsync("default", "near-2", "Other information.", [1f, 0.01f, 0f]);
        await UpsertAsync("default", "return", "\u0130NV-42 returns are opened with this form.", [0f, 0f, 1f]);

        var hybrid = await SearchAsync(queryText, top: 2);

        hybrid.Any(static hit => IsSource(hit, "return")).ShouldBe(expected);
    }

    [Fact]
    public async Task A_chunk_written_outside_the_store_is_found_by_keyword()
    {
        // An instance of an earlier version does not know the keyword table: the trigger fills it all the same.
        await UpsertAsync("default", "near", "General information.", [1f, 0f, 0f]);
        await _context.ExecuteAsync($"""
            INSERT INTO {_context.SchemaName}.document_embeddings
                (id, tenant_id, collection, source_id, chunk_index, content, embedding, created_at)
            VALUES ('{Guid.NewGuid()}', 'default', 'kb', 'by-hand', 0, 'Note on {Code}.', '[0,0,1]'::vector, now());
            """);

        var hybrid = await SearchAsync(Code, top: 2);

        Sources(hybrid).ShouldContain("by-hand", StringComparer.Ordinal);
    }

    [Fact]
    public async Task Replacing_or_deleting_a_source_removes_its_keyword_rows()
    {
        await UpsertAsync("default", "guide", $"Old note on {Code}.", [1f, 0f, 0f]);
        await UpsertAsync("default", "guide", "A new note without the code.", [1f, 0f, 0f]);

        (await KeywordRowsAsync()).ShouldBe(1);
        (await _context.ScalarAsync<long>(
            $"SELECT count(*) FROM {_context.SchemaName}.document_embedding_terms " +
            $"WHERE content_tsv @@ phraseto_tsquery('pg_catalog.simple', '{Code}');"))
            .ShouldBe(0);

        await _context.Vectors.DeleteSourceAsync("default", "kb", "guide");

        (await KeywordRowsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_cancelled_search_throws()
    {
        await SeedCorpusAsync();

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(
            () => _context.Vectors.SearchAsync(Request(Code, top: 3), cancellation.Token).AsTask());
    }

    /// <summary>
    /// A search that runs while a source is being uploaded sees that source as one whole upload or not at all: both
    /// legs and the final read are one statement.
    /// </summary>
    [Fact]
    public async Task A_search_while_a_source_is_uploaded_sees_a_whole_upload_or_none()
    {
        const int rounds = 10;
        const int uploaders = 4;
        const int chunkCount = 4;

        for (var round = 0; round < rounds; round++)
        {
            var source = $"document-{round}";
            using var start = new Barrier(uploaders);

            var uploads = Task.WhenAll(Enumerable.Range(0, uploaders)
                .Select(uploader => Task.Run(
                    async () =>
                    {
                        start.SignalAndWait();

                        await _context.Vectors.UpsertAsync(
                            "default",
                            "kb",
                            source,
                            Enumerable.Range(0, chunkCount)
                                .Select(index => new VectorChunk
                                {
                                    Index = index,
                                    Content = $"{Code} uploader-{uploader}-chunk-{index}",
                                    Embedding = new float[] { 1f, index, uploader },
                                })
                                .ToArray(),
                            TestContext.Current.CancellationToken);
                    },
                    TestContext.Current.CancellationToken)));

            IReadOnlyList<VectorSearchHit> hits;

            do
            {
                var uploaded = uploads.IsCompleted;
                hits = await SearchAsync(Code, top: 100);
                var ofSource = hits.Where(hit => IsSource(hit, source)).Select(static hit => hit.Content).ToList();

                ofSource.Count.ShouldBeOneOf(0, chunkCount);
                ofSource.Select(static content => content.Split("-chunk-")[0]).Distinct(StringComparer.Ordinal).Count()
                    .ShouldBeLessThanOrEqualTo(1, $"round {round}: one statement reads one upload of the source");

                if (uploaded)
                {
                    ofSource.Count.ShouldBe(chunkCount, $"round {round}: the uploads have finished");
                    break;
                }
            }
            while (true);

            await uploads;
        }
    }

    private static List<string> Sources(IReadOnlyList<VectorSearchHit> hits)
        => hits.Select(static hit => hit.SourceId).ToList();

    private static bool IsSource(VectorSearchHit hit, string source)
        => string.Equals(hit.SourceId, source, StringComparison.Ordinal);

    private ValueTask<long> KeywordRowsAsync()
        => _context.ScalarAsync<long>($"SELECT count(*) FROM {_context.SchemaName}.document_embedding_terms;");

    private async Task SeedCorpusAsync()
    {
        for (var index = 0; index < Others.Length; index++)
        {
            // Close to the query, each a little further than the one before.
            await UpsertAsync(
                "default",
                $"other-{index.ToString("00", CultureInfo.InvariantCulture)}",
                Others[index],
                [1f, 0.02f * (index + 1), 0f]);
        }

        // Orthogonal to the query: further than every other chunk.
        await UpsertAsync("default", "target", $"{Code} appears when the license server cannot be reached.", [0f, 0f, 1f]);
    }

    private ValueTask UpsertAsync(string tenant, string source, string content, float[] embedding)
        => _context.Vectors.UpsertAsync(tenant, "kb", source, [Chunk(content, embedding)]);

    private static VectorChunk Chunk(string content, float[] embedding)
        => new() { Index = 0, Content = content, Embedding = embedding };

    private static VectorSearchRequest Request(string? queryText, int top, string tenant = "default", double? maxDistance = null)
        => new()
        {
            TenantId = tenant,
            Collection = "kb",
            QueryEmbedding = Query,
            QueryText = queryText,
            Top = top,
            MaxDistance = maxDistance,
        };

    private ValueTask<IReadOnlyList<VectorSearchHit>> SearchAsync(
        string? queryText,
        int top,
        string tenant = "default",
        double? maxDistance = null)
        => _context.Vectors.SearchAsync(Request(queryText, top, tenant, maxDistance), TestContext.Current.CancellationToken);
}
