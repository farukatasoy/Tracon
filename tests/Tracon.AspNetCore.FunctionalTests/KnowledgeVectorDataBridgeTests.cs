using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;
using FakeModelRequest = Tracon.Testing.FakeModelRequest;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The knowledge base in a host's <c>VectorData</c> store, set up with <c>UseVectorDataKnowledgeStore()</c> on a SQLite
/// host: upload, search, list, delete and the <c>search_knowledge</c> tool over HTTP, the tenant boundary, the
/// embedding's place in the run usage, and the registration rules.
/// </summary>
public sealed class KnowledgeVectorDataBridgeTests
{
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string ProviderName = "bridge-model";
    private const string AgentName = "bridge-agent";
    private const string Content = "Refunds are paid within fourteen days.";

    private static readonly Uri DocumentsUri = new("/tracon/api/knowledge/kb/documents", UriKind.Relative);
    private static readonly Uri SearchUri = new("/tracon/api/knowledge/kb/search", UriKind.Relative);
    private static readonly Uri RunUri = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_tenant_uploads_searches_and_runs_the_tool_and_another_tenant_finds_nothing()
    {
        using var database = new TempSqliteDatabase("knowledge-bridge");
        using var vectors = new InMemoryVectorStore();
        var model = new FakeModelProvider(ProviderName)
            .CallsTool("search_knowledge", new { query = "refunds" })
            .RespondsWith("answer for tenant-a")
            .CallsTool("search_knowledge", new { query = "refunds" })
            .RespondsWith("answer for tenant-b");
        await using var host = await StartAsync(database, vectors, new CountingEmbeddings(), tenancy: true, model: model);

        using var upload = await SendAsync(host, HttpMethod.Post, DocumentsUri, "tenant-a", new { sourceId = "handbook", text = Content });
        upload.StatusCode.ShouldBe(HttpStatusCode.OK, await upload.Content.ReadAsStringAsync(Token));

        using var found = await SendAsync(host, HttpMethod.Post, SearchUri, "tenant-a", new { query = "refunds" });
        var hit = (await TraconTestHost.ReadJsonAsync(found)).EnumerateArray().ShouldHaveSingleItem();
        hit.GetProperty("content").GetString().ShouldBe(Content);
        hit.GetProperty("sourceId").GetString().ShouldBe("handbook");

        using var runAsA = await SendAsync(host, HttpMethod.Post, RunUri, "tenant-a", new AgentRunRequest { Message = "refunds?" });
        runAsA.StatusCode.ShouldBe(HttpStatusCode.OK, await runAsA.Content.ReadAsStringAsync(Token));

        using var searchAsB = await SendAsync(host, HttpMethod.Post, SearchUri, "tenant-b", new { query = "refunds" });
        searchAsB.StatusCode.ShouldBe(HttpStatusCode.OK, await searchAsB.Content.ReadAsStringAsync(Token));
        (await TraconTestHost.ReadJsonAsync(searchAsB)).GetArrayLength().ShouldBe(0);

        using var runAsB = await SendAsync(host, HttpMethod.Post, RunUri, "tenant-b", new AgentRunRequest { Message = "refunds?" });
        runAsB.StatusCode.ShouldBe(HttpStatusCode.OK, await runAsB.Content.ReadAsStringAsync(Token));

        // What search_knowledge handed each tenant's model, read from the model's second turn of each run.
        model.Requests.Count.ShouldBe(4);
        ToolResult(model.Requests[1]).ShouldContain(Content);
        ToolResult(model.Requests[3]).ShouldBe("[]");

        using var listAsB = await SendAsync(host, HttpMethod.Get, DocumentsUri, "tenant-b");
        (await TraconTestHost.ReadJsonAsync(listAsB)).GetArrayLength().ShouldBe(0);

        using var deleteAsB = await SendAsync(
            host, HttpMethod.Delete, new Uri("/tracon/api/knowledge/kb/documents/handbook", UriKind.Relative), "tenant-b");
        deleteAsB.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var listAsA = await SendAsync(host, HttpMethod.Get, DocumentsUri, "tenant-a");
        (await TraconTestHost.ReadJsonAsync(listAsA)).EnumerateArray().Select(static source => source.GetString())
            .ShouldBe(["handbook"]);

        vectors.Records("tracon_knowledge").ShouldAllBe(static record => (string?)record["TenantId"] == "tenant-a");
    }

