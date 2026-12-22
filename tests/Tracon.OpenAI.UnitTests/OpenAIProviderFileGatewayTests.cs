using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using OpenAI;
using Tracon.OpenAI.UnitTests.Infrastructure;

namespace Tracon.OpenAI.UnitTests;

/// <summary>
/// What OpenAI receives when a call names a copy of an attachment, and how a copy is uploaded and deleted: read off the
/// HTTP requests of the official client. No network.
/// </summary>
public sealed class OpenAIProviderFileGatewayTests
{
    private static readonly Uri Api = new("https://api.openai.com/v1/");

    [Fact]
    public async Task A_pdf_is_named_by_its_file_identifier_on_both_surfaces_and_no_bytes_are_sent()
    {
        var wire = new Wire();
        var factory = Factory(wire);
        var reference = new HostedFileContent("file-pdf") { MediaType = "application/pdf", Name = "report.pdf" };

        foreach (var surface in new[] { OpenAIApiSurface.ChatCompletions, OpenAIApiSurface.Responses })
        {
            using var chat = factory.CreateChatClient(TestData.Binding(), surface);
            await chat.GetResponseAsync(
                [new ChatMessage(ChatRole.User, [new TextContent("Summarize."), reference])],
                cancellationToken: TestContext.Current.CancellationToken);
        }

        wire.Requests[0].Body.ShouldContain("""{"type":"file","file":{"file_id":"file-pdf"}}""");
        wire.Requests[1].Body.ShouldContain("""{"type":"input_file","file_id":"file-pdf"}""");
        wire.Requests.ShouldAllBe(static request => !request.Body.Contains("file_data", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_image_on_the_responses_surface_is_an_input_image_that_keeps_its_detail()
    {
        var wire = new Wire();
        using var chat = Factory(wire).CreateChatClient(TestData.Binding(), OpenAIApiSurface.Responses);
        var reference = new HostedFileContent("file-img")
        {
            MediaType = "image/png",
            AdditionalProperties = new() { ["detail"] = "high" },
        };

        await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [new TextContent("Look."), reference])],
            cancellationToken: TestContext.Current.CancellationToken);

        wire.Requests[^1].Body.ShouldContain("""{"type":"input_image","file_id":"file-img","detail":"high"}""");
    }

    [Fact]
    public void Each_surface_names_only_the_media_types_it_reads_by_identifier()
    {
        var factory = Factory(new Wire());

        factory.FileTarget(OpenAIApiSurface.ChatCompletions).MediaTypeLimits.Keys.ShouldBe(["application/pdf"]);
        factory.FileTarget(OpenAIApiSurface.Responses).MediaTypeLimits.Keys.Order(StringComparer.Ordinal).ShouldBe(
            ["application/pdf", "image/gif", "image/jpeg", "image/png", "image/webp"]);
        factory.FileTarget(OpenAIApiSurface.Responses).MediaTypeLimits["application/pdf"].ShouldBe(50L * 1024 * 1024);
    }

