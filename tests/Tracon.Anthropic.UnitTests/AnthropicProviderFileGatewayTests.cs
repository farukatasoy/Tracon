using System.Net;
using System.Text;
using Anthropic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.Anthropic.UnitTests.Infrastructure;

namespace Tracon.Anthropic.UnitTests;

/// <summary>
/// What Anthropic receives when a call names a copy of an attachment, and how a copy is uploaded and deleted: read off the
/// HTTP requests of the official client. No network.
/// </summary>
public sealed class AnthropicProviderFileGatewayTests
{
    [Fact]
    public async Task A_document_and_an_image_are_named_by_identifier_without_the_beta_header()
    {
        var wire = new Wire { Answer = CapturingAnthropicHandler.Response };
        using var chat = Factory(wire).CreateChatClient(TestData.Binding());

        await chat.GetResponseAsync(
            [
                new ChatMessage(ChatRole.User,
                [
                    new TextContent("Summarize."),
                    new HostedFileContent("file_doc") { MediaType = "application/pdf" },
                    new HostedFileContent("file_img") { MediaType = "image/png" },
                ]),
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        var request = wire.Requests.ShouldHaveSingleItem();
        request.Body.ShouldContain("""{"type":"document","source":{"type":"file","file_id":"file_doc"}}""");
        request.Body.ShouldContain("""{"type":"image","source":{"type":"file","file_id":"file_img"}}""");
        request.Beta.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_upload_is_a_multipart_request_that_names_its_expiry()
    {
        var wire = new Wire
        {
            Answer = """{"id":"file_new","type":"file","filename":"notes.txt","mime_type":"text/plain","size_bytes":9,"created_at":"2026-12-01T00:00:00Z","expires_at":"2026-12-31T00:00:00Z"}""",
        };
        var target = Factory(wire).FileTarget();
        using var content = new MemoryStream(Encoding.ASCII.GetBytes("the notes"));

        var upload = await target.UploadAsync(
            content, "text/plain", "no:tes", TimeSpan.FromDays(30), TestContext.Current.CancellationToken);

        upload.FileId.ShouldBe("file_new");
        upload.ExpiresAt.ShouldBe(new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero));

        var request = wire.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("POST");
        request.Path.ShouldBe("/v1/files");
        request.Body.ShouldContain("filename=\"no_tes.txt\"");
        request.Body.ShouldContain("Content-Type: text/plain");
        request.Body.ShouldContain("the notes");
        request.Body.ShouldContain("expires_in_seconds");
        request.Body.ShouldContain((30 * 24 * 60 * 60).ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Beta.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(200, """{"id":"file_1","type":"file_deleted"}""", "Deleted")]
    [InlineData(404, """{"type":"error","error":{"type":"not_found_error","message":"File not found"}}""", "NotFound")]
    public async Task A_delete_reports_the_copy_deleted_or_not_found(int status, string answer, string expected)
    {
        var wire = new Wire { Status = (HttpStatusCode)status, Answer = answer };

        var deletion = await Factory(wire).FileTarget().DeleteAsync("file_1", TestContext.Current.CancellationToken);

        deletion.ToString().ShouldBe(expected);
        var request = wire.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("DELETE");
        request.Path.ShouldBe("/v1/files/file_1");
    }

    [Fact]
    public async Task A_failed_delete_throws_with_the_status_and_without_the_services_words()
    {
        var wire = new Wire
        {
            Status = HttpStatusCode.Unauthorized,
            Answer = """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key sk-quoted-secret"}}""",
        };

        var failure = await Should.ThrowAsync<TraconException>(
            () => Factory(wire).FileTarget().DeleteAsync("file_1", TestContext.Current.CancellationToken));

        failure.Message.ShouldContain("HTTP 401");
        failure.ToString().ShouldNotContain("sk-quoted-secret");
    }

    [Fact]
    public void The_file_service_names_documents_images_and_text_at_the_clients_address()
    {
        var services = new ServiceCollection();
        services.AddTracon().UseAnthropic(TestData.ApiKey);
        using var provider = services.BuildServiceProvider();
        var anthropic = (IProviderFileGateway)provider.GetServices<IModelProvider>()
            .Single(static p => string.Equals(p.Name, AnthropicProviderNames.Anthropic, StringComparison.Ordinal));

        var target = anthropic.OpenFiles(null).ShouldNotBeNull();

        target.Endpoint.ShouldBe("https://api.anthropic.com/");
        target.MediaTypeLimits.Keys.Order(StringComparer.Ordinal).ShouldBe(
            ["application/pdf", "image/gif", "image/jpeg", "image/png", "image/webp", "text/plain"]);
        target.MediaTypeLimits["image/png"].ShouldBe(10L * 1024 * 1024);
    }

    private static AnthropicChatClientFactory Factory(Wire wire)
        => AnthropicChatClientFactory.FromClient(
            new AnthropicClient(new global::Anthropic.Core.ClientOptions
            {
                ApiKey = TestData.ApiKey,
                HttpClient = new HttpClient(wire),
                MaxRetries = 0,
            }));

    private sealed class Wire : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body, string Beta)> Requests { get; } = [];

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public required string Answer { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var beta = request.Headers.TryGetValues("anthropic-beta", out var values) ? string.Join(",", values) : string.Empty;
            Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body, beta));

            return new HttpResponseMessage(Status) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") };
        }
    }
}
