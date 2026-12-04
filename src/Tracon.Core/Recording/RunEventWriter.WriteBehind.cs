using Microsoft.Extensions.Logging;

namespace Tracon;

// The queue that writes streamed deltas to the store behind the stream.
public sealed partial class RunEventWriter
{
    /// <summary>Whether the events that are not yet in the store - queued, and in the group being written - are at either bound.</summary>
    /// <remarks>
    /// The group the drain has taken counts until it is written: it is as much lost to a process that dies as the queue is,
    /// and as much memory. Read without the lock, which only the producer under the append gate and the drain write: the
    /// producer sees its own additions, and a count the drain has just emptied that is read late only makes the producer
    /// wait for a drain that is about to end.
    /// </remarks>
    private bool QueueIsFull()
    {
        var count = Volatile.Read(ref _queuedCount) + Volatile.Read(ref _inFlightCount);

        return count > 0
            && (count >= MaxQueuedEvents
                || Volatile.Read(ref _queuedCharacters) + Volatile.Read(ref _inFlightCharacters) >= MaxQueuedCharacters);
    }

    /// <summary>Puts a numbered delta on the queue and makes sure a drain is on its way; runs under the append gate only.</summary>
    private void Enqueue(RunEvent runEvent)
    {
        var startDrain = false;

        lock (_queueLock)
        {
            (_queued ??= new List<RunEvent>(16)).Add(runEvent);
            Volatile.Write(ref _queuedCount, _queuedCount + 1);
            Volatile.Write(ref _queuedCharacters, _queuedCharacters + (runEvent.Text?.Length ?? 0) + (runEvent.Payload?.Length ?? 0));

            if (!_draining)
            {
                _draining = true;
                startDrain = true;
            }
        }

        if (startDrain)
        {
            // Not Task.Run: that would carry the caller's execution context into the drain - the span that happens to be
            // current, the ambient tenant, a transaction a store lent to the caller - and keep it for as long as the drain
            // lives. The drain belongs to the run and to no caller. This overload also queues no delegate, and the work
            // item is created once per writer, so a delta that finds the drain already running pays nothing for it.
            ThreadPool.UnsafeQueueUserWorkItem(_drainWork ??= new DrainWorkItem(this), preferLocal: false);
        }
    }

