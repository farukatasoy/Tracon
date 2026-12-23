using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// A runner closes its run in one order: the closing event to the store, the closing state of the row, what belongs to
/// the end, and only then the sinks. A sink that reads the run back when it hears the end finds the run ended.
/// </summary>
/// <remarks>
/// Before, the closing event went to the sinks the moment it was stored, and the row was closed after: a sink that read
/// the run on <see cref="RunEventType.RunCompleted"/> found it <see cref="RunStatus.Running"/>, and a workflow sink that
/// answered the request it was told about was refused because the run was "not waiting".
/// </remarks>
public sealed class RunEventSinkClosingOrderTests
{
    [Theory]
    [InlineData(RunStatus.Completed, RunEventType.RunCompleted)]
    [InlineData(RunStatus.Failed, RunEventType.RunFailed)]
    [InlineData(RunStatus.Canceled, RunEventType.RunFailed)]
    [InlineData(RunStatus.AwaitingInput, RunEventType.RunAwaitingInput)]
    [InlineData(RunStatus.AwaitingApproval, RunEventType.RunAwaitingInput)]
    public async Task A_sink_that_reads_the_run_when_it_hears_the_end_finds_the_final_status(RunStatus status, RunEventType closing)
    {
        var store = new InMemoryRunStore();
        var sink = new ReadingSink(store);
        var writer = NewWriter(store, sink);

        await writer.StartAsync(Start(writer), "hello");
        await writer.CompleteAsync(status, error: status == RunStatus.Failed ? new RunError { Type = "x", Message = "it broke" } : null);

        var heard = sink.Closing.ShouldHaveSingleItem();
        heard.Event.Type.ShouldBe(closing);
        heard.Row.ShouldNotBeNull().Status.ShouldBe(status, "the row is closed before the sink hears the end");
        heard.StoredEvents.ShouldContain(stored => stored.Sequence == heard.Event.Sequence, "the closing event is in the store too");
    }

