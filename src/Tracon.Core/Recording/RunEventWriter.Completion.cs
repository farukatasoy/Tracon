using Microsoft.Extensions.Logging;

namespace Tracon;

// Closes the run: writes its completion in order with its events, or from outside the writer.
public sealed partial class RunEventWriter
{
    /// <summary>Terminates the run.</summary>
    /// <param name="status">The final status.</param>
    /// <param name="usage">The token usage.</param>
    /// <param name="error">The error information.</param>
    /// <param name="cost">The computed cost. <see langword="null"/> if the model is unknown.</param>
    /// <param name="nonTokenCost">
    /// The non-token cost the run reported. <see langword="null"/> if it reported none.
    /// </param>
    /// <param name="modelId">
    /// The model that actually answered, overriding <c>runs.model_id</c> when
    /// a <see cref="ModelBinding.Fallbacks"/> link stood in for the primary
    /// binding. <see langword="null"/> leaves the value
    /// <see cref="StartAsync"/> already wrote unchanged — the overwhelmingly
    /// common case.
    /// </param>
    /// <param name="modelProvider">
    /// The provider of <paramref name="modelId"/>, overriding
    /// <c>runs.model_provider</c> the same way <paramref name="modelId"/>
    /// overrides <c>runs.model_id</c>. <see langword="null"/> leaves the
    /// stored value unchanged.
    /// </param>
    /// <param name="closingEventPayload">
    /// The <c>Payload</c> written on the closing event when <paramref name="status"/> is
    /// <see cref="RunStatus.AwaitingInput"/> or <see cref="RunStatus.AwaitingApproval"/>.
    /// Ignored for every other status. See <see cref="RunEventType.RunAwaitingInput"/>.
    /// </param>
    /// <param name="closingPayloadHoldsIdsOnly">
    /// Whether <paramref name="closingEventPayload"/> holds identifiers only, never content, so it is written with
    /// <c>RecordToolPayloads</c> off. The workflow runner's list of the requests it waits on says so, and so do the
    /// request ids of a workflow step that waits for a tool approval. An agent run's pending approvals otherwise name
    /// tools and what a presenter resolved from their arguments, which the option keeps out.
    /// </param>
    /// <param name="beforeClosingSinkDispatch">
    /// Runs after the closing event and the closing state of the row are in the store and before the sinks hear the end:
    /// the records that belong to the end (the inbox rows of a waiting workflow) are written here, so a sink that reads
    /// them finds them. Its failure is logged and the sinks are still told. Ignored for a writer that closes from outside.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The closing event as it was numbered, cut and stamped for the store and the sinks, so a caller that hands the end to
    /// its own reader (a stream) hands over the same event; <see langword="null"/> when a writer that closes from outside
    /// found its row refused or closed already and wrote no event. A run whose row another party closed before it began
    /// (<see cref="StartRefused"/>, or a move out of the queue that found the row closed) gets an event built for its own
    /// reader only: it is not stored and no sink is told, because the end is the other party's.
    /// </returns>
    /// <remarks>
    /// The runner's order is event, row, then sinks: a reader that reads the status before the events still finds the
    /// closing event once the row says the run ended, and a sink that reads the run back from the store finds the state it
    /// was told about. The sinks are told whatever the store did, with one exception: a run whose start got no answer from the
    /// store is closed row first, and a row the store found closed already (another party closed it and told the sinks) gets
    /// no event and no sink call.
    /// </remarks>
    internal async ValueTask<RunEvent?> CompleteAsync(
        RunStatus status,
        RunUsage? usage = null,
        RunError? error = null,
        RunCost? cost = null,
        RunNonTokenCost? nonTokenCost = null,
        string? modelId = null,
        string? modelProvider = null,
        string? closingEventPayload = null,
        bool closingPayloadHoldsIdsOnly = false,
        Func<ValueTask>? beforeClosingSinkDispatch = null,
        CancellationToken cancellationToken = default)
    {
        // 🚨 NOT gated on IsDisabled here (unlike every other method on this
        // type): IsDisabled tracks the STORE only, and AppendAsync below still
        // dispatches the closing event to every registered sink even when the
        // store already failed earlier in this run — a sink must never miss
        // the terminal event just because the store did.
        // The text of the reply goes first, whatever the token says: see FlushQueuedAsync.
        await FlushQueuedAsync().ConfigureAwait(false);

        var closingEvent = status switch
        {
            RunStatus.Completed => new RunEventDraft(RunEventType.RunCompleted),
            RunStatus.Failed => new RunEventDraft(RunEventType.RunFailed) { Text = error?.Message },

            // A run awaiting human input or approval is neither finished nor
            // failed; writing RunFailed would show a red error in the UI.
            // AwaitingApproval was previously missing from this pattern and
            // fell to the default branch below, which announced every
            // approval-required run as canceled.
            RunStatus.AwaitingInput or RunStatus.AwaitingApproval
                => new RunEventDraft(RunEventType.RunAwaitingInput)
                {
                    Payload = closingEventPayload,
                    PayloadHoldsIdsOnly = closingPayloadHoldsIdsOnly,
                },

            // A stop nobody asked for names itself (the run's deadline, the job's time limit, the host stopping); a stop
            // the caller asked for carries no error and keeps the fixed sentence.
            _ => new RunEventDraft(RunEventType.RunFailed) { Text = error?.Message ?? CanceledText },
        };

        // 🚨 A run whose row was never sent has no row to close. The closing event still goes to the sinks, which must
        // not miss the terminal event, but it does not go to the store and the closing write is not made: the store
        // would answer "no such run" to both, the writer would disable itself on that answer and count a lost record
        // that never existed, and the closing write would wait a pause before it asked a second time. A row that WAS
        // sent keeps both writes, whatever happened to the call: see _rowSent.
        var rowSent = _rowSent;

        // The row was closed by another party before this run began, and that party wrote the closing event and told the
        // sinks: a second end would reach every sink twice. The caller's own reader still gets an end.
        if (_closedElsewhere)
        {
            return BuildEvent(closingEvent, allowReserved: false);
        }

        if (ClosesFromOutside)
        {
            return await CloseFromOutsideAsync(closingEvent, status, usage, error, cost, nonTokenCost, modelId, modelProvider, cancellationToken)
                .ConfigureAwait(false);
        }

        return await CloseInOrderAsync(
                closingEvent,
                rowSent,
                () => new RunCompletion
                {
                    RunId = RunId,
                    Status = status,
                    CompletedAt = _timeProvider.GetUtcNow(),
                    EventCount = EventCount,
                    Usage = usage,
                    Error = error,
                    Cost = cost,
                    NonTokenCost = nonTokenCost,
                    ModelId = modelId,
                    ModelProvider = modelProvider,

                    // Expected tenant stamp.
                    TenantId = TenantId,
                },
                beforeClosingSinkDispatch,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Closes a run from its runner, under the append gate: the closing event goes to the store, then the closing state of
    /// the row, then <paramref name="beforeSinks"/>, and only then the sinks.
    /// </summary>
    /// <remarks>
    /// The gate is held from the number to the sinks, so an event a late writer of the same run appends after the end
    /// still reaches the sinks after it, as every other event does. The sinks are told in a <see langword="finally"/>: a
    /// store that fails or a token that is cancelled must not cost them the end.
    /// </remarks>
    private async ValueTask<RunEvent> CloseInOrderAsync(
        RunEventDraft closingEvent,
        bool rowSent,
        Func<RunCompletion> completion,
        Func<ValueTask>? beforeSinks,
        CancellationToken cancellationToken)
    {
        if (ReferenceEquals(DispatchingWriter.Value, this))
        {
            throw new InvalidOperationException(
                "An IRunEventSink cannot close the run whose event it is handling: the run's events are " +
                "written one at a time, and this close would wait for the event the sink is still handling.");
        }

        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_draining && !IsDisabled)
            {
                await WaitForQueueAsync(cancellationToken).ConfigureAwait(false);
            }

            var runEvent = BuildEvent(closingEvent, allowReserved: false);
            var announce = true;

            try
            {
                if (rowSent && !_startAnswered)
                {
                    // 🚨 The start was sent and got no answer: a stop came during the call, or the store failed. The store
                    // may have refused to open the row because another party had closed it (a cancel that came first), and
                    // that party wrote the closing event and told the sinks. The row is written first, as a close from
                    // outside writes it, and only a close that wrote the row stores its event and tells the sinks: a row
                    // closed already gets no second end. A store that fails still lets the sinks hear the end.
                    await WriteClosingAsync(completion(), cancellationToken).ConfigureAwait(false);

                    if (_closingRefused)
                    {
                        announce = false;

                        return runEvent;
                    }

                    await StoreAsync(runEvent, cancellationToken).ConfigureAwait(false);
                }
                else if (rowSent)
                {
                    // A runner's writer never closes from outside, so no other closer can hold the number.
                    await StoreAsync(runEvent, cancellationToken).ConfigureAwait(false);

                    // 🚨 NOT gated on IsDisabled either, and tried twice. Every other write gives up on the first
                    // failure, so one dropped connection costs the rest of a run's events; if the closing write went
                    // with them, the record would stay Running after the run ended while the caller got its answer,
                    // and only reconciliation (off by default, and five minutes late when on) would ever close it.
                    // The closing write is the one that must not be lost to an unrelated blip, so it asks again.
                    await WriteClosingAsync(completion(), cancellationToken).ConfigureAwait(false);
                }

                if (beforeSinks is not null)
                {
                    // What is written here runs under the append gate, and it calls seams a consumer replaces (the webhook
                    // publisher): an append from inside one would wait for this very call, so it fails instead.
                    DispatchingWriter.Value = this;

                    try
                    {
                        await beforeSinks().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (OperationCancellation.IsFailure(ex, CancellationToken.None))
                    {
                        _logger.LogWarning(
                            ex,
                            "What run {RunId} records at its end could not be written; its sinks are told the end anyway.",
                            RunId);
                    }
                }
            }
            finally
            {
                // The run is over: the sinks are owed the end even when the caller that closes it is stopping. A row another
                // party closed first owes them nothing: that party told them.
                if (announce)
                {
                    await DispatchToSinksAsync(runEvent, CancellationToken.None).ConfigureAwait(false);
                }
            }

            return runEvent;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>
    /// Closes a run from outside its runner: the row first, then the closing event, then the sinks (see
    /// <see cref="ClosesFromOutside"/>).
    /// </summary>
    /// <remarks>
    /// A row the store refused to close is left as it was and nothing is appended or announced: the failure is in
    /// <see cref="ClosingFailure"/>. Once the row is closed the event is written on <see cref="CancellationToken.None"/>: the
    /// run is over, and the sinks are still owed the end even when the caller that closed it is stopping.
    /// </remarks>
    private async ValueTask<RunEvent?> CloseFromOutsideAsync(
        RunEventDraft closingEvent,
        RunStatus status,
        RunUsage? usage,
        RunError? error,
        RunCost? cost,
        RunNonTokenCost? nonTokenCost,
        string? modelId,
        string? modelProvider,
        CancellationToken cancellationToken)
    {
        var completion = new RunCompletion
        {
            RunId = RunId,
            Status = status,
            CompletedAt = _timeProvider.GetUtcNow(),

            // The closing event is the next one, and it is counted: it is appended after the row is written.
            EventCount = EventCount + 1,
            Usage = usage,
            Error = error,
            Cost = cost,
            NonTokenCost = nonTokenCost,
            ModelId = modelId,
            ModelProvider = modelProvider,
            TenantId = TenantId,
        };

        await WriteClosingAsync(completion, cancellationToken).ConfigureAwait(false);

        // A row the store refused, or found closed already, leaves nothing behind: the party that closed it first announced
        // the end.
        if (ClosingFailure is not null || _closingRefused)
        {
            return null;
        }

        return await AppendCoreAsync(closingEvent, allowReserved: false, toStore: true, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the closing state of the run: once, and once more after a short pause when the store refused it. Whatever
    /// the store does, the caller is held for a bounded time beyond its own first try (<see cref="CompletionBudget"/>).
    /// </summary>
    /// <remarks>
    /// A store that has already failed in this run, or has just failed the closing write, may be unreachable rather than
    /// refusing: a database that drops packets answers after its connect and command timeouts, and a run that waited for
    /// two of those at its very end would hold its caller for a minute to record a state the caller does not read. The
    /// first try of a writer that is still healthy is as unbounded as every store call of the run; everything after a
    /// failure shares one budget.
    /// </remarks>
    private async ValueTask WriteClosingAsync(RunCompletion completion, CancellationToken cancellationToken)
    {
        var bounded = IsDisabled && !ClosesFromOutside;
        var budget = bounded ? new CancellationTokenSource(CompletionBudget, _timeProvider) : null;
        CancellationTokenSource? linked = null;

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var token = cancellationToken;

                if (budget is not null)
                {
                    linked ??= CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
                    token = linked.Token;
                }

                try
                {
                    // An earlier loss in this run is usually the blip that is still going on, and so is a refused first
                    // try: give the store a moment before asking.
                    if (attempt > 1 || bounded)
                    {
                        await Task.Delay(CompletionRetryPause, _timeProvider, token).ConfigureAwait(false);
                    }

                    // A row that is closed already is left as it is, and the store says so: another party closed the run
                    // first (a cancel, an expiry, the orphan sweep), or a first try that was committed but reported as failed
                    // (a timeout after the commit) closed it. Either way the row says the run ended, so the answer is not a
                    // failure: the writer stays usable and does not ask again.
                    if (!await _store.CompleteRunAsync(completion, token).ConfigureAwait(false))
                    {
                        _closingRefused = true;

                        if (_logger.IsEnabled(LogLevel.Information))
                        {
                            _logger.LogInformation(
                                "Tracon run recording found run {RunId} closed already when it wrote its end as {Status}; the row was left as it was.",
                                RunId,
                                completion.Status);
                        }

                        return;
                    }

                    if (attempt > 1 && _logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.LogInformation(
                            "Tracon run recording closed run {RunId} on its second try; the first closing write was refused.",
                            RunId);
                    }

                    return;
                }
                catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
                {
                    // A TraconException is the store's own verdict (no such run, another tenant's run): asking
                    // again gets the same answer. The budget running out is a failure like any other.
                    if (attempt == CompletionAttempts || ex is TraconException || ClosesFromOutside)
                    {
                        Volatile.Write(ref _closingFailure, ex);
                        Disable(ex, RunRecordingStages.Completion);

                        return;
                    }

                    budget ??= new CancellationTokenSource(CompletionBudget, _timeProvider);
                }
            }
        }
        finally
        {
            linked?.Dispose();
            budget?.Dispose();
        }
    }
}
