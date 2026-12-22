using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Tracon.Tests.Common;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// The listener of one call: what an untrusted server reports, however fast and however wrong, becomes a bounded run of
/// increasing values in the run's record.
/// </summary>
public sealed class McpToolProgressPumpTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Of_the_values_within_an_interval_the_last_one_is_written_when_it_ends()
    {
        var rig = await Rig.StartAsync(maxEvents: 100, Interval);
        await using var pump = rig.Pump();

        pump.Report(Value(1));
        await rig.WaitForAsync(1);

        // The pause between two events is armed on the clock: only advancing it ends it.
        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(Interval), "the pause between two events to be armed");

        pump.Report(Value(2));
        pump.Report(Value(3));
        pump.Report(Value(4));

        rig.Clock.Advance(Interval);
        await rig.WaitForAsync(2);

        (await rig.ValuesAsync()).ShouldBe([1d, 4d], "of the values within the pause, the last one");
    }

    [Fact]
    public async Task The_value_waiting_when_the_call_ends_is_written_and_nothing_reported_later_is()
    {
        var rig = await Rig.StartAsync(maxEvents: 100, Interval);
        var pump = rig.Pump();

        pump.Report(Value(1));
        await rig.WaitForAsync(1);
        pump.Report(Value(2));

        await pump.DisposeAsync();
        pump.Report(Value(3));

        (await rig.ValuesAsync()).ShouldBe([1d, 2d]);
    }

    [Fact]
    public async Task A_server_that_never_stops_writes_no_more_than_the_most_events_of_a_call()
    {
        var rig = await Rig.StartAsync(maxEvents: 3, TimeSpan.Zero);
        var pump = rig.Pump();

        for (var step = 1; step <= 10_000; step++)
        {
            pump.Report(Value(step));

            if (step == 1)
            {
                await rig.WaitForAsync(1);
            }
        }

        await pump.DisposeAsync();

        var values = await rig.ValuesAsync();
        values.Count.ShouldBeInRange(2, 3);
        values.ShouldBe(values.Order().ToList());
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(-1f)]
    [InlineData(1f)]
    [InlineData(0.5f)]
    public async Task A_value_that_means_nothing_or_does_not_increase_is_dropped(float wrong)
    {
        var rig = await Rig.StartAsync(maxEvents: 100, TimeSpan.Zero);
        var pump = rig.Pump();

        pump.Report(Value(1));
        await rig.WaitForAsync(1);
        pump.Report(Value(wrong));

        await pump.DisposeAsync();

        (await rig.ValuesAsync()).ShouldBe([1d]);
    }

    [Fact]
    public async Task A_cancelled_call_writes_nothing_more()
    {
        var rig = await Rig.StartAsync(maxEvents: 100, Interval);
        using var call = new CancellationTokenSource();
        var pump = rig.Pump(call.Token);

        pump.Report(Value(1));
        await rig.WaitForAsync(1);
        pump.Report(Value(2));

        await call.CancelAsync();
        await pump.DisposeAsync();

        (await rig.ValuesAsync()).ShouldBe([1d]);
    }

    private static ProgressNotificationValue Value(float progress) => new() { Progress = progress, Total = 100 };

    private sealed record Rig(InMemoryRunStore Store, RunEventWriter Writer, ManualClock Clock, McpToolProgressSettings Settings)
    {
        public static async Task<Rig> StartAsync(int maxEvents, TimeSpan interval)
        {
            var store = new InMemoryRunStore();
            var clock = new ManualClock();
            var writer = new RunEventWriter(store, new TraconRunRecordingOptions(), NullLogger.Instance, TraconId.NewId(), metrics: null);

            await writer.StartAsync(
                new RunStartInfo { RunId = writer.RunId, AgentName = "agent", StartedAt = DateTimeOffset.UtcNow },
                query: "hello");

            return new Rig(store, writer, clock, new McpToolProgressSettings(maxEvents, interval, clock, NullLogger.Instance));
        }

        public McpToolProgressPump Pump(CancellationToken call = default)
            => McpToolProgressPump.Start(Writer, "srv_tool", "call-1", Settings, call);

        public async Task<List<RunEvent>> ProgressAsync()
        {
            var events = new List<RunEvent>();

            await foreach (var runEvent in Store.ReadEventsAsync(Writer.RunId))
            {
                if (string.Equals(runEvent.CustomType, RunEventCustomTypes.ToolProgress, StringComparison.Ordinal))
                {
                    events.Add(runEvent);
                }
            }

            return events;
        }

        public async Task<List<double>> ValuesAsync()
            => [.. (await ProgressAsync()).Select(static runEvent =>
            {
                using var payload = JsonDocument.Parse(runEvent.Payload!);

                return payload.RootElement.GetProperty("progress").GetDouble();
            })];

        public Task WaitForAsync(int count)
            => WaitUntil.TrueAsync(async () => (await ProgressAsync()).Count >= count, $"{count} progress events");
    }
}
