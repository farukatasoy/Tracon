using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The text of a text file reaches a model behind the OpenAI client library, which has no part for such a file and left it
/// out of the request without an error.
/// </summary>
/// <remarks>What the adapter sends is read from the socket: the options object would not show that a part was dropped.</remarks>
public sealed class OpenAITextFileTests
{
    private const string Chat = """{"id":"c","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""";
    private const string Responses = """{"id":"r","object":"response","created_at":1,"status":"completed","model":"m","output":[{"type":"message","id":"i","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ok","annotations":[]}]}]}""";

    [Theory]
    [InlineData(OpenAIProviderNames.ChatCompletions, "text/plain", false)]
    [InlineData(OpenAIProviderNames.ChatCompletions, "text/csv", true)]
    [InlineData(OpenAIProviderNames.Responses, "text/plain", false)]
    [InlineData(AzureOpenAIProviderNames.AzureOpenAI, "text/plain; charset=utf-8", false)]
    public async Task The_text_of_a_text_file_is_in_the_request(string providerName, string mediaType, bool utf16)
    {
        await using var server = await ScriptedAnswerServer.StartAsync(context => context.Response.WriteAsync(
            string.Equals(providerName, OpenAIProviderNames.Responses, StringComparison.Ordinal) ? Responses : Chat,
            context.RequestAborted));
        await using var services = Services(server.BaseAddress);
        using var client = services.GetServices<IModelProvider>()
            .Single(candidate => string.Equals(candidate.Name, providerName, StringComparison.Ordinal))
            .CreateChatClient(new ModelBinding { Provider = providerName, Model = "m" });

        byte[] bytes = utf16
            ? [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes("ORDER-442 \u00e9t\u00e9")]
            : Encoding.UTF8.GetBytes("ORDER-442 \u00e9t\u00e9");
        var message = new ChatMessage(ChatRole.User, [new TextContent("What is in the file?"), new DataContent(bytes, mediaType) { Name = "notes.txt" }]);

        await client.GetResponseAsync([message], cancellationToken: TestContext.Current.CancellationToken);

        var sent = Texts(server.Bodies.ShouldHaveSingleItem()).ToList();
        sent.ShouldContain("What is in the file?", StringComparer.Ordinal);
        sent.ShouldContain("File: notes.txt\n\nORDER-442 \u00e9t\u00e9", StringComparer.Ordinal);
        message.Contents[1].ShouldBeOfType<DataContent>("the caller's message is not changed");
    }

    private static IEnumerable<string> Texts(System.Text.Json.Nodes.JsonNode? node)
        => node switch
        {
            System.Text.Json.Nodes.JsonObject owner => owner.SelectMany(static pair => Texts(pair.Value)),
            System.Text.Json.Nodes.JsonArray list => list.SelectMany(Texts),
            System.Text.Json.Nodes.JsonValue value when value.TryGetValue<string>(out var text) => [text],
            _ => [],
        };

    private static ServiceProvider Services(Uri endpoint)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTracon()
            .UseOpenAI("test-key", options =>
            {
                options.Endpoint = endpoint;
                options.EnableResponsesSurface = true;
            })
            .UseAzureOpenAI(endpoint, "test-key");

        return services.BuildServiceProvider();
    }
}
