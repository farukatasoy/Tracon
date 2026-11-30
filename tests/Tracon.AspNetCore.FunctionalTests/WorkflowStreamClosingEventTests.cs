using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The last event a workflow stream sends is the closing event the store holds and the sinks heard, field for field.
/// </summary>
/// <remarks>
/// The runner used to build the stream's closing event a second time: it read the event count after the close had taken its
/// number (one too high), stamped its own time, and did not cut the text or the payload to the recording limit. A client that
/// joins the stream's event to the stored one by its sequence found a different event or none.
/// </remarks>
public sealed class WorkflowStreamClosingEventTests
{
    private const string Completing = "completing-flow";
    private const string Failing = "failing-flow";

    [Theory]
    [InlineData(Completing, RunEventType.RunCompleted)]
    [InlineData(Failing, RunEventType.RunFailed)]
    public async Task The_streamed_closing_event_is_the_stored_one(string workflow, RunEventType expected)
    {
        await using var host = await StartAsync(maxPayloadLength: 40);

        var (runId, streamed, first) = await RunAsync(host, workflow);
        var stored = await StoredEventsAsync(host, runId);
        var closing = stored[^1];

        // The start is numbered and stamped as the store holds it too.
        first.GetProperty("sequence").GetInt64().ShouldBe(stored[0].Sequence);
        first.GetProperty("timestamp").GetDateTimeOffset().ShouldBe(stored[0].Timestamp);

        closing.Type.ShouldBe(expected);
        streamed.GetProperty("type").GetString().ShouldBe(expected.ToString());
        streamed.GetProperty("sequence").GetInt64().ShouldBe(closing.Sequence, "the stream numbers the close as the store does");
        streamed.GetProperty("timestamp").GetDateTimeOffset().ShouldBe(closing.Timestamp);
        Text(streamed, "text").ShouldBe(closing.Text);
        Text(streamed, "payload").ShouldBe(closing.Payload);
    }

    [Fact]
    public async Task A_closing_text_over_the_limit_is_cut_in_the_stream_as_in_the_store()
    {
        await using var host = await StartAsync(maxPayloadLength: 40);

        var (runId, streamed, _) = await RunAsync(host, Failing);
        var closing = (await StoredEventsAsync(host, runId))[^1];

        closing.Text.ShouldNotBeNull().Length.ShouldBeLessThan(60, "the store holds the cut text");
        Text(streamed, "text").ShouldBe(closing.Text);
    }

    private static string? Text(JsonElement runEvent, string name)
        => runEvent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Task<TraconTestHost> StartAsync(int maxPayloadLength)
        => TraconTestHost.StartAsync(
            builder => builder
                .UseWorkflows()
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>(
                    "pass",
                    static _ => static (messages, _, _) => new ValueTask<List<ChatMessage>>(messages))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>(
                    "fail",
                    static _ => static (_, _, _) => throw new TraconException(
                        "The step refused the input because it is far longer than the forty characters the recording keeps.")),
            configureServices: services => services.Configure<TraconOptions>(
                options => options.RunRecording.MaxPayloadLength = maxPayloadLength));

    private static async Task<(Guid RunId, JsonElement Closing, JsonElement First)> RunAsync(TraconTestHost host, string workflow)
    {
        var node = string.Equals(workflow, Completing, StringComparison.Ordinal) ? "pass" : "fail";

        using (var saved = await host.Client.PutAsJsonAsync(
                   new Uri($"/tracon/api/workflows/{workflow}", UriKind.Relative),
                   new { kind = "Sequential", nodes = new[] { new { name = node, kind = "Function" } } },
                   TestContext.Current.CancellationToken))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/workflows/{workflow}/run", UriKind.Relative),
            new WorkflowRunHttpRequest { Message = "the input" },
            TestContext.Current.CancellationToken);
        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));

        var runId = JsonDocument.Parse(frames.First(static frame => string.Equals(frame.Event, "run", StringComparison.Ordinal)).Data)
            .RootElement.GetProperty("runId").GetGuid();
        var closing = JsonDocument.Parse(frames.Last(static frame => string.Equals(frame.Event, "event", StringComparison.Ordinal)).Data)
            .RootElement.Clone();

        var first = JsonDocument.Parse(frames.First(static frame => string.Equals(frame.Event, "event", StringComparison.Ordinal)).Data)
            .RootElement.Clone();

        frames[^1].Event.ShouldBe("done");

        return (runId, closing, first);
    }

    private static async Task<List<RunEvent>> StoredEventsAsync(TraconTestHost host, Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in host.Services.GetRequiredService<IRunStore>().ReadEventsAsync(runId, cancellationToken: TestContext.Current.CancellationToken))
        {
            events.Add(runEvent);
        }

        return events;
    }
}
