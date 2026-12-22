using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AGUI.Abstractions;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// With every option off, the event stream of a turn is byte for byte what it was before state sharing and the snapshot
/// existed, whatever the request carries in <c>state</c> and <c>context</c>.
/// </summary>
/// <remarks>
/// The expected frames were read from the endpoint before those options existed, plus the run's context breakdown, a
/// <c>CUSTOM</c> event every run sends; only the identities a run generates are replaced. A frame that gains, loses or
/// reorders anything fails here.
/// </remarks>
public sealed partial class AGUIStreamUnchangedTests
{
    private const string Expected = """
        data: {"type":"RUN_STARTED","threadId":"t-golden","runId":"r1","protocolVersion":"1.0"}
        data: {"type":"CUSTOM","name":"tracon.run","value":{"runId":"{guid}","threadId":"t-golden"}}
        data: {"type":"CUSTOM","name":"tracon.context","value":{"toolName":null,"toolCallId":null,"text":"context: 2 messages","payload":{"type":"context","sources":[{"type":"External","count":2}]}}}
        data: {"type":"TOOL_CALL_START","toolCallId":"{id}","toolCallName":"add_to_cart","parentMessageId":"tracon-message-1"}
        data: {"type":"TOOL_CALL_ARGS","toolCallId":"{id}","delta":"{\n  \u0022item\u0022: \u0022apple\u0022\n}"}
        data: {"type":"TOOL_CALL_END","toolCallId":"{id}"}
        data: {"type":"TOOL_CALL_RESULT","messageId":"{id}","toolCallId":"{id}","content":"{\n  \u0022cart\u0022: 3\n}"}
        data: {"type":"TEXT_MESSAGE_START","messageId":"tracon-message-2","role":"assistant","name":"golden"}
        data: {"type":"TEXT_MESSAGE_CONTENT","messageId":"tracon-message-2","delta":"Added."}
        data: {"type":"TEXT_MESSAGE_END","messageId":"tracon-message-2"}
        data: {"type":"RUN_FINISHED","threadId":"t-golden","runId":"r1","outcome":{"type":"success"}}
        """;

    [Fact]
    public async Task With_every_option_off_the_stream_of_a_turn_that_carries_state_and_context_is_unchanged()
    {
        var model = new FakeModelProvider("golden-model").CallsTool("add_to_cart", new { item = "apple" }).RespondsWith("Added.");

        await using var host = await AGUITestHost.StartAsync(builder => builder
            .AddModelProvider(model)
            .AddTool((Func<string, object>)(static item => new { cart = 3 }), name: "add_to_cart", description: "Adds.")
            .AddAgent(TestAgents.Definition("golden", "golden-model", "add_to_cart")));

        var input = AGUIInputs.User("t-golden", "add an apple", "r1");
        input.State = JsonDocument.Parse("""{"cart":2}""").RootElement.Clone();
        input.Context = [new AGUIContext { Description = "page", Value = "shop" }];

        var response = await host.RunAsync("golden", input);

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);

        var frames = string.Join('\n', response.Frames.Where(static frame => frame.StartsWith("data:", StringComparison.Ordinal)));
        var normalized = Identity().Replace(Run().Replace(frames, "{guid}"), "{id}")
            .Replace("\\r\\n", "\\n", StringComparison.Ordinal);

        normalized.ShouldBe(Expected.ReplaceLineEndings("\n"));
    }

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Run();

    [GeneratedRegex("[0-9a-f]{32}", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Identity();
}
