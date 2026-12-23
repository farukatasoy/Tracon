using Microsoft.Extensions.Logging;

namespace Tracon;

// Appends an event: numbers it, builds and validates it, writes it to the store,
// and hands it to every sink.
public sealed partial class RunEventWriter
{
    /// <summary>Appends an event to the stream and assigns its sequence number.</summary>
    /// <param name="draft">The event draft.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The event with its sequence number and timestamp assigned. The event
    /// is <strong>produced</strong> even if the store fails or the writer is
    /// disabled.
    /// </returns>
    /// <remarks>
    /// Returning the event is for workflow execution: the streaming endpoint
    /// must both write the same event to the store and send it to the client,
    /// and building it a second time would split the sequence number in two.
    /// Returning a value from a disabled writer is also deliberate — closing
    /// observability must not interrupt the response streaming to the client.
    /// </remarks>
    public ValueTask<RunEvent> AppendAsync(RunEventDraft draft, CancellationToken cancellationToken = default)
        => AppendCoreAsync(draft, allowReserved: false, toStore: true, cancellationToken);

    /// <summary>
    /// Appends an event whose <see cref="RunEventDraft.CustomType"/> falls
    /// under <see cref="RunEventCustomTypes.ReservedPrefix"/> — the one check
    /// <see cref="AppendAsync"/> exists to enforce against every OTHER
    /// caller. <c>internal</c> so only Tracon's own code (today: the
    /// quota threshold notice) can reach it; a consumer only ever sees the
    /// public, reserved-rejecting <see cref="AppendAsync"/>.
    /// </summary>
    /// <param name="draft">The event draft. <see cref="RunEventDraft.CustomType"/> must still be a valid shape.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The event with its sequence number and timestamp assigned.</returns>
    internal ValueTask<RunEvent> AppendReservedAsync(RunEventDraft draft, CancellationToken cancellationToken = default)
        => AppendCoreAsync(draft, allowReserved: true, toStore: true, cancellationToken);

    /// <summary>Appends one progress report of a tool call (<see cref="RunEventCustomTypes.ToolProgress"/>).</summary>
    /// <param name="toolName">The tool the call runs.</param>
    /// <param name="toolCallId">The call's identity, when the loop called the tool.</param>
    /// <param name="progress">The progress, a finite number of zero or more.</param>
    /// <param name="total">The total the server gave.</param>
    /// <param name="message">
    /// The server's message. Written only while <c>RecordToolPayloads</c> is on: it is the server's free text, and the
    /// numbers around it are written either way.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The event with its sequence number and timestamp assigned.</returns>
    internal ValueTask<RunEvent> AppendToolProgressAsync(
        string toolName,
        string? toolCallId,
        float progress,
        float? total,
        string? message,
        CancellationToken cancellationToken)
        => AppendReservedAsync(
            ToolProgressEventPayload.Describe(
                toolName,
                toolCallId,
                progress,
                total,
                _options.RecordToolPayloads ? message : null,
                _options.MaxPayloadLength),
            cancellationToken);

