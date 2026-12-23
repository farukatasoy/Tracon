namespace Tracon;

/// <summary>
/// Run lifecycle: start, completion, cost updates, heartbeat, orphan claim
/// and the <see cref="InMemoryRunStore.MaxRuns"/> trim.
/// </summary>
internal sealed partial class InMemoryRunStore
{
    /// <inheritdoc />
    public ValueTask<RunRecord> StartRunAsync(RunStartInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        cancellationToken.ThrowIfCancellationRequested();

        return new ValueTask<RunRecord>(StartRun(info, onlyIfQueued: false, out _));
    }

    /// <inheritdoc />
    public ValueTask<bool> PromoteQueuedRunAsync(RunStartInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        cancellationToken.ThrowIfCancellationRequested();

        StartRun(info, onlyIfQueued: true, out var written);

        return new ValueTask<bool>(written);
    }

    /// <summary>The upsert of <see cref="StartRunAsync"/>; with <paramref name="onlyIfQueued"/> a row that is not queued is left as it is.</summary>
    private RunRecord StartRun(RunStartInfo info, bool onlyIfQueued, out bool written)
    {
        var record = new RunRecord
        {
            Id = info.RunId,
            AgentName = info.AgentName,
            Kind = info.Kind,
            WorkflowName = info.WorkflowName,
            Status = info.Status,
            StartedAt = info.StartedAt,
            TenantId = AmbientTenantScope.NormalizeOrNull(info.TenantId) ?? _tenantContext.TenantId,
            // 🚨 Set BELOW, after the upsert check: on the second StartRunAsync
            // of a queued run the caller (a background worker) usually does not
            // know the user, and overwriting would erase what the first write
            // got right. The SQL providers COALESCE for the same reason.
            UserId = info.UserId,
            Labels = info.Labels,
            SessionId = info.SessionId,
            ModelId = info.ModelId,
            ModelProvider = info.ModelProvider,
            IsStreaming = info.IsStreaming,
            ParentRunId = info.ParentRunId,
            RootRunId = info.RootRunId,
            Depth = info.Depth,
            AgentVersion = info.AgentVersion,
            ExperimentId = info.ExperimentId,
            Variant = info.Variant,
            ReplayOfRunId = info.ReplayOfRunId,
            ContinuedFromRunId = info.ContinuedFromRunId,
            Culture = info.Culture,
        };

        // For a queued run, this method is called TWICE with the
        // SAME identity (first Queued, then again when the worker moves it to
        // Running). This is an UPSERT: if the row already exists, do NOT
        // RESET the event/tool-invocation logs (even if no event has been
        // written yet), and do not enqueue it a SECOND time.
        // One step: the merge reads the record that is there and the write replaces exactly that record. Two writers
        // that read the same record and each wrote back a copy missing what the other knew lost the attribution of one of
        // them (and a completion that landed in between).
        var isNew = false;
        var requested = record;
        var applied = true;
        var otherTenant = false;

        record = _runs.AddOrUpdate(
            requested.Id,
            _ =>
            {
                isNew = true;
                applied = true;

                return requested;
            },
            (_, previous) =>
            {
                isNew = false;

                // A row never changes hands: an id another tenant's run holds is not this tenant's to write. The row is left as
                // it is, and the call says so below.
                otherTenant = !string.Equals(previous.TenantId, requested.TenantId, StringComparison.Ordinal);

                if (otherTenant)
                {
                    applied = false;

                    return previous;
                }

                // The delegate runs again when another writer got in first, so it sets the flag on every pass. A row that
                // left the queue is returned as it is: the one step that reads the status is the one that writes. A cancelled
                // row is returned as it is to an ordinary start too: a cancel that lands just before the start is not written
                // over (unless the row's job continues it).
                applied = onlyIfQueued ? previous.Status == RunStatus.Queued : !ClosedRunRow.RefusesStart(previous);

                if (!applied)
                {
                    return previous;
                }

                return requested with
                {
                    UserId = requested.UserId ?? previous.UserId,
                    Labels = requested.Labels ?? previous.Labels,

                    // The party that opens a continuation writes the row
                    // first, with the link; the engine that runs it writes it again
                    // without one. The SQL providers COALESCE for the same reason.
                    ContinuedFromRunId = requested.ContinuedFromRunId ?? previous.ContinuedFromRunId,

                    // A queued row holds the culture it was asked for; a second write without one keeps it.
                    Culture = requested.Culture ?? previous.Culture,

                    // A cancellation request written while the run was Queued survives the
                    // worker's second write. The SQL providers never touch the column on conflict.
                    CancelRequestedAt = previous.CancelRequestedAt,
                };
            });

        if (otherTenant)
        {
            // The write that leaves the queue writes nothing, as it does for a row that is not queued; an ordinary start has no
            // row to answer with, and says so.
            written = false;

            return onlyIfQueued ? record : throw new TraconException($"A run with id '{requested.Id}' already exists.");
        }

        if (isNew)
        {
            _events[record.Id] = [];
            _toolInvocations[record.Id] = [];
            _nonTokenUsage[record.Id] = [];
            _insertionOrder.Enqueue(record.Id);
        }

        TrimIfNeeded();

        written = applied;

        return record;
    }

