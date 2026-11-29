namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A run event sink that keeps every event it is handed, in the order it was handed them, for a test that asks what a
/// host's sinks were told.
/// </summary>
/// <remarks>Thread-safe: a run writes from several places at once, and a test must fail on the order, not on a torn list.</remarks>
internal sealed class RecordingRunEventSink : IRunEventSink
{
    private readonly List<RunEvent> _events = [];

    /// <summary>Gets every event the sink was handed.</summary>
    public IReadOnlyList<RunEvent> Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    /// <summary>Gets the events of one run, in the order they arrived.</summary>
    /// <param name="runId">The run.</param>
    /// <returns>The events.</returns>
    public IReadOnlyList<RunEvent> Of(Guid runId)
    {
        lock (_events)
        {
            return [.. _events.Where(runEvent => runEvent.RunId == runId)];
        }
    }

    /// <summary>Gets the closing events of one run: how many times the sink was told that it ended.</summary>
    /// <param name="runId">The run.</param>
    /// <returns>The <see cref="RunEventType.RunCompleted"/> and <see cref="RunEventType.RunFailed"/> events of the run.</returns>
    public IReadOnlyList<RunEvent> ClosingOf(Guid runId)
        => [.. Of(runId).Where(static runEvent => runEvent.Type is RunEventType.RunCompleted or RunEventType.RunFailed)];

    /// <inheritdoc />
    public ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
    {
        lock (_events)
        {
            _events.Add(runEvent);
        }

        return ValueTask.CompletedTask;
    }
}