    [Fact]
    public async Task Tracon_embeds_the_text_once_and_the_query_embedding_enters_the_run_usage()
    {
        using var database = new TempSqliteDatabase("knowledge-bridge-usage");
        using var vectors = new InMemoryVectorStore();
        var embeddings = new RecordingEmbeddings { InputTokens = 100 };
        var model = new FakeModelProvider(ProviderName)
            .CallsTool("search_knowledge", new { query = "refunds" }, inputTokens: 10, outputTokens: 5)
            .EchoesLastToolResult(inputTokens: 10, outputTokens: 5);
        await using var host = await StartAsync(database, vectors, embeddings, tenancy: false, model: model);

        using var upload = await host.Client.PostAsJsonAsync(DocumentsUri, new { sourceId = "handbook", text = Content }, Token);
        upload.StatusCode.ShouldBe(HttpStatusCode.OK, await upload.Content.ReadAsStringAsync(Token));

        using var run = await host.Client.PostAsJsonAsync(RunUri, new AgentRunRequest { Message = "refunds?" }, Token);
        run.StatusCode.ShouldBe(HttpStatusCode.OK, await run.Content.ReadAsStringAsync(Token));

        embeddings.Inputs.ShouldBe([Content, "refunds"], "one embedding for the upload and one for the query, both Tracon's own");
        var record = (await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { AgentName = AgentName }, Token)).ShouldHaveSingleItem();
        record.Usage.ShouldNotBeNull().InputTokens.ShouldBe((2 * 10) + 100);
    }

    [Fact]
    public async Task A_host_without_a_vector_store_fails_by_naming_it()
    {
        using var database = new TempSqliteDatabase("knowledge-bridge-missing");

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await StartAsync(database, vectors: null, new CountingEmbeddings(), tenancy: false);
            host.Services.GetRequiredService<IVectorSearchStore>();
        });

        exception.Message.ShouldContain("Microsoft.Extensions.VectorData.VectorStore");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_hosts_own_store_wins_whether_it_is_registered_before_or_after(bool before)
    {
        using var database = new TempSqliteDatabase("knowledge-bridge-own");
        using var vectors = new InMemoryVectorStore();
        var own = new CountingKnowledgeStore();
        await using var host = await StartAsync(
            database,
            vectors,
            new CountingEmbeddings(),
            tenancy: false,
            ownStoreBefore: before ? own : null,
            ownStoreAfter: before ? null : own);

        using var search = await host.Client.PostAsJsonAsync(SearchUri, new { query = "refunds" }, Token);

        search.StatusCode.ShouldBe(HttpStatusCode.OK, await search.Content.ReadAsStringAsync(Token));
        own.Searches.ShouldBe(1);
        host.Services.GetRequiredService<IVectorSearchStore>().ShouldBeSameAs(own);
    }

    private static string ToolResult(FakeModelRequest request)
        => request.Messages
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .ShouldHaveSingleItem()
            .Result
            .ShouldNotBeNull()
            .ToString()!;

    private static async Task<HttpResponseMessage> SendAsync(
        TraconTestHost host,
        HttpMethod method,
        Uri uri,
        string tenant,
        object? body = null)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Add(TenantHeader, tenant);

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await host.Client.SendAsync(request, Token);
    }

    private static Task<TraconTestHost> StartAsync(
        TempSqliteDatabase database,
        InMemoryVectorStore? vectors,
        IEmbeddingGenerator<string, Embedding<float>> embeddings,
        bool tenancy,
        FakeModelProvider? model = null,
        IVectorSearchStore? ownStoreBefore = null,
        IVectorSearchStore? ownStoreAfter = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                if (tenancy)
                {
                    builder.UseTenancy(static options =>
                    {
                        options.Enabled = true;
                        options.AllowHeaderResolution = true;
                    });
                }

                builder
                    .UseSqlite(database.ConnectionString)
                    .UseVectorDataKnowledgeStore()
                    .AddModelProvider(model ?? new FakeModelProvider(ProviderName).EchoesUserMessage())
                    .AddAgent(new AgentDefinition
                    {
                        Name = AgentName,
                        Instructions = "Answer from the knowledge base.",
                        Model = new ModelBinding { Provider = ProviderName, Model = "bridge-1" },
                        Memory = new MemorySettings { EnableVectorSearch = true, VectorCollection = "kb" },
                        Origin = AgentDefinitionOrigin.Code,
                    });

                if (ownStoreAfter is not null)
                {
                    builder.Services.AddSingleton(ownStoreAfter);
                }
            },
            configureServices: services =>
            {
                services.Configure<TraconKnowledgeOptions>(static options => options.Dimensions = 3);
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings);

                if (vectors is not null)
                {
                    services.AddSingleton<VectorStore>(vectors);
                }

                if (ownStoreBefore is not null)
                {
                    services.AddSingleton(ownStoreBefore);
                }
            });

    /// <summary>Keeps every text it embeds, and reports a token count for each call.</summary>
    private sealed class RecordingEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _inputs = new();

        public long InputTokens { get; init; }

        public IReadOnlyList<string> Inputs => [.. _inputs];

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var texts = values.ToList();
            texts.ForEach(_inputs.Enqueue);

            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                texts.Select(static _ => new Embedding<float>(new float[] { 0.1f, 0.2f, 0.3f })))
            {
                Usage = new UsageDetails { InputTokenCount = InputTokens, TotalTokenCount = InputTokens },
            });
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