    /// <inheritdoc />
    public ValueTask<bool> CompleteRunAsync(RunCompletion completion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completion);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_runs.ContainsKey(completion.RunId))
        {
            throw new TraconException($"No run with id '{completion.RunId}' was found.");
        }

        // EXPECTED tenant check.
        EnsureExpectedTenant(completion.RunId, completion.TenantId, "The run was not completed.");

        // One step: a cost update, a cancellation request or a heartbeat that lands between the read and the
        // write must not be undone by a copy of the record that predates it. A row that is closed is left as it is in the same
        // step, so of two closers exactly one writes.
        var closed = _runs.TryReplace(completion.RunId, existing => ClosedRunRow.IsClosedForGood(existing) ? null : existing with
        {
            Status = completion.Status,
            CompletedAt = completion.CompletedAt,
            EventCount = completion.EventCount,
            Usage = completion.Usage,
            Error = completion.Error,
            Cost = completion.Cost,
            // The count is the store's to say, as a SQL store reads it from the row: a
            // caller's snapshot that left it out still reads back as one currency.
            NonTokenCost = completion.NonTokenCost is { } nonToken
                ? nonToken with { CurrencyCount = nonToken.Amount is null ? 0 : CurrencyTotals.Of(nonToken.Currency) }
                : null,
            ModelId = completion.ModelId ?? existing.ModelId,
            ModelProvider = completion.ModelProvider ?? existing.ModelProvider,
        });

        return new ValueTask<bool>(closed);
    }

    /// <inheritdoc />
    public ValueTask UpdateRunCostAsync(
        Guid runId,
        RunCost? cost,
        string? tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        tenantId = AmbientTenantScope.NormalizeOrNull(tenantId);

        // If the run was dropped (MaxRuns), the call is silently discarded:
        // this is a maintenance cost and must not interrupt the run.
        // If the EXPECTED tenant does not match, the write is SILENTLY
        // skipped — on the SQL side too, the WHERE condition updates zero
        // rows and no error is thrown.
        _runs.TryReplace(
            runId,
            existing => tenantId is not null
                && !string.Equals(existing.TenantId, tenantId, StringComparison.Ordinal)
                    ? null
                    : existing with { Cost = cost });

        return default;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RunCancellationRequest>> TouchHeartbeatAsync(
        IReadOnlyCollection<Guid> runIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        cancellationToken.ThrowIfCancellationRequested();

        List<RunCancellationRequest>? requests = null;

        foreach (var runId in runIds)
        {
            // Meaningful only for Running and Queued rows (a Queued row is a run waiting
            // in-process for a workflow slot); an identity that does not
            // exist or is in another status is silently skipped (a maintenance signal).
            if (_runs.TryGetValue(runId, out var run) && run.Status is RunStatus.Running or RunStatus.Queued)
            {
                // A heartbeat is a sign of life, so it is stamped on the reading a step of the wall clock does not move,
                // as a lease is (SteadyClock): a wall clock stepped forward must not make a run that is beating look dead.
                _heartbeats[runId] = SteadyClock.For(_clock).Now;

                if (run.CancelRequestedAt is { } requestedAt)
                {
                    (requests ??= []).Add(new RunCancellationRequest
                    {
                        RunId = runId,
                        TenantId = run.TenantId ?? string.Empty,
                        RequestedAt = requestedAt,
                    });
                }
            }
        }

        return new ValueTask<IReadOnlyList<RunCancellationRequest>>(requests ?? (IReadOnlyList<RunCancellationRequest>)[]);
    }

    /// <inheritdoc />
    public ValueTask<bool> RequestCancellationAsync(
        Guid runId,
        string tenantId,
        DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        tenantId = AmbientTenantScope.Normalize(tenantId);

        // A compare-and-swap loop: a concurrent completion or a concurrent request must
        // not be overwritten by a stale copy of the record.
        while (_runs.TryGetValue(runId, out var existing))
        {
            // A cancelled row its job continues takes the request too: the request is what closes it for good.
            if ((existing.Status is not (RunStatus.Running or RunStatus.Queued or RunStatus.AwaitingInput or RunStatus.AwaitingApproval)
                    && !ClosedRunRow.IsLeftToItsJob(existing))
                || !string.Equals(existing.TenantId, tenantId, StringComparison.Ordinal))
            {
                return new ValueTask<bool>(false);
            }

            if (existing.CancelRequestedAt is not null)
            {
                return new ValueTask<bool>(true);
            }

            if (_runs.TryUpdate(runId, existing with { CancelRequestedAt = at }, existing))
            {
                return new ValueTask<bool>(true);
            }
        }

        return new ValueTask<bool>(false);
    }

    /// <summary>
    /// The clustering fingerprint for orphaned-run errors. See the rationale
    /// at the usage site.
    /// </summary>
    private const string OrphanedFingerprint = "orphaned";

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RunRecord>> ClaimOrphanedRunsAsync(
        TimeSpan staleAfter,
        int max,
        CancellationToken cancellationToken = default)
    {
        LeaseTimeRange.ThrowIfInvalid(staleAfter, nameof(staleAfter));
        cancellationToken.ThrowIfCancellationRequested();

        // The heartbeat is stamped on this store's steady reading of its clock (TouchHeartbeatAsync reads it), so a
        // heartbeat is aged on the same reading. A run that never beat is aged by its start time, a wall-clock time its own
        // record holds, so that one is compared with the wall clock: the two never meet on one line.
        var now = _clock.GetUtcNow();
        var beatBefore = SteadyClock.For(_clock).Now - staleAfter;
        var startedBefore = now - staleAfter;

        // A Running row that never sent a heartbeat falls back to its start time. A Queued row is the
        // job queue's unless it sent one: then it is a run waiting in a process for a workflow slot
        // And that process is gone.
        var candidates = _runs.Values
            .Where(record => record.Status == RunStatus.Running
                || (record.Status == RunStatus.Queued && _heartbeats.ContainsKey(record.Id)))
            .Select(record => (
                Record: record,
                LastSeen: _heartbeats.TryGetValue(record.Id, out var hb) ? hb : record.StartedAt,
                Beat: _heartbeats.ContainsKey(record.Id)))
            .Where(candidate => candidate.LastSeen < (candidate.Beat ? beatBefore : startedBefore))
            .OrderBy(static candidate => candidate.LastSeen)
            .Take(Math.Max(max, 0))
            .ToList();

        var claimed = new List<RunRecord>(candidates.Count);

        foreach (var (record, lastSeen, _) in candidates)
        {
            var message = $"The process running the run is not responding; last heartbeat: {lastSeen:O}.";
            var error = new RunError
            {
                Type = TraconErrorTypes.Orphaned,
                Message = message,
                Class = RunErrorClass.Infrastructure,

                // A fixed string -- NOT a SHA-256 hash. Every orphaned run is
                // the SAME failure (the process is not responding); there is
                // no need for ErrorFingerprint.Compute to normalize the
                // variable timestamp in the message text, and the SQL stores
                // (a separate assembly, which cannot reach ErrorFingerprint)
                // use this constant verbatim -- behavioral equality between
                // the two implementations is achieved SIMPLY this way.
                Fingerprint = OrphanedFingerprint,
            };

            var updated = record with
            {
                Status = RunStatus.Failed,
                CompletedAt = now,
                Error = error,
                EventCount = record.EventCount + 1,
            };

            // Another path may have modified the record at the same time (for
            // example, the run completed normally right at this moment);
            // even though such a race is very unlikely, TryUpdate provides
            // atomic protection -- if missed, the row is retried on the next pass.
            if (!_runs.TryUpdate(record.Id, updated, record))
            {
                continue;
            }

            _heartbeats.TryRemove(record.Id, out _);

            if (_events.TryGetValue(record.Id, out var log))
            {
                lock (log)
                {
                    log.Add(new RunEvent
                    {
                        RunId = record.Id,
                        Sequence = log.Count,
                        Type = RunEventType.RunFailed,
                        Timestamp = now,
                        Text = message,
                    });
                }
            }

            claimed.Add(updated);
        }

        return new ValueTask<IReadOnlyList<RunRecord>>(claimed);
    }

    private void TrimIfNeeded()
    {
        while (_runs.Count > MaxRuns && _insertionOrder.TryDequeue(out var oldest))
        {
            _runs.TryRemove(oldest, out _);
            _events.TryRemove(oldest, out _);
            _toolInvocations.TryRemove(oldest, out _);
            _nonTokenUsage.TryRemove(oldest, out _);
            _heartbeats.TryRemove(oldest, out _);
        }
    }
}