    [Fact]
    public async Task What_belongs_to_the_end_is_written_after_the_row_closes_and_before_the_sinks_hear_it()
    {
        var store = new InMemoryRunStore();
        var sink = new ReadingSink(store);
        var writer = NewWriter(store, sink);
        RunStatus? statusSeenByTheHook = null;

        await writer.StartAsync(Start(writer), "hello");
        await writer.CompleteAsync(
            RunStatus.AwaitingInput,
            beforeClosingSinkDispatch: async () =>
            {
                sink.Closing.ShouldBeEmpty("the hook runs before any sink hears the end");
                statusSeenByTheHook = (await store.GetRunAsync(writer.RunId))!.Status;
            });

        statusSeenByTheHook.ShouldBe(RunStatus.AwaitingInput);
        sink.Closing.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_hook_that_fails_does_not_cost_the_sinks_the_end()
    {
        var store = new InMemoryRunStore();
        var sink = new ReadingSink(store);
        var writer = NewWriter(store, sink);

        await writer.StartAsync(Start(writer), "hello");
        await writer.CompleteAsync(
            RunStatus.AwaitingInput,
            beforeClosingSinkDispatch: static () => throw new InvalidOperationException("the inbox is unavailable"));

        sink.Closing.ShouldHaveSingleItem().Event.Type.ShouldBe(RunEventType.RunAwaitingInput);
        (await store.GetRunAsync(writer.RunId))!.Status.ShouldBe(RunStatus.AwaitingInput);
    }

    [Fact]
    public async Task What_belongs_to_the_end_cannot_append_to_the_run_and_does_not_hang_it()
    {
        var store = new InMemoryRunStore();
        var sink = new ReadingSink(store);
        var writer = NewWriter(store, sink);
        Exception? refused = null;

        await writer.StartAsync(Start(writer), "hello");

        // The hook runs under the append gate: without the refusal this append waits for the call that is making it.
        await writer.CompleteAsync(
            RunStatus.AwaitingInput,
            beforeClosingSinkDispatch: async () =>
            {
                refused = await Should.ThrowAsync<InvalidOperationException>(
                    async () => await writer.AppendAsync(new RunEventDraft(RunEventType.MessageDelta) { Text = "late" }));
            }).AsTask().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        refused.ShouldNotBeNull();
        sink.Closing.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_closing_payload_is_written_with_tool_payloads_off_only_when_it_holds_ids_only(bool idsOnly)
    {
        const string Payload = "[{\"requestId\":\"r1\",\"portId\":\"p\"}]";
        var store = new InMemoryRunStore();
        var writer = new RunEventWriter(
            store, new TraconRunRecordingOptions { RecordToolPayloads = false }, NullLogger.Instance, TraconId.NewId(), metrics: null);

        await writer.StartAsync(Start(writer), "hello");
        var closing = await writer.CompleteAsync(
            RunStatus.AwaitingInput, closingEventPayload: Payload, closingPayloadHoldsIdsOnly: idsOnly);

        closing.ShouldNotBeNull().Payload.ShouldBe(idsOnly ? Payload : null);
    }

    [Fact]
    public async Task A_store_that_refuses_the_closing_write_does_not_cost_the_sinks_the_end()
    {
        var inner = new InMemoryRunStore();
        var store = new FaultyRunStore(inner);
        var sink = new ReadingSink(inner);
        var writer = NewWriter(store, sink);

        await writer.StartAsync(Start(writer), "hello");

        // A verdict of the store, not a blip: the writer does not ask again and does not pause.
        store.RefuseCompletes = true;
        await writer.CompleteAsync(RunStatus.Completed);

        sink.Closing.ShouldHaveSingleItem().Event.Type.ShouldBe(RunEventType.RunCompleted);
        writer.ClosingFailure.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_store_that_refuses_the_closing_event_does_not_cost_the_sinks_the_end_or_the_row_its_status()
    {
        var inner = new InMemoryRunStore();
        var store = new FaultyRunStore(inner);
        var sink = new ReadingSink(inner);
        var clock = new ManualClock();
        var writer = NewWriter(store, sink, clock);

        await writer.StartAsync(Start(writer), "hello");

        store.FailEventAppends = true;
        var closing = writer.CompleteAsync(RunStatus.Completed).AsTask();

        // The lost event disables the writer: its closing write waits one pause before it asks.
        await WaitUntil.TrueAsync(() => closing.IsCompleted || clock.Pending.Count > 0, "the closing write to pause");
        clock.Advance(RunEventWriter.CompletionRetryPause);
        await closing;

        var heard = sink.Closing.ShouldHaveSingleItem();
        heard.Row.ShouldNotBeNull().Status.ShouldBe(RunStatus.Completed);
        writer.IsDisabled.ShouldBeTrue();
    }

    [Fact]
    public async Task A_caller_that_stops_during_the_closing_write_does_not_cost_the_sinks_the_end()
    {
        var inner = new InMemoryRunStore();
        var store = new FaultyRunStore(inner);
        var sink = new ReadingSink(inner);
        var writer = NewWriter(store, sink);
        using var stopping = new CancellationTokenSource();

        await writer.StartAsync(Start(writer), "hello");

        store.BeforeComplete = stopping.Cancel;

        await Should.ThrowAsync<OperationCanceledException>(
            () => writer.CompleteAsync(RunStatus.Completed, cancellationToken: stopping.Token).AsTask());

        sink.Closing.ShouldHaveSingleItem().Event.Type.ShouldBe(RunEventType.RunCompleted);
    }

    [Fact]
    public async Task A_canceled_run_with_an_error_names_its_stop_and_one_without_keeps_the_fixed_sentence()
    {
        var store = new InMemoryRunStore();
        var sink = new ReadingSink(store);

        var interrupted = NewWriter(store, sink);
        await interrupted.StartAsync(Start(interrupted), "hello");
        await interrupted.CompleteAsync(
            RunStatus.Canceled,
            error: new RunError { Type = TraconErrorTypes.Interrupted, Message = "The host stopped while this workflow run was executing." });

        var asked = NewWriter(store, sink);
        await asked.StartAsync(Start(asked), "hello");
        await asked.CompleteAsync(RunStatus.Canceled);

        sink.Closing.Single(heard => heard.Event.RunId == interrupted.RunId).Event.Text
            .ShouldBe("The host stopped while this workflow run was executing.");
        sink.Closing.Single(heard => heard.Event.RunId == asked.RunId).Event.Text.ShouldBe("The run was canceled.");

        var storedText = (await store.ReadEventsAsync(interrupted.RunId).ToListAsync())[^1].Text;
        storedText.ShouldBe("The host stopped while this workflow run was executing.", "the store and the sinks get the same event");
    }

    [Fact]
    public async Task A_sink_that_closes_the_run_it_is_told_about_is_refused_and_the_run_still_closes()
    {
        var store = new InMemoryRunStore();
        RunEventWriter? writer = null;
        var sink = new DelegateSink(async runEvent =>
        {
            if (runEvent.Type == RunEventType.RunStarted)
            {
                await writer!.CompleteAsync(RunStatus.Completed);
            }
        });
        writer = NewWriter(store, sink);

        // The sink is disabled for the run: its InvalidOperationException is the sink's failure, not the run's.
        await writer.StartAsync(Start(writer), "hello");
        await writer.CompleteAsync(RunStatus.Completed);

        (await store.GetRunAsync(writer.RunId))!.Status.ShouldBe(RunStatus.Completed);
        sink.Failures.ShouldHaveSingleItem().ShouldBeOfType<InvalidOperationException>();
    }

    private static RunEventWriter NewWriter(IRunStore store, IRunEventSink sink, TimeProvider? clock = null)
        => new(store, new TraconRunRecordingOptions(), NullLogger.Instance, TraconId.NewId(), metrics: null, [sink], clock ?? TimeProvider.System);

    private static RunStartInfo Start(RunEventWriter writer) => new()
    {
        RunId = writer.RunId,
        AgentName = "test-agent",
        StartedAt = DateTimeOffset.UtcNow,
    };

    private sealed record Heard(RunEvent Event, RunRecord? Row, IReadOnlyList<RunEvent> StoredEvents);

    /// <summary>Reads the run and its events back from the store the moment it hears a closing event.</summary>
    private sealed class ReadingSink(IRunStore store) : IRunEventSink
    {
        private readonly List<Heard> _closing = [];

        public IReadOnlyList<Heard> Closing
        {
            get
            {
                lock (_closing)
                {
                    return [.. _closing];
                }
            }
        }

        public async ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            if (runEvent.Type is not (RunEventType.RunCompleted or RunEventType.RunFailed or RunEventType.RunAwaitingInput))
            {
                return;
            }

            var row = await store.GetRunAsync(runEvent.RunId, CancellationToken.None);
            var events = await store.ReadEventsAsync(runEvent.RunId, 0, CancellationToken.None).ToListAsync(CancellationToken.None);

            lock (_closing)
            {
                _closing.Add(new Heard(runEvent, row, events));
            }
        }
    }

    private sealed class DelegateSink(Func<RunEvent, Task> onEvent) : IRunEventSink
    {
        private readonly List<Exception> _failures = [];

        public IReadOnlyList<Exception> Failures => [.. _failures];

        public async ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            try
            {
                await onEvent(runEvent);
            }
            catch (Exception exception)
            {
                _failures.Add(exception);
                throw;
            }
        }
    }
}
