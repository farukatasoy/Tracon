using System.Text;
using System.Text.Json.Nodes;
using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.Extensions.AI;
using Tracon.Google.UnitTests.Infrastructure;
using Tracon.ProviderCore.Tests;

namespace Tracon.Google.UnitTests;

/// <summary>
/// What the Google library's chat client puts on the wire for each kind of file, read from the request body.
/// </summary>
/// <remarks>
/// The adapter sends every inline file and every address, and leaves out a reference to a hosted file without an error. In
/// a tool result it has a part for five types and writes every other file as base64 text. The tables below are the map of
/// <c>GoogleAttachments</c>: a library upgrade that changes a row turns it red here, and the map is changed with it.
/// </remarks>
public sealed class GoogleAdapterContentMapTests
{
    private const string Candidate = """{"candidates":[{"content":{"role":"model","parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""";

    /// <summary>ASCII whose base64 has neither <c>+</c> nor <c>/</c>, so no JSON writer escapes it.</summary>
    private const string Marker = "TRACONMARKER";

    private static readonly string Base64Marker = Convert.ToBase64String(Encoding.ASCII.GetBytes(Marker));

    [Theory]
    [InlineData("data", "image/png", true)]
    [InlineData("data", "application/pdf", true)]
    [InlineData("data", "text/plain", true)]
    [InlineData("data", "audio/ogg", true)]
    [InlineData("data", "video/mp4", true)]
    [InlineData("data", "application/json", true)]
    [InlineData("uri", "image/png", true)]
    [InlineData("uri", "text/html", true)]
    [InlineData("uri", "audio/wav", true)]
    [InlineData("hosted", "application/pdf", false)]
    public async Task The_adapter_carries_the_kinds_the_attachment_map_lets_through(string kind, string mediaType, bool carried)
    {
        var file = File(kind, mediaType);
        var sent = await SentAsync(new ChatMessage(ChatRole.User, [new TextContent("Read it."), file]));

        sent.ShouldContain("Read it.");
        sent.Contains(Base64Marker, StringComparison.Ordinal).ShouldBe(carried, sent);
        GoogleAttachments.Map("google").CarriesInMessage(file).ShouldBe(carried);
    }

    [Theory]
    [InlineData("image/png", true)]
    [InlineData("image/jpeg", true)]
    [InlineData("image/webp", true)]
    [InlineData("application/pdf", true)]
    [InlineData("text/plain", true)]
    [InlineData("image/gif", false)]
    [InlineData("text/csv", false)]
    [InlineData("audio/ogg", false)]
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

            sent.ShouldContain(Base64Marker);
            var response = JsonNode.Parse(sent)!["contents"]!.AsArray().Last()!["parts"]![0]!["functionResponse"]!;
            (response["response"]?.ToJsonString().Contains(Base64Marker, StringComparison.Ordinal) ?? false).ShouldBe(!asFile, sent);
        }

        GoogleAttachments.Map("google").CarriesInToolResult(file).ShouldBe(asFile);
    }

    private static AIContent File(string kind, string mediaType) => kind switch
    {
        "data" => new DataContent(Encoding.ASCII.GetBytes(Marker), mediaType) { Name = "file.bin" },
        "uri" => new UriContent(new Uri("https://files.example/" + Base64Marker), mediaType),
        _ => new HostedFileContent("file-" + Base64Marker) { MediaType = mediaType },
    };

    private static async Task<string> SentAsync(params ChatMessage[] messages)
    {
        await using var server = StubHttpServer.Respond(200, "OK", Candidate);
        using var sdkClient = new Client(apiKey: TestData.ApiKey, httpOptions: new HttpOptions { BaseUrl = server.BaseAddress.ToString() });

        // The library's own chat client, with nothing of Tracon around it.
        using var client = sdkClient.AsIChatClient(TestData.Model);
        await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        return await server.RequestBody;
    }
}
