using System.ClientModel;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using Tracon.ProviderCore.Tests;

namespace Tracon.OpenAI.UnitTests;

/// <summary>
/// What the Microsoft.Extensions.AI OpenAI adapter puts on the wire for each kind of file, read from the request body.
/// </summary>
/// <remarks>
/// Tracon refuses a file of this turn that the surface does not carry (<c>OpenAIAttachments</c>), because the
/// adapter leaves it out without an error. The table below is that ring's table. A library upgrade that starts carrying a
/// kind, or stops, turns a row red here, and the ring is changed with it.
/// </remarks>
public sealed class OpenAIAdapterContentMapTests
{
    private const string Chat = """{"id":"c","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""";
    private const string Responses = """{"id":"r","object":"response","created_at":1,"status":"completed","model":"m","output":[{"type":"message","id":"i","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ok","annotations":[]}]}]}""";

    /// <summary>ASCII whose base64 has neither <c>+</c> nor <c>/</c>, so no JSON writer escapes it.</summary>
    private const string Marker = "TRACONMARKER";

    private static readonly string Base64Marker = Convert.ToBase64String(Encoding.ASCII.GetBytes(Marker));

    [Theory]
    [InlineData(false, "data", "image/png", true)]
    [InlineData(false, "data", "application/pdf", true)]
    [InlineData(false, "data", "audio/mpeg", true)]
    [InlineData(false, "data", "audio/wav", true)]
    [InlineData(false, "data", "audio/ogg", false)]
    [InlineData(false, "data", "video/mp4", false)]
    [InlineData(false, "data", "application/json", false)]
    [InlineData(false, "data", "text/plain", false)]
    [InlineData(false, "uri", "image/png", true)]
    [InlineData(false, "uri", "application/pdf", false)]
    [InlineData(false, "uri", "text/html", false)]
    [InlineData(false, "uri", "audio/wav", false)]
    [InlineData(false, "hosted", "application/pdf", true)]
    [InlineData(true, "data", "image/png", true)]
    [InlineData(true, "data", "application/pdf", true)]
    [InlineData(true, "data", "audio/mpeg", false)]
    [InlineData(true, "data", "audio/wav", false)]
    [InlineData(true, "data", "audio/ogg", false)]
    [InlineData(true, "data", "video/mp4", false)]
    [InlineData(true, "data", "application/json", false)]
    [InlineData(true, "data", "text/plain", false)]
    [InlineData(true, "uri", "image/png", true)]
    [InlineData(true, "uri", "application/pdf", true)]
    [InlineData(true, "uri", "text/html", false)]
    [InlineData(true, "uri", "audio/wav", false)]
    [InlineData(true, "hosted", "application/pdf", true)]
    public async Task The_adapter_carries_the_kinds_the_attachment_ring_lets_through(
        bool responses,
        string kind,
        string mediaType,
        bool carried)
    {
        await using var server = StubHttpServer.RespondToEvery(200, "OK", responses ? Responses : Chat);
        using var client = Adapter(server.BaseAddress, responses);
        AIContent content = kind switch
        {
            "data" => new DataContent(Encoding.ASCII.GetBytes(Marker), mediaType) { Name = "file.bin" },
            "uri" => new UriContent(new Uri("https://files.example/" + Base64Marker), mediaType),
            _ => new HostedFileContent("file-" + Base64Marker) { MediaType = mediaType },
        };

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [new TextContent("Read it."), content])],
            cancellationToken: TestContext.Current.CancellationToken);

        var sent = server.RequestBodies.ShouldHaveSingleItem();
        sent.ShouldContain("Read it.");
        sent.Contains(Base64Marker, StringComparison.Ordinal).ShouldBe(carried, sent);
        OpenAIAttachments.Map("acme", responses).CarriesInMessage(content).ShouldBe(carried);
    }

    [Theory]
    [InlineData(false, "audio/ogg")]
    [InlineData(false, "image/png")]
    [InlineData(false, "application/pdf")]
    [InlineData(false, "text/plain")]
    [InlineData(true, "audio/ogg")]
    [InlineData(true, "image/png")]
    [InlineData(true, "application/pdf")]
    [InlineData(true, "text/plain")]
    public async Task A_file_in_a_tool_result_is_a_file_on_responses_and_base64_text_on_chat_completions(bool responses, string mediaType)
    {
        await using var server = StubHttpServer.RespondToEvery(200, "OK", responses ? Responses : Chat);
        using var client = Adapter(server.BaseAddress, responses);
        var file = new DataContent(Encoding.ASCII.GetBytes(Marker), mediaType) { Name = "voice.ogg" };

        await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.User, "Record it."),
                new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "record")]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", file)]),
            ],
            cancellationToken: TestContext.Current.CancellationToken);

        var sent = JsonNode.Parse(server.RequestBodies.ShouldHaveSingleItem())!;

        if (responses)
        {
            var part = sent["input"]!.AsArray().Last()!["output"]!.AsArray().ShouldHaveSingleItem()!;
            part["type"]!.GetValue<string>().ShouldBe(mediaType.StartsWith("image/", StringComparison.Ordinal) ? "input_image" : "input_file");
            part.ToJsonString().ShouldContain(Base64Marker);
        }
        else
        {
            sent["messages"]!.AsArray().Last()!["content"]!.ToJsonString().ShouldContain(Base64Marker);
        }

        OpenAIAttachments.Map("acme", responses).CarriesInToolResult(file).ShouldBe(responses);
    }

    private static IChatClient Adapter(Uri endpoint, bool responses)
    {
        var client = new OpenAIClient(new ApiKeyCredential("test-key"), new OpenAIClientOptions { Endpoint = endpoint });

#pragma warning disable OPENAI001, MAAI001 // The same Responses path the factory builds.
        return responses
            ? client.GetResponsesClient().AsIChatClientWithStoredOutputDisabled("m")
            : client.GetChatClient("m").AsIChatClient();
#pragma warning restore OPENAI001, MAAI001
    }
}
