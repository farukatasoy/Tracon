using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The agent run stream sends the run's live signals as the run records them: the recorded event byte for byte, with
/// the record's own redaction, between the updates, and only the root run's.
/// </summary>
public sealed class RunSignalLiveStreamTests
{
    [Fact]
    public async Task Each_signal_is_the_recorded_event_sent_before_the_update_that_carries_it()
    {
        await using var host = await StartAsync(Scripted());

        var frames = await OutputTruncationTests.PostStreamingAsync(host);
        var run = await OutputTruncationTests.SingleRunAsync(host);
        var recorded = await OutputTruncationStreamingTests.EventFramesAsync(host, run.Id);

        var live = Custom(frames);
        live.Select(static frame => Read(frame).CustomType).ShouldBe(
        [
            RunEventCustomTypes.Context,
            RunEventCustomTypes.Content,
            RunEventCustomTypes.Citation,
            RunEventCustomTypes.Citation,
        ]);

        // Byte for byte the recorded events, in record order.
        live.Select(static frame => frame.Data).ShouldBe(Custom(recorded).Select(static frame => frame.Data));

        // Each signal comes before the update whose content made it; the run frame stays first and done last.
        frames.Select(static frame => frame.Event).ShouldBe(
            ["run", "custom", "custom", "update", "custom", "update", "custom", "update", "done"]);
        frames.Select(static frame => int.Parse(frame.Id!, System.Globalization.CultureInfo.InvariantCulture))
            .ShouldBe(Enumerable.Range(0, frames.Count));
    }

    [Fact]
    public async Task With_payloads_off_the_live_frames_carry_no_payload_either()
    {
        await using var host = await StartAsync(
            Scripted(),
            static services => services.Configure<TraconOptions>(static options => options.RunRecording.RecordToolPayloads = false));

        var frames = await OutputTruncationTests.PostStreamingAsync(host);

        var live = Custom(frames).Select(Read).ToList();
        live.Where(static signal => !string.Equals(signal.CustomType, RunEventCustomTypes.Context, StringComparison.Ordinal))
            .ShouldAllBe(static signal => signal.Payload == null);
        live.Single(static signal => string.Equals(signal.CustomType, RunEventCustomTypes.Context, StringComparison.Ordinal))
            .Payload.ShouldNotBeNull("counts only, written either way");
        Custom(frames).ShouldAllBe(static frame => !frame.Data.Contains("Q3 report", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_sub_agents_signals_stay_in_its_own_run()
    {
        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            builder.AddModelProvider(new FakeModelProvider("router")
                .CallsTool("background_agents_start_task", new { agentName = "cited", input = "look", description = "look" })
                .CallsTool("background_agents_wait_for_first_completion", new { taskIds = new[] { 1 } })
                .EchoesLastToolResult());
            builder.AddModelProvider(Scripted());
            builder.AddAgent(new AgentDefinition
            {
                Name = "cited",
                Description = "Cites.",
                Instructions = "Answer.",
                Model = new ModelBinding { Provider = "scripted", Model = "scripted-1" },
            });
            builder.AddAgent(new AgentDefinition
            {
                Name = "router",
                Instructions = "Delegate.",
                Model = new ModelBinding { Provider = "router", Model = "router-1" },
                CallableAgents = ["cited"],
            });
        });

        using var response = await host.Client.PostAsync(
            new Uri("/tracon/api/agents/router/run", UriKind.Relative),
            System.Net.Http.Json.JsonContent.Create(new AgentRunRequest { Message = "go" }),
            TestContext.Current.CancellationToken);
        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));

        var store = host.Services.GetRequiredService<IRunStore>();
        var runs = await store.QueryRunsAsync(new RunQuery { OnlyRootRuns = false }, TestContext.Current.CancellationToken);
        var child = runs.Single(static run => run.Depth == 1);
        var childEvents = new List<RunEvent>();

        await foreach (var runEvent in store.ReadEventsAsync(child.Id, cancellationToken: TestContext.Current.CancellationToken))
        {
            childEvents.Add(runEvent);
        }

        childEvents.Count(static e => string.Equals(e.CustomType, RunEventCustomTypes.Citation, StringComparison.Ordinal))
            .ShouldBe(2, "the sub-agent's run records its citations");

        var root = runs.Single(static run => run.Depth == 0);
        var live = Custom(frames).Select(Read).ToList();
        live.ShouldNotBeEmpty();
        live.ShouldAllBe(signal => signal.RunId == root.Id);
        live.ShouldNotContain(static signal => string.Equals(signal.CustomType, RunEventCustomTypes.Citation, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_without_recording_sends_no_signal()
    {
        await using var host = await StartAsync(
            Scripted(),
            static services => services.Configure<TraconOptions>(static options => options.RunRecording.Enabled = false));

        var frames = await OutputTruncationTests.PostStreamingAsync(host);

        Custom(frames).ShouldBeEmpty();
        frames[^1].Event.ShouldBe("done");
    }

    private static List<SseFrame> Custom(IEnumerable<SseFrame> frames)
        => [.. frames.Where(static frame => string.Equals(frame.Event, "custom", StringComparison.Ordinal))];

    private static (Guid RunId, string? CustomType, string? Payload) Read(SseFrame frame)
    {
        using var data = JsonDocument.Parse(frame.Data);
        var root = data.RootElement;

        return (
            root.GetProperty("runId").GetGuid(),
            root.GetProperty("customType").GetString(),
            root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.String ? payload.GetString() : null);
    }

    private static ContentModelProvider Scripted() => new(
    [
        new WebSearchToolCallContent("ws-1") { Queries = ["quarterly report"] },
        new TextContent("The report says revenue grew.")
        {
            Annotations = [new CitationAnnotation { Title = "Q3 report", Url = new Uri("https://store.example.com/q3"), ToolName = "web_search" }],
        },
        new TextContent("the answer")
        {
            Annotations = [new CitationAnnotation { FileId = "file-42", ToolName = "file_search" }],
        },
    ]);

    private static Task<TraconTestHost> StartAsync(ContentModelProvider provider, Action<IServiceCollection>? configureServices = null)
        => TraconTestHost.StartAsync(
            builder => builder.AddModelProvider(provider).AddAgent(OutputTruncationTests.PlainText(maxOutputTokens: null)),
            configureServices: configureServices);
}
