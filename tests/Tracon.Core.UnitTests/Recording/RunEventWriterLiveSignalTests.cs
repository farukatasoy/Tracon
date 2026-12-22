using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// The live hook of a run stream (<c>TraconRunOptions.AfterLiveSignalRecorded</c>): the writer hands it the live
/// signals as it records them, and nothing of the hook's trouble reaches the run.
/// </summary>
public sealed class RunEventWriterLiveSignalTests
{
    [Fact]
    public async Task The_live_signals_reach_the_hook_in_record_order_and_nothing_else_does()
    {
        var sent = new List<RunEvent>();
        var writer = await CreateStartedWriterAsync(hook: (runEvent, _) =>
        {
            sent.Add(runEvent);

            return ValueTask.CompletedTask;
        });

        await writer.AppendAsync(new RunEventDraft(RunEventType.MessageDelta) { Text = "delta" });
        var citation = await writer.AppendReservedAsync(Signal(RunEventCustomTypes.Citation));
        await writer.AppendReservedAsync(Signal(RunEventCustomTypes.OutputTruncated));
        await writer.AppendAsync(new RunEventDraft(RunEventType.Custom) { CustomType = "contoso.citation" });
        var content = await writer.AppendReservedAsync(Signal(RunEventCustomTypes.Content));
        var context = await writer.AppendReservedAsync(Signal(RunEventCustomTypes.Context));
        var progress = await writer.AppendToolProgressAsync("srv_tool", "call-1", 1, 2, "half", CancellationToken.None);

        sent.ShouldBe([citation, content, context, progress]);
    }

    [Fact]
    public async Task With_payloads_off_the_hook_gets_the_redacted_event()
    {
        var sent = new List<RunEvent>();
        var writer = await CreateStartedWriterAsync(
            hook: (runEvent, _) =>
            {
                sent.Add(runEvent);

                return ValueTask.CompletedTask;
            },
            options: new TraconRunRecordingOptions { RecordToolPayloads = false });

        await writer.AppendReservedAsync(Signal(RunEventCustomTypes.Citation));
        await writer.AppendToolProgressAsync("srv_tool", "call-1", 3, 4, "secret message", CancellationToken.None);

        sent[0].Payload.ShouldBeNull();

        using var progress = JsonDocument.Parse(sent[1].Payload!);
        progress.RootElement.GetProperty("progress").GetDouble().ShouldBe(3);
        progress.RootElement.GetProperty("total").GetDouble().ShouldBe(4);
        progress.RootElement.TryGetProperty("message", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task A_hook_that_fails_is_switched_off_for_the_run_and_the_record_goes_on()
    {
        var calls = 0;
        var store = new InMemoryRunStore();
        var writer = await CreateStartedWriterAsync(
            hook: (_, _) =>
            {
                calls++;

                throw new InvalidOperationException("the stream broke");
            },
            store: store);

        await writer.AppendReservedAsync(Signal(RunEventCustomTypes.Citation));
        await writer.AppendReservedAsync(Signal(RunEventCustomTypes.Citation));

        calls.ShouldBe(1);
        writer.IsDisabled.ShouldBeFalse("a stream failure is not a store failure");
        (await EventsAsync(store, writer.RunId)).Count(static e => string.Equals(e.CustomType, RunEventCustomTypes.Citation, StringComparison.Ordinal)).ShouldBe(2);
    }

    [Fact]
    public async Task A_hook_that_does_not_return_is_dropped_after_the_sink_timeout()
    {
        var clock = new ManualClock();
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var writer = await CreateStartedWriterAsync(
            hook: (_, _) =>
            {
                calls++;

                return new ValueTask(hanging.Task);
            },
            options: new TraconRunRecordingOptions { SinkTimeout = TimeSpan.FromSeconds(10) },
            clock: clock);

        var first = writer.AppendReservedAsync(Signal(RunEventCustomTypes.Citation)).AsTask();
        await WaitUntil.TrueAsync(() => calls == 1, "the writer to hand the signal to the hook");
        first.IsCompleted.ShouldBeFalse();

        clock.Advance(TimeSpan.FromSeconds(10));
        await first.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await writer.AppendReservedAsync(Signal(RunEventCustomTypes.Citation));

        calls.ShouldBe(1);
        hanging.SetResult();
    }

    [Fact]
    public async Task A_cancellation_of_the_caller_is_not_swallowed()
    {
        using var cancellation = new CancellationTokenSource();
        var writer = await CreateStartedWriterAsync(hook: async (_, token) =>
        {
            await cancellation.CancelAsync();
            token.ThrowIfCancellationRequested();
        });

        await Should.ThrowAsync<OperationCanceledException>(
            async () => await writer.AppendReservedAsync(Signal(RunEventCustomTypes.Citation), cancellation.Token));
    }

    [Fact]
    public async Task An_append_from_inside_the_hook_fails_instead_of_waiting_for_itself()
    {
        Exception? refused = null;
        RunEventWriter? writer = null;
        writer = await CreateStartedWriterAsync(hook: async (_, _) =>
        {
            refused = await Record.ExceptionAsync(async () => await writer!.AppendAsync(new RunEventDraft(RunEventType.MessageDelta) { Text = "x" }));
        });

        await writer.AppendReservedAsync(Signal(RunEventCustomTypes.Citation)).AsTask()
            .WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        refused.ShouldBeOfType<InvalidOperationException>();
    }

    private static RunEventDraft Signal(string customType)
        => new(RunEventType.Custom) { CustomType = customType, Text = "summary", Payload = "{\"k\":1}" };

    private static async Task<List<RunEvent>> EventsAsync(InMemoryRunStore store, Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in store.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        return events;
    }

    private static async Task<RunEventWriter> CreateStartedWriterAsync(
        Func<RunEvent, CancellationToken, ValueTask> hook,
        TraconRunRecordingOptions? options = null,
        ManualClock? clock = null,
        InMemoryRunStore? store = null)
    {
        var writer = new RunEventWriter(
            store ?? new InMemoryRunStore(),
            options ?? new TraconRunRecordingOptions(),
            NullLogger.Instance,
            TraconId.NewId(),
            metrics: null,
            sinks: null,
            clock)
        {
            LiveSignals = hook,
        };

        await writer.StartAsync(
            new RunStartInfo { RunId = writer.RunId, AgentName = "test-agent", StartedAt = DateTimeOffset.UtcNow },
            query: "hello");

        return writer;
    }
}
