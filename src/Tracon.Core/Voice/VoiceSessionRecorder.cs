using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Where the record of a voice conversation goes when the conversation ends: into the store, then to the host's observers.
/// </summary>
/// <remarks>
/// <para>
/// One collaborator for both kinds of conversation (the one Tracon runs and the one a provider hosts), so that the order is
/// written once: the record is written first, and the observers hear of it afterwards, with what the store said. It stands
/// where the store stood in the constructors of the conversation driver and of the live session host, so that neither grows
/// a parameter for the observers.
/// </para>
/// <para>
/// Neither step may change how a conversation ends. A store that throws is logged and reported as not saved; an observer that
/// throws or is late is logged, and the observers after it are called all the same. They are called together and not one
/// after the other, so the time an observer can cost is the budget once and not the budget for each of them. Each call
/// starts on the thread pool and not on the caller's thread: an observer that blocks before it returns a task is as late as
/// one that returns a task that never completes, and is cut at the same budget.
/// </para>
/// <para>
/// A conversation Tracon runs awaits the notice (<see cref="NotifyEndedAsync"/>), after its socket is closed. A provider-hosted
/// live session starts it in the background (<see cref="QueueEnded"/>), so that a close never waits for an observer and a host
/// that closes many sessions at once pays the budget once and not once for each session; <see cref="DrainQueuedAsync"/> is
/// what a stopping host waits for.
/// </para>
/// </remarks>
internal sealed class VoiceSessionRecorder
{
    /// <summary>How long the observers are given: the time one conversation's end can wait for them, not a setting.</summary>
    internal static readonly TimeSpan ObserverBudget = TimeSpan.FromSeconds(10);

    private readonly IVoiceSessionStore _store;
    private readonly IVoiceSessionObserver[] _observers;
    private readonly ILogger<VoiceSessionRecorder> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<long, Task> _queued = new();

    private long _queuedCount;

    /// <summary>Initializes a new instance of the <see cref="VoiceSessionRecorder"/> class.</summary>
    /// <param name="store">The store the record is written to.</param>
    /// <param name="observers">The host's observers; empty when it registered none.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">The time source of the observers' budget.</param>
    /// <exception cref="ArgumentNullException">One of the required dependencies is <see langword="null"/>.</exception>
    public VoiceSessionRecorder(
        IVoiceSessionStore store,
        IEnumerable<IVoiceSessionObserver> observers,
        ILogger<VoiceSessionRecorder> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(observers);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _observers = [.. observers];
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Registers the recorder for a layer that writes voice records, once however many layers ask.</summary>
    /// <param name="services">The service collection.</param>
    public static void AddTo(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(static provider => new VoiceSessionRecorder(
            provider.GetRequiredService<IVoiceSessionStore>(),
            provider.GetServices<IVoiceSessionObserver>(),
            provider.GetRequiredService<ILogger<VoiceSessionRecorder>>(),
            provider.GetService<TimeProvider>()));
    }

    /// <summary>Writes a record to the store.</summary>
    /// <param name="record">The record.</param>
    /// <returns><see langword="true"/> when the store took it; <see langword="false"/> when it threw.</returns>
    /// <remarks>
    /// Observability does not break functionality, whatever the store throws: a database that is down throws its own
    /// exception type, not Tracon's, and the conversation still closes.
    /// </remarks>
    public async ValueTask<bool> TrySaveAsync(VoiceSessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        try
        {
            await _store.SaveAsync(record, CancellationToken.None).ConfigureAwait(false);

            return true;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(exception, "The record of voice session {SessionId} could not be written.", record.SessionId);

            return false;
        }
    }

    /// <summary>Tells the observers that a conversation has ended.</summary>
    /// <param name="record">The closing record.</param>
    /// <param name="recordSaved">Whether the store took the record.</param>
    /// <returns>A task that completes when every observer has returned or has run out of its budget; it never fails.</returns>
    public async ValueTask NotifyEndedAsync(VoiceSessionRecord record, bool recordSaved)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (_observers.Length == 0)
        {
            return;
        }

        var ended = new VoiceSessionEnded { Record = record, RecordSaved = recordSaved };

        // The observers get a token of their own and not the connection's: the client is gone by now, and a token that
        // follows its request would cancel every observer of a conversation the client simply closed.
        using var budget = new CancellationTokenSource(ObserverBudget, _timeProvider);
        var calls = new Task[_observers.Length];

        for (var i = 0; i < calls.Length; i++)
        {
            calls[i] = CallAsync(_observers[i], ended, budget.Token);
        }

        await Task.WhenAll(calls).ConfigureAwait(false);
    }

    /// <summary>Starts the notice in the background, for a close that must not wait for the observers.</summary>
    /// <param name="record">The closing record.</param>
    /// <param name="recordSaved">Whether the store took the record.</param>
    /// <remarks>
    /// The notice is the same as <see cref="NotifyEndedAsync"/>'s and is tracked until it ends, so that
    /// <see cref="DrainQueuedAsync"/> can wait for it. It starts from the caller's execution context, which carries the
    /// tenant of a live session.
    /// </remarks>
    public void QueueEnded(VoiceSessionRecord record, bool recordSaved)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (_observers.Length == 0)
        {
            return;
        }

        var id = Interlocked.Increment(ref _queuedCount);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Tracked before it starts: a notice that ended first would otherwise be added after it was removed.
        _queued[id] = done.Task;

        _ = Task.Run(async () =>
        {
            try
            {
                await NotifyEndedAsync(record, recordSaved).ConfigureAwait(false);
            }
            finally
            {
                _queued.TryRemove(id, out _);
                done.TrySetResult();
            }
        });
    }

    /// <summary>Waits for every notice <see cref="QueueEnded"/> started and has not yet ended.</summary>
    /// <returns>A task that completes when they have; it never fails, and none of them runs longer than the budget.</returns>
    public Task DrainQueuedAsync() => Task.WhenAll(_queued.Values);

    /// <summary>Calls one observer and waits for it no longer than the budget; nothing it does escapes.</summary>
    private async Task CallAsync(IVoiceSessionObserver observer, VoiceSessionEnded ended, CancellationToken budget)
    {
        Task? pending = null;

        try
        {
            // 🚨 On the thread pool, not inline: the wait below can only start once the call has returned, so an observer that
            // blocks before it returns a task would hold this loop, its own budget and every observer after it.
            pending = Task.Run(() => observer.OnEndedAsync(ended, budget).AsTask(), CancellationToken.None);

            await pending.WaitAsync(budget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            // The budget is spent. The call may still be running, and what it ends with is looked at, so that an exception
            // nobody awaits does not surface later as an unobserved one.
            Observe(pending);

            _logger.LogWarning(
                "Voice session observer {Observer} did not return within {Budget} for session {SessionId}; it is not waited for any longer.",
                observer.GetType().Name,
                ObserverBudget,
                ended.Record.SessionId);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            // The observer is the host's code and may throw anything, in the call or in the task it returns.
            _logger.LogWarning(
                exception,
                "Voice session observer {Observer} failed for session {SessionId}; the other observers are called all the same.",
                observer.GetType().Name,
                ended.Record.SessionId);
        }
    }

    private static void Observe(Task? pending)
        => _ = pending?.ContinueWith(
            static finished => _ = finished.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
