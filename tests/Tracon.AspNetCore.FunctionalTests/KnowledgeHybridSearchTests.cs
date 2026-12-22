using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Hybrid search is the host's choice (<c>Tracon:Knowledge:SearchMode</c>): the query text reaches the store on both the
/// search endpoint and the <c>search_knowledge</c> tool, and a store without keyword search refuses it instead of
/// searching by vector in silence.
/// </summary>
/// <remarks>
/// The store is a double: what is proved here is the wiring through DI, configuration, HTTP and the tool chain. The
/// ranking itself is proved against PostgreSQL.
/// </remarks>
public sealed class KnowledgeHybridSearchTests
{
    private const string ProviderName = "knowledge-hybrid-model";
    private const string AgentName = "knowledge-hybrid-agent";
    private static readonly Uri SearchUri = new("/tracon/api/knowledge/kb/search", UriKind.Relative);
    private static readonly Uri RunUri = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);

    private static readonly VectorSearchHit Scored = new()
    {
        SourceId = "handbook",
        ChunkIndex = 0,
        Content = "ERR-9042 means the license server is unreachable.",
        Distance = 0.8,
        Score = 0.0325,
    };

    [Fact]
    public async Task The_configured_hybrid_mode_sends_the_query_text_from_the_endpoint_and_from_the_tool()
    {
        var store = new CountingKnowledgeStore { SupportsKeywordSearch = true, Hits = [Scored] };
        await using var host = await StartAsync(store, searchMode: "Hybrid");

        using var search = await host.Client.PostAsJsonAsync(SearchUri, new { query = "what is ERR-9042" });
        search.StatusCode.ShouldBe(HttpStatusCode.OK, await search.Content.ReadAsStringAsync());
        await RunAsync(host);

        store.Requests.Select(static request => request.QueryText).ToList()
            .ShouldBe(["what is ERR-9042", "ERR-9042"], "the endpoint and then the tool of the agent");

        var hit = (await TraconTestHost.ReadJsonAsync(search)).EnumerateArray().ShouldHaveSingleItem();
        hit.GetProperty("score").GetDouble().ShouldBe(0.0325);
        hit.GetProperty("distance").GetDouble().ShouldBe(0.8);
    }

    [Fact]
    public async Task Vector_is_the_default_and_no_query_text_is_sent()
    {
        var store = new CountingKnowledgeStore
        {
            SupportsKeywordSearch = true,
            Hits = [Scored with { Score = null }],
        };
        await using var host = await StartAsync(store, searchMode: null);

        using var search = await host.Client.PostAsJsonAsync(SearchUri, new { query = "what is ERR-9042" });
        search.StatusCode.ShouldBe(HttpStatusCode.OK, await search.Content.ReadAsStringAsync());
        await RunAsync(host);

        store.Requests.Count.ShouldBe(2);
        store.Requests.ShouldAllBe(static request => request.QueryText == null);

        var hit = (await TraconTestHost.ReadJsonAsync(search)).EnumerateArray().ShouldHaveSingleItem();
        hit.GetProperty("score").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Theory]
    [InlineData(null, "Hybrid", "what is ERR-9042")]
    [InlineData("Hybrid", "Vector", null)]
    [InlineData(null, "hybrid", "what is ERR-9042")]
    [InlineData("Hybrid", "vector", null)]
    public async Task A_search_request_may_choose_its_own_mode(string? hostMode, string requestMode, string? expectedText)
    {
        var store = new CountingKnowledgeStore { SupportsKeywordSearch = true };
        await using var host = await StartAsync(store, hostMode);

        using var search = await host.Client.PostAsJsonAsync(SearchUri, new { query = "what is ERR-9042", mode = requestMode });

        search.StatusCode.ShouldBe(HttpStatusCode.OK, await search.Content.ReadAsStringAsync());
        store.Requests.ShouldHaveSingleItem().QueryText.ShouldBe(expectedText);
    }

    [Theory]
    [InlineData("\"Fuzzy\"")]
    [InlineData("7")]
    public async Task A_mode_that_does_not_exist_is_refused(string mode)
    {
        var embeddings = new CountingEmbeddings();
        await using var host = await StartAsync(new CountingKnowledgeStore { SupportsKeywordSearch = true }, null, embeddings);

        using var content = new StringContent($$"""{"query":"refunds","mode":{{mode}}}""", System.Text.Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync(SearchUri, content);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        embeddings.Calls.ShouldBe(0);
    }

    [Theory]
    [InlineData("Hybrid", null)]
    [InlineData(null, "Hybrid")]
    public async Task Hybrid_search_on_a_store_without_keyword_search_answers_501_and_embeds_nothing(
        string? hostMode,
        string? requestMode)
    {
        var embeddings = new CountingEmbeddings();
        var store = new CountingKnowledgeStore();
        await using var host = await StartAsync(store, hostMode, embeddings);

        using var response = await host.Client.PostAsJsonAsync(SearchUri, new { query = "what is ERR-9042", mode = requestMode });

        response.StatusCode.ShouldBe(HttpStatusCode.NotImplemented, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).ShouldContain("Tracon:Knowledge:SearchMode");
        embeddings.Calls.ShouldBe(0, "nothing is embedded for a search that cannot run");
        store.Searches.ShouldBe(0, "a vector search in its place would be the silent fallback");
    }

    [Fact]
    public async Task A_vector_request_on_a_hybrid_host_without_keyword_search_still_searches()
    {
        var store = new CountingKnowledgeStore();
        await using var host = await StartAsync(store, searchMode: "Hybrid");

        using var response = await host.Client.PostAsJsonAsync(SearchUri, new { query = "refunds", mode = "Vector" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        store.Searches.ShouldBe(1);
    }

    [Fact]
    public async Task An_agent_with_semantic_search_does_not_compile_on_a_hybrid_host_without_keyword_search()
    {
        await using var host = await StartAsync(new CountingKnowledgeStore(), searchMode: "Hybrid");

        var exception = await Should.ThrowAsync<TraconCompilationException>(async () =>
        {
            await host.Services.GetRequiredService<IAgentCatalog>()
                .ResolveAsync(AgentName, cancellationToken: TestContext.Current.CancellationToken);
        });

        exception.Message.ShouldContain("Tracon:Knowledge:SearchMode");
        exception.AgentName.ShouldBe(AgentName);
    }

    [Theory]
    [InlineData("Tracon:Knowledge:SearchMode", "Fuzzy")]
    [InlineData("Tracon:Knowledge:ChunkUnit", "Words")]
    public async Task A_setting_that_names_no_member_stops_the_host(string key, string value)
    {
        var exception = await Should.ThrowAsync<OptionsValidationException>(
            () => StartAsync(new CountingKnowledgeStore(), searchMode: null, extra: (key, value)));

        exception.Message.ShouldContain(key);
    }

    [Fact]
    public async Task A_failing_store_fails_the_search_and_the_tool_call_and_keeps_the_embedding_tokens()
    {
        var embeddings = new CountingEmbeddings { InputTokens = 7 };
        await using var host = await StartAsync(new FailingKnowledgeStore { SupportsKeywordSearch = true }, "Hybrid", embeddings);

        // An endpoint must not answer a broken store with an empty result list.
        var searchStatus = await StatusOrThrowAsync(() => host.Client.PostAsJsonAsync(SearchUri, new { query = "refunds" }));
        searchStatus.ShouldNotBe(HttpStatusCode.OK);

        await RunAsync(host);

        var runs = host.Services.GetRequiredService<IRunStore>();
        var run = (await runs.QueryRunsAsync(new RunQuery { AgentName = AgentName }, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();
        var call = (await runs.ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        call.Succeeded.ShouldBeFalse();
        run.Usage.ShouldNotBeNull().InputTokens.ShouldBe(7, "the query was embedded before the store failed");
    }

    // TestServer surfaces an unhandled server exception to the client; either way the search did not succeed.
    private static async Task<HttpStatusCode> StatusOrThrowAsync(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            using var response = await send();
            return response.StatusCode;
        }
        catch (InvalidOperationException)
        {
            return HttpStatusCode.InternalServerError;
        }
    }

    private static async Task RunAsync(TraconTestHost host)
    {
        using var response = await host.Client.PostAsJsonAsync(RunUri, new AgentRunRequest { Message = "what is ERR-9042?" });
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
    }

    private static Task<TraconTestHost> StartAsync(
        IVectorSearchStore store,
        string? searchMode,
        CountingEmbeddings? embeddings = null,
        (string Key, string Value)? extra = null)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Tracon:Knowledge:Dimensions"] = "3" };

        if (searchMode is not null)
        {
            values["Tracon:Knowledge:SearchMode"] = searchMode;
        }

        if (extra is { } setting)
        {
            values[setting.Key] = setting.Value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        return TraconTestHost.StartAsync(
            configureTracon: static builder => builder
                .AddModelProvider(new FakeModelProvider(ProviderName)
                    .CallsTool("search_knowledge", new { query = "ERR-9042" })
                    .EchoesLastToolResult())
                .AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Answer from the knowledge base.",
                    Model = new ModelBinding { Provider = ProviderName, Model = "knowledge-1" },
                    Memory = new MemorySettings { EnableVectorSearch = true, VectorCollection = "kb" },
                    Origin = AgentDefinitionOrigin.Code,
                }),
            configureServices: services =>
            {
                // The host binds Tracon:Knowledge from configuration, as AddTracon() of a web application does.
                services.AddTracon(configuration.GetSection("Tracon"));
                services.AddSingleton(store);
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings ?? new CountingEmbeddings());
            });
    }
}