    /// <summary>A task that completes when the queue of deltas has been written; already complete when nothing is queued.</summary>
    /// <param name="cancellationToken">Stops the waiting, not the writing.</param>
    private Task WaitForQueueAsync(CancellationToken cancellationToken)
    {
        Task idle;

        lock (_queueLock)
        {
            if (!_draining)
            {
                return Task.CompletedTask;
            }

            idle = (_idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        return idle.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Writes whatever is queued before the run closes: with no cancellation, and for no longer than
    /// <see cref="CompletionBudget"/>.
    /// </summary>
    /// <remarks>
    /// The caller's token is left out on purpose. A run that is cancelled, or a caller that walks away from the stream,
    /// still owns the text the model had produced by then, and that text is the answer: the run row carries no output
    /// of its own. A store that does not answer within the budget is given up on like any store that failed: the
    /// writer is disabled and the loss is counted, and the queue that is left is dropped by the drain.
    /// </remarks>
    private async ValueTask FlushQueuedAsync()
    {
        // A writer that is off sends nothing, so the queue it leaves is dropped and there is nothing to wait for.
        if (!_draining || IsDisabled)
        {
            return;
        }

        // The budget is a source of this method's own, disposed before it returns. A timeout handed to Task.WaitAsync
        // completes the wait first and takes its timer down a moment after, so a caller that looks at the clock the instant
        // the run is over could still find that timer armed; the closing write keeps its budget the same way.
        using var budget = new CancellationTokenSource(CompletionBudget, _timeProvider);

        try
        {
            await WaitForQueueAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
        {
            // The budget ran out: the store did not take the queued events in time, and the writer gives up on it.
            Disable(ex, RunRecordingStages.Event);
        }
    }

    /// <summary>Takes the queue group by group to the store until nothing is left; the one drain of this writer.</summary>
    /// <remarks>
    /// <para>
    /// Never throws: it is started with nobody waiting on its result, so everything a store can do is caught here.
    /// A group that fails is lost whole and turns the writer off (<see cref="Disable"/>), like an event that failed on
    /// the way it was written before; what is queued after that is dropped without being sent.
    /// </para>
    /// <para>
    /// No token: a cancelled run still has its text to write. The drain ends when the queue is empty, so it lives only
    /// as long as there is something to write.
    /// </para>
    /// </remarks>
    private async Task DrainAsync()
    {
        try
        {
            while (TryTakeGroup() is { } group)
            {
                if (!IsDisabled)
                {
                    try
                    {
                        await _store.AppendEventsAsync(group, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (OperationCancellation.IsFailure(ex, CancellationToken.None))
                    {
                        LogLostGroup(group);
                        Disable(ex, RunRecordingStages.Event);
                    }
                }

                group.Clear();
                Volatile.Write(ref _inFlightCount, 0);
                Volatile.Write(ref _inFlightCharacters, 0);
            }
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, CancellationToken.None))
        {
            AbandonDrain();
        }
    }

    /// <summary>
    /// Ends a drain that died of something the loop is not meant to throw (a logger that throws while the lost group is
    /// being reported) so that it cannot hold the writer for ever.
    /// </summary>
    /// <remarks>
    /// A drain that ended with its flag still set would make every later event of the run wait for a queue nobody empties.
    /// The writer is turned off, which is what a refused group does too, and whoever waits for the queue is let go.
    /// </remarks>
    private void AbandonDrain()
    {
        TaskCompletionSource? idle;

        Interlocked.Exchange(ref _disabled, 1);

        lock (_queueLock)
        {
            _queued?.Clear();
            _inFlight?.Clear();
            Volatile.Write(ref _queuedCount, 0);
            Volatile.Write(ref _queuedCharacters, 0);
            Volatile.Write(ref _inFlightCount, 0);
            Volatile.Write(ref _inFlightCharacters, 0);
            _draining = false;
            idle = _idle;
            _idle = null;
        }

        idle?.TrySetResult();
    }

    /// <summary>
    /// Takes everything that is queued as one group, or - when nothing is - ends the drain and wakes whoever waits for the
    /// queue to be empty.
    /// </summary>
    /// <returns>The group; <see langword="null"/> when the drain is over.</returns>
    private List<RunEvent>? TryTakeGroup()
    {
        TaskCompletionSource? idle;

        lock (_queueLock)
        {
            if (_queued is { Count: > 0 } queued)
            {
                // Two lists trade places: the one the producers filled is the group, and the one the last group was
                // written from (empty by now) is what they fill next.
                _queued = _inFlight ?? new List<RunEvent>(queued.Capacity);
                _inFlight = queued;
                Volatile.Write(ref _inFlightCount, _queuedCount);
                Volatile.Write(ref _inFlightCharacters, _queuedCharacters);
                Volatile.Write(ref _queuedCount, 0);
                Volatile.Write(ref _queuedCharacters, 0);

                return queued;
            }

            _draining = false;
            idle = _idle;
            _idle = null;
        }

        idle?.TrySetResult();

        return null;
    }

    private void LogLostGroup(List<RunEvent> group)
        => _logger.LogWarning(
            "Run {RunId} lost {Count} streamed events (sequence {First} to {Last}) that were queued for the store; " +
            "the stream the store holds ends before them.",
            RunId,
            group.Count,
            group[0].Sequence,
            group[^1].Sequence);

    /// <summary>The thread pool entry of the drain: one instance per writer, no allocation per start.</summary>
    private sealed class DrainWorkItem(RunEventWriter writer) : IThreadPoolWorkItem
    {
        public void Execute() => _ = writer.DrainAsync();
    }
}