    [Theory]
    [InlineData("application/pdf", "report", "report.pdf", "user_data")]
    [InlineData("image/jpeg", "photo.jpeg", "photo.jpeg", "vision")]
    public async Task An_upload_is_a_multipart_request_with_a_purpose_and_an_expiry(
        string mediaType,
        string fileName,
        string sentName,
        string purpose)
    {
        var wire = new Wire { Answer = """{"id":"file-new","object":"file","expires_at":1800000000}""" };
        var target = Factory(wire).FileTarget(OpenAIApiSurface.Responses);
        using var content = new MemoryStream(Encoding.ASCII.GetBytes("the bytes"));

        var upload = await target.UploadAsync(
            content, mediaType, fileName, TimeSpan.FromDays(30), TestContext.Current.CancellationToken);

        upload.FileId.ShouldBe("file-new");
        upload.ExpiresAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1800000000));

        var request = wire.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("POST");
        request.Path.ShouldBe("/v1/files");
        request.Body.ShouldContain("name=file;");
        request.Body.ShouldContain($"filename={sentName}");
        request.Body.ShouldContain($"Content-Type: {mediaType}");
        request.Body.ShouldContain("the bytes");
        request.Body.ShouldContain($"name=purpose\r\n\r\n{purpose}");
        request.Body.ShouldContain("name=\"expires_after[anchor]\"\r\n\r\ncreated_at");
        request.Body.ShouldContain($"name=\"expires_after[seconds]\"\r\n\r\n{30 * 24 * 60 * 60}");
        request.Authorization.ShouldBe($"Bearer {TestData.ApiKey}");
    }

    [Theory]
    [InlineData(200, """{"id":"file-1","deleted":true}""", "Deleted")]
    [InlineData(404, """{"error":{"message":"No such File object"}}""", "NotFound")]
    public async Task A_delete_reports_the_copy_deleted_or_not_found(int status, string answer, string expected)
    {
        var wire = new Wire { Status = (HttpStatusCode)status, Answer = answer };

        var deletion = await Factory(wire)
            .FileTarget(OpenAIApiSurface.Responses)
            .DeleteAsync("file-1", TestContext.Current.CancellationToken);

        deletion.ToString().ShouldBe(expected);
        wire.Requests.ShouldHaveSingleItem().Path.ShouldBe("/v1/files/file-1");
        wire.Requests[0].Method.ShouldBe("DELETE");
    }

    [Theory]
    [InlineData(401)]
    [InlineData(500)]
    public async Task A_failed_delete_throws_with_the_status_and_without_the_services_words(int status)
    {
        var wire = new Wire
        {
            Status = (HttpStatusCode)status,
            Answer = """{"error":{"message":"Incorrect API key provided: sk-quoted-secret"}}""",
        };
        var target = Factory(wire).FileTarget(OpenAIApiSurface.Responses);

        var failure = await Should.ThrowAsync<TraconException>(
            () => target.DeleteAsync("file-1", TestContext.Current.CancellationToken));

        failure.Message.ShouldContain($"HTTP {status}");
        failure.ToString().ShouldNotContain("sk-quoted-secret");
    }

    [Fact]
    public async Task A_reply_that_does_not_confirm_the_deletion_is_not_a_deletion()
    {
        var wire = new Wire { Answer = """{"id":"file-1","deleted":false}""" };
        var target = Factory(wire).FileTarget(OpenAIApiSurface.Responses);

        await Should.ThrowAsync<TraconException>(() => target.DeleteAsync("file-1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Only_UseOpenAI_keeps_files_and_a_recorded_address_carries_no_query_or_user()
    {
        var services = new ServiceCollection();
        services.AddTracon()
            .UseOpenAI(TestData.ApiKey, static o => o.Endpoint = new Uri("https://user:pass@gateway.example/v1/?key=secret"))
            .UseOpenAICompatible("local", static o =>
            {
                o.ApiKey = TestData.ApiKey;
                o.Endpoint = new Uri("http://localhost:11434/v1/");
            });
        using var provider = services.BuildServiceProvider();
        var providers = provider.GetServices<IModelProvider>().ToDictionary(static p => p.Name, StringComparer.Ordinal);

        var target = ((IProviderFileGateway)providers["openai"]).OpenFiles(null).ShouldNotBeNull();

        target.Endpoint.ShouldBe("https://gateway.example/v1/");
        ((IProviderFileGateway)providers["openai-responses"]).OpenFiles(null).ShouldNotBeNull();
        ((IProviderFileGateway)providers["local"]).OpenFiles(null).ShouldBeNull();
    }

    /// <summary>A tenant's address is outside input: the file calls pass the outbound network guard the chat calls pass.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tenants_file_service_sends_the_tenants_key_to_the_tenants_address_behind_the_guard(bool allowed)
    {
        await using var server = Tracon.ProviderCore.Tests.StubHttpServer.Respond(200, "OK", """{"id":"file-t","deleted":true}""");
        var services = new ServiceCollection();
        services.AddTracon().UseOpenAI(TestData.ApiKey, static o => o.MaxRetries = 0);
        services.Configure<TraconEgressOptions>(options => options.AllowPrivateNetworkTargets = allowed);
        using var provider = services.BuildServiceProvider();
        var openAI = (IProviderFileGateway)provider.GetServices<IModelProvider>()
            .Single(static p => string.Equals(p.Name, "openai", StringComparison.Ordinal));
        var target = openAI.OpenFiles(new ModelProviderCredential
        {
            ApiKey = "tenant-key-1234567890",
            Endpoint = new Uri(server.BaseAddress, "v1/").ToString(),
        }).ShouldNotBeNull();

        target.Endpoint.ShouldBe(new Uri(server.BaseAddress, "v1/").AbsoluteUri);

        if (!allowed)
        {
            await Should.ThrowAsync<Exception>(() => target.DeleteAsync("file-t", TestContext.Current.CancellationToken));
            server.Requests.ShouldBe(0);
            return;
        }

        await target.DeleteAsync("file-t", TestContext.Current.CancellationToken);

        var head = await server.RequestHead;
        head.ShouldStartWith("DELETE /v1/files/file-t ");
        head.ShouldContain("Authorization: Bearer tenant-key-1234567890");
    }

    private static OpenAIChatClientFactory Factory(Wire wire)
        => OpenAIChatClientFactory.FromClient(
            new OpenAIClient(
                new ApiKeyCredential(TestData.ApiKey),
                new OpenAIClientOptions
                {
                    Endpoint = Api,
                    Transport = new HttpClientPipelineTransport(new HttpClient(wire)),
                    RetryPolicy = new ClientRetryPolicy(0),
                }),
            Api);

    private sealed class Wire : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body, string Authorization)> Requests { get; } = [];

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public string? Answer { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body, request.Headers.Authorization?.ToString() ?? string.Empty));

            var answer = Answer ?? (request.RequestUri.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal)
                ? """{"id":"r","object":"response","created_at":0,"status":"completed","model":"gpt","output":[],"parallel_tool_calls":true,"tool_choice":"auto","tools":[]}"""
                : """{"id":"c","object":"chat.completion","created":0,"model":"gpt","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""");

            return new HttpResponseMessage(Status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
