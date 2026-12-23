using System.Text;
using System.Text.Json.Nodes;
using Anthropic;
using Microsoft.Extensions.AI;
using Tracon.Anthropic.UnitTests.Infrastructure;

namespace Tracon.Anthropic.UnitTests;

/// <summary>
/// What the Anthropic library's chat client puts on the wire for each kind of file, read from the request body.
/// </summary>
/// <remarks>
/// Tracon refuses a file of this turn that the adapter leaves out without an error, and replaces a file of a tool result
/// that the adapter writes as base64 text (<c>AnthropicAttachments</c>). The tables below are that map. A library upgrade
/// that starts carrying a kind, or stops, turns a row red here, and the map is changed with it.
/// </remarks>
public sealed class AnthropicAdapterContentMapTests
{
    /// <summary>ASCII whose base64 has neither <c>+</c> nor <c>/</c>, so no JSON writer escapes it.</summary>
    private const string Marker = "TRACONMARKER";

    private static readonly string Base64Marker = Convert.ToBase64String(Encoding.ASCII.GetBytes(Marker));

    [Theory]
    [InlineData("data", "image/png", true)]
    [InlineData("data", "image/tiff", true)]
    [InlineData("data", "application/pdf", true)]
    [InlineData("data", "APPLICATION/PDF", true)]
    [InlineData("data", "application/pdf;version=1", false)]
    [InlineData("data", "text/plain", true)]
    [InlineData("data", "text/csv", true)]
    [InlineData("data", "audio/mpeg", false)]
    [InlineData("data", "audio/wav", false)]
    [InlineData("data", "audio/ogg", false)]
    [InlineData("data", "video/mp4", false)]
    [InlineData("data", "application/json", false)]
    [InlineData("data", "application/octet-stream", false)]
    [InlineData("uri", "image/png", true)]
    [InlineData("uri", "application/pdf", true)]
    [InlineData("uri", "text/plain", false)]
    [InlineData("uri", "text/html", false)]
    [InlineData("uri", "audio/wav", false)]
    [InlineData("hosted", "image/png", true)]
    [InlineData("hosted", "application/pdf", true)]
    [InlineData("hosted", "audio/wav", true)]
    public async Task The_adapter_carries_the_kinds_the_attachment_map_lets_through(string kind, string mediaType, bool carried)
    {
        var file = File(kind, mediaType);
        var sent = await SentAsync(new ChatMessage(ChatRole.User, [new TextContent("Read it."), file]));

        sent.ShouldContain("Read it.");
        Holds(sent).ShouldBe(carried, sent);
        AnthropicAttachments.Map("anthropic").CarriesInMessage(file).ShouldBe(carried);
    }

    [Theory]
    [InlineData("image/png", true)]
    [InlineData("application/pdf", true)]
    [InlineData("text/plain", true)]
    [InlineData("audio/ogg", false)]
    [InlineData("video/mp4", false)]
    [InlineData("application/json", false)]
    public async Task A_file_in_a_tool_result_goes_as_a_file_or_as_base64_text(string mediaType, bool asFile)
    {
        var file = File("data", mediaType);

        foreach (object result in new object[] { file, new List<AIContent> { new TextContent("Here."), file } })
        {
            var sent = await SentAsync(
                new ChatMessage(ChatRole.User, "Record it."),
                new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "record", new Dictionary<string, object?>(StringComparer.Ordinal))]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", result)]));

            Holds(sent).ShouldBeTrue(sent);
            var texts = JsonNode.Parse(sent)!["messages"]!.AsArray().Last()!["content"]![0]!["content"]!.AsArray()
                .Where(static block => string.Equals(block!["type"]!.GetValue<string>(), "text", StringComparison.Ordinal))
                .Select(static block => block!["text"]!.GetValue<string>());
            texts.Any(static text => text.Contains(Base64Marker, StringComparison.Ordinal)).ShouldBe(!asFile, sent);
        }

        AnthropicAttachments.Map("anthropic").CarriesInToolResult(file).ShouldBe(asFile);
    }

    /// <summary>A text file goes as its text, every other kind as base64 or by name.</summary>
    private static bool Holds(string sent)
        => sent.Contains(Base64Marker, StringComparison.Ordinal) || sent.Contains(Marker, StringComparison.Ordinal);

    private static AIContent File(string kind, string mediaType) => kind switch
    {
        "data" => new DataContent(Encoding.ASCII.GetBytes(Marker), mediaType) { Name = "file.bin" },
        "uri" => new UriContent(new Uri("https://files.example/" + Base64Marker), mediaType),
        _ => new HostedFileContent("file-" + Base64Marker) { MediaType = mediaType },
    };

    private static async Task<string> SentAsync(params ChatMessage[] messages)
    {
        var handler = new CapturingAnthropicHandler();
        var sdkClient = new AnthropicClient(new global::Anthropic.Core.ClientOptions
        {
            ApiKey = TestData.ApiKey,
            HttpClient = new HttpClient(handler),
            MaxRetries = 0,
        });

        // The library's own chat client, with nothing of Tracon around it.
        using var client = sdkClient.AsIChatClient(TestData.Model, 1024);
        await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        return handler.Last.ToJsonString();
    }
}