    private async ValueTask<RunEvent> AppendCoreAsync(RunEventDraft draft, bool allowReserved, bool toStore, CancellationToken cancellationToken)
    {
        ValidateCustomType(draft, allowReserved);

        if (ReferenceEquals(DispatchingWriter.Value, this))
        {
            throw new InvalidOperationException(
                "Nothing a run calls while it writes an event (an IRunEventSink, the live stream, what it records at its " +
                "end) can append to that run: its events are written one at a time, and this append would wait for the " +
                "event that call is still handling.");
        }

        // The caller's token, so a cancelled caller stops waiting just as its store
        // write would have stopped. A closing event after a cancellation is written
        // on CancellationToken.None and still takes its turn.
        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (toStore && !IsDisabled && IsStreamedDelta(draft.Type) && _options.WriteDeltasBehind)
            {
                return await AppendBehindAsync(draft, allowReserved, cancellationToken).ConfigureAwait(false);
            }

            // 🚨 Every other event waits for the deltas queued before it, and only then goes to the store itself.
            // Written ahead of them it would put event 6 in the store before event 5, and a process that died in
            // between would leave a hole in the sequence numbers instead of the shorter stream it leaves now. The
            // gate is held, so nothing queues behind this wait: the queue can only shrink. A writer that is off writes
            // nothing to the store, so there is no order left to keep, and a drain stuck in a store that never answers
            // (the writer gave up on it at the end of the run) must not hold the events that need no store.
            if (_draining && !IsDisabled)
            {
                await WaitForQueueAsync(cancellationToken).ConfigureAwait(false);
            }

            return await AppendInOrderAsync(draft, allowReserved, toStore, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>The events a model streams token by token: the only ones whose store write is made behind the stream.</summary>
    private static bool IsStreamedDelta(RunEventType type)
        => type is RunEventType.MessageDelta or RunEventType.ReasoningDelta;

    /// <summary>Numbers a streamed delta, queues its store write and hands it to the sinks; runs under the append gate only.</summary>
    private async ValueTask<RunEvent> AppendBehindAsync(RunEventDraft draft, bool allowReserved, CancellationToken cancellationToken)
    {
        // A full queue is the stream outrunning the store. Waiting for it to empty is what every chunk did before
        // the queue existed, and it is what keeps the memory of a run, and what a dying process can lose, bounded.
        if (QueueIsFull())
        {
            await WaitForQueueAsync(cancellationToken).ConfigureAwait(false);

            // The group that was in the way failed: the writer is off, and a queue nobody writes would only grow.
            if (IsDisabled)
            {
                return await AppendInOrderAsync(draft, allowReserved, toStore: true, cancellationToken).ConfigureAwait(false);
            }
        }

        var runEvent = BuildEvent(draft, allowReserved);

        Enqueue(runEvent);

        // The sinks see the event under the same gate and in the same order as before; they now see it possibly before
        // the store does, which the contract of IRunEventSink says. The store write is already on its way.
        await DispatchToSinksAsync(runEvent, cancellationToken).ConfigureAwait(false);

        return runEvent;
    }

    /// <summary>Says whether the store holds an event of this run under the number, or a later one.</summary>
    /// <remarks>
    /// Asked after the store refused an event, to tell a number another closer took from a store that failed. A store that
    /// cannot answer within <see cref="CompletionBudget"/> cannot say who holds the number, and the answer is no: the sinks
    /// are told, as they are for any store failure.
    /// </remarks>
    private async ValueTask<bool> NumberIsTakenAsync(long sequence)
    {
        using var budget = new CancellationTokenSource(CompletionBudget, _timeProvider);

        try
        {
            var last = await _store.GetLastEventSequenceAsync(RunId, budget.Token).ConfigureAwait(false);

            return last is { } written && written >= sequence;
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, budget.Token) || budget.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Numbers, stores and dispatches one event; runs under the append gate only.</summary>
    /// <remarks>
    /// <paramref name="toStore"/> is <see langword="false"/> only for the closing event of a run whose row was never
    /// sent: the sinks still get it, the store is not asked to append to a run it does not know.
    /// </remarks>
    private async ValueTask<RunEvent> AppendInOrderAsync(RunEventDraft draft, bool allowReserved, bool toStore, CancellationToken cancellationToken)
    {
        var runEvent = BuildEvent(draft, allowReserved);

        if (toStore && !await StoreAsync(runEvent, cancellationToken).ConfigureAwait(false))
        {
            return runEvent;
        }

        // Sink dispatch is INDEPENDENT of the store: a sink failure never
        // disables the store, and a store failure never skips the sinks —
        // observability targets do not share a single point of failure.
        await DispatchToSinksAsync(runEvent, cancellationToken).ConfigureAwait(false);

        // Under the append gate like the sinks, so a stream gets the signals in record order and two parallel tool
        // calls never write their frames at once.
        await SendLiveSignalAsync(runEvent, cancellationToken).ConfigureAwait(false);

        return runEvent;
    }

    /// <summary>Hands a live signal to the stream of the run, when a stream asked for them.</summary>
    /// <remarks>
    /// Bounded like a sink (<see cref="TraconRunRecordingOptions.SinkTimeout"/>): a stream whose client does not read
    /// must not hold every later event of the run. A failure switches the hook off for this run and the run goes on; a
    /// cancellation of the caller is the caller's.
    /// </remarks>
    private async ValueTask SendLiveSignalAsync(RunEvent runEvent, CancellationToken cancellationToken)
    {
        if (LiveSignals is not { } send ||
            runEvent.Type != RunEventType.Custom ||
            !RunLiveSignals.IsLive(runEvent.CustomType) ||
            Volatile.Read(ref _liveSignalsOff) != 0)
        {
            return;
        }

        // An append from inside the hook would wait for the gate this call holds; it fails instead, as from a sink.
        DispatchingWriter.Value = this;

        try
        {
            await AwaitBoundedAsync(send(runEvent, cancellationToken), "The live stream", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            if (Interlocked.Exchange(ref _liveSignalsOff, 1) == 0)
            {
                _logger.LogWarning(
                    ex,
                    "The live signals of run {RunId} stopped after a failure to send one; the record keeps every event. " +
                    "The run continues normally.",
                    RunId);
            }
        }
    }

    /// <summary>Writes one event to the store, unless the writer is off; a store failure turns the writer off.</summary>
    /// <returns>
    /// <see langword="false"/> only when another closer of the same run holds the number: the sinks heard that end, and the
    /// event must not reach them a second time. <see langword="true"/> otherwise, whatever the store did.
    /// </returns>
    private async ValueTask<bool> StoreAsync(RunEvent runEvent, CancellationToken cancellationToken)
    {
        if (IsDisabled)
        {
            return true;
        }

        try
        {
            await _store.AppendEventAsync(runEvent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            // Another closer of the same run wrote its closing event under this number: the sinks heard that end, and a
            // second one would tell them a run ended twice. Nothing failed, so the writer stays on.
            if (ClosesFromOutside && await NumberIsTakenAsync(runEvent.Sequence).ConfigureAwait(false))
            {
                return false;
            }

            Disable(ex, RunRecordingStages.Event);
        }

        return true;
    }

    /// <summary>Gives a draft its sequence number and timestamp; runs under the append gate only.</summary>
    private RunEvent BuildEvent(RunEventDraft draft, bool allowReserved)
        => new()
        {
            RunId = RunId,
            Sequence = Interlocked.Increment(ref _sequence) - 1,
            Type = draft.Type,
            // Whole microseconds, the finest precision every store keeps (PostgreSQL's timestamptz stops
            // there): the event handed back here and the one the store serves later must serialize alike
            // (the loop iteration frame of the native stream is this very event). A draft that carries the
            // time its event really happened keeps it: a tool call written from the ledger when the run
            // closes is stamped with the time it ran, not with the time the run was closed.
            Timestamp = AuditChainHasher.TruncateToMicroseconds(draft.Timestamp ?? _timeProvider.GetUtcNow()),
            Text = Truncate(draft.Text),
            ToolName = draft.ToolName,
            ToolCallId = draft.ToolCallId,
            CustomType = draft.CustomType,
            // 🚨 A pending human request is a DELIBERATE exception to this
            // rule. Here the payload is not an observability detail, it is
            // the function itself: the UI reads pending requests only from
            // this event, and if the payload were suppressed the user would
            // never see the question they need to answer. The same
            // rationale holds elsewhere (a script that cannot be
            // written to the audit trail does not run). The quota threshold
            // notice is the SAME exception: NoticeId is the
            // dedup key a client reads to suppress a repeated warning, not
            // an observability detail, and it exists only inside this
            // reserved-prefix event's own payload -- suppressing it would
            // leave the client an unlabeled "custom" frame it cannot act on.
            //
            // The request payload is still CUT at MaxPayloadLength like any
            // other, so its reader must not need the whole JSON: the request
            // id is read from Text, and the prompt - written last - is the only
            // field a cut can reach (WorkflowRequestDescriptor.Parse).
            //
            // An answer's run names the run it answered only here
            // (WorkflowResponseApplied), so that link is the function too. It
            // carries two ids, never the answer itself.
            //
            // The loop iteration event is the same kind of exception. Its payload is
            // counters, flags and criterion kinds (the feedback text is never in it), and
            // the frame of the native agent stream IS this event: a client draws its
            // iteration separator, and finds the iteration that holds the answer, from
            // that payload alone.
            //
            // The closing event of a waiting workflow names its requests by id and port, never their content, and is
            // marked so by the runner (RunEventDraft.PayloadHoldsIdsOnly). The same event type also closes an agent run
            // that waits, whose payload names tools: the exemption is the mark, never the type. A workflow step that
            // waits for a tool approval is marked too, for a payload of request ids alone: it is closed by that id
            // (WorkflowWaitingSteps).
            //
            // A reserved type is exempt only when it is named in
            // KeepsPayloadWithPayloadsOff. The two content notices carry
            // provider text and workflow data, which are observability
            // details, so they follow the option.
            Payload = _options.RecordToolPayloads ||
                      (draft.Type == RunEventType.RunAwaitingInput && draft.PayloadHoldsIdsOnly) ||
                      draft.Type == RunEventType.WorkflowRequest ||
                      draft.Type == RunEventType.WorkflowResponseApplied ||
                      draft.Type == RunEventType.LoopIterationCompleted ||
                      (allowReserved && draft.Type == RunEventType.Custom && KeepsPayloadWithPayloadsOff(draft.CustomType))
                ? Truncate(draft.Payload)
                : null,

            // Expected tenant stamp.
            TenantId = TenantId,
        };

    /// <summary>
    /// The reserved <c>Custom</c> types whose payload is written with
    /// <c>RecordToolPayloads</c> off: the quota threshold notice (its
    /// <c>NoticeId</c> is the dedup key a client acts on), the output
    /// truncation notice (provider, cause and limit, never the answer), the
    /// output filter notice (the provider, never the answer), the
    /// tool input decline notice (server, tool and a reason code, never a field), the client call
    /// withheld notice (the call and the tool, never the arguments), the
    /// context notice (counts of messages by source, never a message), the workflow's
    /// incomplete-step notice (a step and a reason code, never the answer) and the
    /// tool progress report (numbers only: <see cref="AppendToolProgressAsync"/> leaves
    /// the server's message out with the option off). A new reserved type is NOT exempt
    /// until it is named here. The citation event is not: its title and snippet come
    /// from a source and can carry personal data.
    /// </summary>
    private static bool KeepsPayloadWithPayloadsOff(string? customType)
        => customType is RunEventCustomTypes.QuotaThreshold
            or RunEventCustomTypes.OutputTruncated
            or RunEventCustomTypes.OutputFiltered
            or RunEventCustomTypes.ToolInputDeclined
            or RunEventCustomTypes.ClientCallWithheld
            or RunEventCustomTypes.Context
            or RunEventCustomTypes.RunInjected
            or RunEventCustomTypes.ToolProgress
            or RunEventCustomTypes.WorkflowStepIncomplete;

    /// <summary>Fans the event out to every registered, not-yet-failed sink.</summary>
    private async ValueTask DispatchToSinksAsync(RunEvent runEvent, CancellationToken cancellationToken)
    {
        // No sink registered ⇒ this is the only cost paid on the hot path.
        if (_sinks.Count == 0)
        {
            return;
        }

        // Flows into every awaited sink call below; undone when this method returns.
        DispatchingWriter.Value = this;

        for (var i = 0; i < _sinks.Count; i++)
        {
            if (Volatile.Read(ref _sinkDisabled[i]) != 0)
            {
                continue;
            }

            try
            {
                await CallSinkAsync(_sinks[i], runEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
            {
                // Disabled for THIS run only — the sink instance is shared
                // across every concurrent run, and the field lives on this
                // (per-run) writer instance.
                //
                // Counted separately from the store: a sink that drops events loses
                // the same evidence. Only the caller that claims the transition
                // counts and logs, which is what keeps it to one measurement per
                // sink per run even when several events fail into it at once.
                if (Interlocked.Exchange(ref _sinkDisabled[i], 1) != 0)
                {
                    continue;
                }

                _metrics?.RecordRunRecordingFailure(TenantId, RunRecordingStages.Sink);

                _logger.LogWarning(
                    ex,
                    "Tracon run event sink {SinkType} was disabled for run {RunId} after a failure. The run continues normally.",
                    _sinks[i].GetType().Name,
                    RunId);
            }
        }
    }

    /// <summary>Hands one event to one sink and waits for it no longer than <see cref="TraconRunRecordingOptions.SinkTimeout"/>.</summary>
    /// <remarks>
    /// The sink is called while the writer holds the append gate of the run, so a sink that never returns holds every
    /// later event of the run. A sink that is late is dropped like one that throws, and its call is left to finish on its
    /// own: the sink gets the caller's token, not one of ours, because a source of ours that is disposed while the
    /// abandoned call still reads its token is the bug of every abandoned wait. What the abandoned call ends with is
    /// looked at, so that an exception nobody awaits does not surface later as an unobserved one.
    /// </remarks>
    private ValueTask CallSinkAsync(IRunEventSink sink, RunEvent runEvent, CancellationToken cancellationToken)
    {
        var call = sink.OnEventAsync(runEvent, cancellationToken);

        // No allocation on the common path: a sink that is done when it returns costs nothing but the call.
        return call.IsCompleted ? call : AwaitBoundedAsync(call, $"The run event sink {sink.GetType().Name}", cancellationToken);
    }

    /// <summary>Waits for a call made under the append gate no longer than <see cref="TraconRunRecordingOptions.SinkTimeout"/>.</summary>
    /// <remarks>The call is left to finish on its own when it is late; see <see cref="CallSinkAsync"/>.</remarks>
    private async ValueTask AwaitBoundedAsync(ValueTask call, string callee, CancellationToken cancellationToken)
    {
        var timeout = _options.SinkTimeout;

        if (call.IsCompleted || timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            await call.ConfigureAwait(false);

            return;
        }

        var pending = call.AsTask();

        var succeeded = false;

        try
        {
            await pending.WaitAsync(timeout, _timeProvider, cancellationToken).ConfigureAwait(false);
            succeeded = true;
        }
        catch (TimeoutException timedOut) when (!pending.IsCompleted)
        {
            _ = pending.ContinueWith(
                static finished => _ = finished.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            throw new TimeoutException($"{callee} did not take an event within {timeout}.", timedOut);
        }
        finally
        {
            if (!succeeded && pending.IsCompleted)
            {
                _ = pending.Exception;
            }
        }
    }

    /// <summary>
    /// Enforces the two-way rule between <see cref="RunEventDraft.Type"/> and
    /// <see cref="RunEventDraft.CustomType"/>: required and valid when
    /// <see cref="RunEventType.Custom"/>, <see langword="null"/> otherwise.
    /// </summary>
    /// <exception cref="ArgumentException">The rule is violated.</exception>
    /// <remarks>
    /// A one-way check would let a caller write <c>CustomType</c> on a
    /// non-<see cref="RunEventType.Custom"/> event and believe it was
    /// carried — every store silently drops it, since only <see
    /// cref="RunEventType.Custom"/> gives it any meaning.
    /// </remarks>
    private static void ValidateCustomType(RunEventDraft draft, bool allowReserved)
    {
        if (draft.Type != RunEventType.Custom)
        {
            if (draft.CustomType is not null)
            {
                throw new ArgumentException(
                    "RunEventDraft.CustomType must be null unless Type is RunEventType.Custom.",
                    nameof(draft));
            }

            return;
        }

        if (!RunEventCustomTypes.IsValidType(draft.CustomType))
        {
            throw new ArgumentException(
                "RunEventDraft.CustomType is required when Type is RunEventType.Custom, and must be " +
                "1-128 characters of lowercase ASCII letters, digits, '.', '_', or '-'.",
                nameof(draft));
        }

        if (!allowReserved && RunEventCustomTypes.IsReserved(draft.CustomType))
        {
            throw new ArgumentException(
                $"RunEventDraft.CustomType cannot start with the reserved prefix " +
                $"'{RunEventCustomTypes.ReservedPrefix}'.",
                nameof(draft));
        }
    }

    private string? Truncate(string? value)
    {
        if (value is null || _options.MaxPayloadLength <= 0 || value.Length <= _options.MaxPayloadLength)
        {
            return value;
        }

        // Never between the halves of a surrogate pair. A lone high surrogate in a
        // stored event is not text; the store refuses it and the writer would give up on the
        // run's recording from that event on.
        return string.Concat(
            value.AsSpan(0, SurrogateSafeText.PrefixLength(value, _options.MaxPayloadLength)),
            TruncationMarker);
    }
}
