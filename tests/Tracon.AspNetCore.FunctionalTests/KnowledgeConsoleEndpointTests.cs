using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.VectorData;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The knowledge endpoints as the console reads them: the collections of the calling tenant, the audit rows of an upload
/// and a delete, source identifiers that hold characters a path segment cannot carry, and names the server refuses.
/// </summary>
public sealed class KnowledgeConsoleEndpointTests
{
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string Secret = "The salary table of the finance team.";

    private static readonly Uri CollectionsUri = new("/tracon/api/knowledge", UriKind.Relative);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_collections_of_the_calling_tenant_are_listed_with_their_source_counts()
    {
        using var vectors = new InMemoryVectorStore();
        await using var host = await StartAsync(vectors);
        await UploadAsync(host, "tenant-a", "policies", "handbook");
        await UploadAsync(host, "tenant-a", "policies", "handbook");
        await UploadAsync(host, "tenant-a", "policies", "returns");
        await UploadAsync(host, "tenant-a", "faq", "shipping");

        var asA = await CollectionsAsync(host, "tenant-a");
        var asB = await CollectionsAsync(host, "tenant-b");

        asA.ShouldBe([("faq", 1), ("policies", 2)]);
        asB.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_key_without_the_knowledge_read_scope_does_not_list_the_collections()
    {
        using var vectors = new InMemoryVectorStore();
        await using var host = await StartAsync(vectors, tenancy: false);
        var runs = await ApiKeyEndpointTests.CreateKeyAsync(host, "runs-reader", "RunsRead");
        var knowledge = await ApiKeyEndpointTests.CreateKeyAsync(host, "knowledge-reader", "KnowledgeRead");

        using var refused = await SendWithKeyAsync(host, runs.PlaintextKey);
        using var allowed = await SendWithKeyAsync(host, knowledge.PlaintextKey);

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task An_upload_and_a_delete_leave_audit_rows_that_name_the_source_and_carry_no_text()
    {
        using var vectors = new InMemoryVectorStore();
        await using var host = await StartAsync(vectors, tenancy: false);
        await UploadAsync(host, tenant: null, "policies", "handbook", Secret);
        await DeleteAsync(host, tenant: null, "policies", "handbook");

        // The source is gone already: nothing changes, so nothing is recorded.
        await DeleteAsync(host, tenant: null, "policies", "handbook");

        using var response = await host.Client.GetAsync(new Uri("/tracon/api/audit?limit=100", UriKind.Relative), Token);
        var body = await response.Content.ReadAsStringAsync(Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var entries = document.RootElement.EnumerateArray()
            .Where(static entry => entry.GetProperty("action").GetString()!.StartsWith("knowledge.", StringComparison.Ordinal))
            .Select(static entry => (entry.GetProperty("action").GetString(), entry.GetProperty("entity").GetString()))
            .ToList();

        entries.ShouldBe(
            [("knowledge.delete", "knowledge:policies/handbook"), ("knowledge.upload", "knowledge:policies/handbook")]);
        body.ShouldNotContain("salary");
    }

    // Kestrel, not the test server: the server decodes the identifier from the request target, which the test server
    // does not give.
    [Theory]
    [InlineData("guides/refunds.md", "guides%2Frefunds.md")]
    [InlineData("guides%2Frefunds.md", "guides/refunds.md")]
    public async Task A_delete_removes_the_source_the_client_encoded_and_no_other(string sourceId, string lookalike)
    {
        using var vectors = new InMemoryVectorStore();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(static options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.Configure<TraconKnowledgeOptions>(static options => options.Dimensions = 3);
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new CountingEmbeddings());
        builder.Services.AddSingleton<VectorStore>(vectors);
        builder.Services.AddTracon().UseVectorDataKnowledgeStore();
        await using var app = builder.Build();
        app.MapTracon("/tracon");
        await app.StartAsync(Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        foreach (var source in new[] { sourceId, lookalike })
        {
            using var uploaded = await client.PostAsJsonAsync(
                new Uri("/tracon/api/knowledge/kb/documents", UriKind.Relative), new { sourceId = source, text = "Refunds." }, Token);
            uploaded.StatusCode.ShouldBe(HttpStatusCode.OK, await uploaded.Content.ReadAsStringAsync(Token));
        }

        using var deleted = await client.DeleteAsync(
            new Uri($"/tracon/api/knowledge/kb/documents/{Uri.EscapeDataString(sourceId)}", UriKind.Relative), Token);

        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var listed = await client.GetStringAsync(new Uri("/tracon/api/knowledge/kb/documents", UriKind.Relative), Token);
        JsonSerializer.Deserialize<string[]>(listed).ShouldBe([lookalike]);
    }

    [Theory]
    [InlineData("GET", "/tracon/api/knowledge/my.kb/documents")]
    [InlineData("DELETE", "/tracon/api/knowledge/my.kb/documents/handbook")]
    public async Task A_collection_name_the_server_does_not_accept_is_refused_with_400(string method, string path)
    {
        using var vectors = new InMemoryVectorStore();
        await using var host = await StartAsync(vectors, tenancy: false);

        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        using var response = await host.Client.SendAsync(request, Token);
        var body = await response.Content.ReadAsStringAsync(Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
        body.ShouldContain("not a valid collection name");
    }

    // The raw target a proxy or a rewrite may leave: it names another source than the route, or nothing at all.
    [Theory]
    [InlineData("/tracon/api/knowledge/kb/documents/other%2Fsource")]
    [InlineData("")]
    public async Task A_request_target_that_disagrees_with_the_route_deletes_the_source_of_the_route(string rawTarget)
    {
        using var vectors = new InMemoryVectorStore();
        await using var host = await StartAsync(vectors, tenancy: false, configureApp: app => app.Use((context, next) =>
        {
            if (HttpMethods.IsDelete(context.Request.Method))
            {
                context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = rawTarget;
            }

            return next(context);
        }));
        await UploadAsync(host, tenant: null, "kb", "guides%2Fa");
        await UploadAsync(host, tenant: null, "kb", "other/source");

        // The path binds the route value "guides%2Fa".
        await DeleteAsync(host, tenant: null, "kb", "guides/a");

        using var listed = await host.Client.GetAsync(new Uri("/tracon/api/knowledge/kb/documents", UriKind.Relative), Token);
        (await TraconTestHost.ReadJsonAsync(listed)).EnumerateArray().Select(static source => source.GetString())
            .ShouldBe(["other/source"]);
    }

    [Theory]
    [InlineData("GET", "/tracon/api/knowledge/%20/documents")]
    [InlineData("DELETE", "/tracon/api/knowledge/%20/documents/handbook")]
    [InlineData("DELETE", "/tracon/api/knowledge/kb/documents/%20")]
    public async Task A_blank_path_segment_is_a_404_problem_document(string method, string path)
    {
        using var vectors = new InMemoryVectorStore();
        await using var host = await StartAsync(vectors, tenancy: false);

        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        using var response = await host.Client.SendAsync(request, Token);
        var body = await response.Content.ReadAsStringAsync(Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, body);
        body.ShouldContain(BlankRouteValueProblemMiddleware.ProblemTitle);
        body.ShouldContain("blank");
    }

    private static Task<TraconTestHost> StartAsync(
        InMemoryVectorStore vectors, bool tenancy = true, Action<WebApplication>? configureApp = null)
        => TraconTestHost.StartAsync(
            configureApp: configureApp,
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

                builder.UseVectorDataKnowledgeStore();
            },
            configureServices: services =>
            {
                services.Configure<TraconKnowledgeOptions>(static options => options.Dimensions = 3);
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new CountingEmbeddings());
                services.AddSingleton<VectorStore>(vectors);
            });

    private static async Task UploadAsync(
        TraconTestHost host, string? tenant, string collection, string sourceId, string text = "Refunds take five days.")
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, new Uri($"/tracon/api/knowledge/{collection}/documents", UriKind.Relative))
        {
            Content = JsonContent.Create(new { sourceId, text }),
        };
        using var response = await SendAsync(host, request, tenant);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
    }

    // Encodes the identifier as the typed clients do: one path segment.
    private static async Task DeleteAsync(TraconTestHost host, string? tenant, string collection, string sourceId)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            new Uri($"/tracon/api/knowledge/{collection}/documents/{Uri.EscapeDataString(sourceId)}", UriKind.Relative));
        using var response = await SendAsync(host, request, tenant);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync(Token));
    }

    private static async Task<List<(string Name, int SourceCount)>> CollectionsAsync(TraconTestHost host, string tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CollectionsUri);
        using var response = await SendAsync(host, request, tenant);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));

        return [.. (await TraconTestHost.ReadJsonAsync(response)).EnumerateArray()
            .Select(static entry => (entry.GetProperty("name").GetString()!, entry.GetProperty("sourceCount").GetInt32()))];
    }

    private static async Task<HttpResponseMessage> SendWithKeyAsync(TraconTestHost host, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CollectionsUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        return await host.Client.SendAsync(request, Token);
    }

    private static Task<HttpResponseMessage> SendAsync(TraconTestHost host, HttpRequestMessage request, string? tenant)
    {
        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        return host.Client.SendAsync(request, Token);
    }
}
