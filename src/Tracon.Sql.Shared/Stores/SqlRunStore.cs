using System.Buffers;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Tracon;

/// <summary>
/// Stores run records and the event stream in a SQL database.
/// </summary>
/// <remarks>
/// <para>
/// Events are <em>append-only</em>. <see cref="RunEventWriter"/>
/// produces the sequence number; the store only writes it.
/// </para>
/// <para>
/// The behavior contract is identical to <see cref="InMemoryRunStore"/> and is
/// protected by shared contract tests. All operations are scoped to
/// <see cref="ITenantContext.TenantId"/>.
/// </para>
/// </remarks>
internal sealed class SqlRunStore : IRunStore
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _clock;

    /// <summary>Creates a new run store.</summary>
    /// <param name="context">The store context.</param>
    /// <param name="tenantContext">The tenant context.</param>
    /// <param name="timeProvider">
    /// The application clock: the time a closed run is stamped with, and, where the database has no clock of its own
    /// (SQLite), the clock a heartbeat is marked and aged with: the store reads it in <see cref="IRunStore.TouchHeartbeatAsync"/>
    /// and in <see cref="IRunStore.ClaimOrphanedRunsAsync"/>. PostgreSQL and SQL Server mark and age a heartbeat on the
    /// database server's clock and do not use it for that. The system clock when not given.
    /// </param>
    /// <exception cref="ArgumentNullException">A dependency is <see langword="null"/>.</exception>
    public SqlRunStore(
        SqlStoreContext context,
        ITenantContext tenantContext,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenantContext);

        _context = context;
        _sql = context.Sql;
        _tenantContext = tenantContext;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The gateway to provider-specific behavior.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <summary>
    /// A tool name or call identifier a model or a provider chose, shortened to the width of the column that holds it where
    /// that column is narrow. A lookup shortens its value the same way, so a call that was written long is found by its
    /// full identifier.
    /// </summary>
    private string? ForeignName(string? value) => SqlText.Fit(value, Dialect.ForeignNameLimit);

    /// <inheritdoc />
    /// <remarks>
    /// <c>_sql.InsertRun</c> is an UPSERT (UPDATES on a conflict over
    /// <c>id</c>). For a queued run, this method is called TWICE with the SAME
    /// <see cref="RunStartInfo.RunId"/> — first with <see cref="RunStatus.Queued"/>
    /// (the HTTP layer), then when the worker actually runs the job (this time
    /// with the default <see cref="RunStatus.Running"/>). A plain INSERT would
    /// make the second call raise a primary-key conflict.
    /// </remarks>
    public async ValueTask<RunRecord> StartRunAsync(RunStartInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);

        var (record, _) = await WriteStartAsync(info, onlyIfQueued: false, cancellationToken).ConfigureAwait(false);

        return record;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The statement of <see cref="StartRunAsync"/> with the update of a row that exists carrying the check as its own
    /// predicate (<c>SqlQueriesBase.PromoteQueuedRun</c>), so a closure that lands first is not written over, and the
    /// statement returns no row.
    /// </remarks>
    public async ValueTask<bool> PromoteQueuedRunAsync(RunStartInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);

        var (_, written) = await WriteStartAsync(info, onlyIfQueued: true, cancellationToken).ConfigureAwait(false);

        return written;
    }

    private async ValueTask<(RunRecord Record, bool Written)> WriteStartAsync(
        RunStartInfo info,
        bool onlyIfQueued,
        CancellationToken cancellationToken)
    {
        var record = new RunRecord
        {
            Id = info.RunId,
            AgentName = info.AgentName,
            Kind = info.Kind,
            WorkflowName = info.WorkflowName,
            Status = info.Status,
            StartedAt = info.StartedAt,
            // The record returned to the caller carries the tenant in the form the row holds (AddTenant folds it below); a
            // start written under another letter case must not come back with that spelling.
            TenantId = AmbientTenantScope.Normalize(info.TenantId ?? _tenantContext.TenantId),
            UserId = info.UserId,
            Labels = info.Labels is { Count: > 0 } ? info.Labels : null,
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
        };

        // Only the statement that moves a run out of the queue reads `status_queued`, and the ordinary start binds nothing it does
        // not use: it is the statement every run opens with. The choice is made outside the lambdas, so neither captures it.
        Action<DbCommand> bind;

        if (onlyIfQueued)
        {
            bind = command =>
            {
                BindStart(command, record);
                DbHelpers.Add(command, "status_queued", (short)RunStatus.Queued);
            };
        }
        else
        {
            bind = command => BindStart(command, record);
        }

        // The UPSERT's OUTPUT/RETURNING clause reports what the row holds after the
        // write, not the values `record` was built from. Two things make them
        // differ. The COALESCEd columns (user_id, labels, continued_from_run_id):
        // on a second StartRunAsync of a queued run, `record` carries whatever this
        // call's own info gave it (often null), while the row itself preserved the
        // FIRST call's values. And the text and the time columns: the store writes
        // U+0000 as U+FFFD, and PostgreSQL keeps microseconds. The return value
        // must match what GetRunAsync would report immediately after.
        var stored = await _context.ExecuteUpsertAsync(
            onlyIfQueued ? _sql.PromoteQueuedRun : _sql.InsertRun,
            bind,
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadStoredStart, token),
            cancellationToken).ConfigureAwait(false);

        if (stored is not null)
        {
            record = record with
            {
                UserId = stored.UserId,
                Labels = stored.Labels,
                AgentName = stored.AgentName,
                SessionId = stored.SessionId,
                ModelId = stored.ModelId,
                ModelProvider = stored.ModelProvider,
                WorkflowName = stored.WorkflowName,
                Variant = stored.Variant,
                StartedAt = stored.StartedAt,
                ContinuedFromRunId = stored.ContinuedFromRunId,
            };
        }

        // The statement returns the row it wrote; no row means it left the row alone. The write that leaves the queue says so. An
        // ordinary start gets a row unless the id is held by a run of another tenant: a row never changes hands, and the caller
        // is told its start did not happen.
        if (stored is null && !onlyIfQueued)
        {
            throw new TraconException($"A run with id '{info.RunId}' already exists.");
        }

        return (record, stored is not null);
    }

    /// <summary>Binds the parameters of the statement that writes the start of a run.</summary>
    /// <param name="command">The command.</param>
    /// <param name="record">The run, as the call describes it.</param>
    private void BindStart(DbCommand command, RunRecord record)
    {
        DbHelpers.Add(command, "id", record.Id);
        DbHelpers.AddTenant(command, record.TenantId!);
        DbHelpers.Add(command, "agent_name", record.AgentName);
        AddNullableText(command, "session_id", record.SessionId);
        AddNullableText(command, "model_id", record.ModelId);
        AddNullableText(command, "model_provider", record.ModelProvider);
        DbHelpers.Add(command, "status", (short)record.Status);
        // The statements of the providers that read the database server's clock mark a run that is running with it.
        DbHelpers.Add(command, "status_running", (short)RunStatus.Running);

        Dialect.AddTimestamp(command, "started_at", record.StartedAt);
        DbHelpers.Add(command, "is_streaming", record.IsStreaming);
        AddNullableUuid(command, "parent_run_id", record.ParentRunId);
        AddNullableUuid(command, "root_run_id", record.RootRunId);
        DbHelpers.Add(command, "kind", (short)record.Kind);
        AddNullableText(command, "workflow_name", record.WorkflowName);
        AddNullableInt32(command, "agent_version", record.AgentVersion);
        AddNullableUuid(command, "experiment_id", record.ExperimentId);
        AddNullableText(command, "variant", record.Variant);
        AddNullableUuid(command, "replay_of_run_id", record.ReplayOfRunId);
        AddNullableUuid(command, "continued_from_run_id", record.ContinuedFromRunId);
        AddNullableText(command, "user_id", record.UserId);
        Dialect.AddJsonb(command, "labels", JsonStringMapCodec.Serialize(record.Labels));

        // The depth column is smallint; its source is the budget's MaxDepth
        // value and never comes close to the short limit in any deployment.
        DbHelpers.Add(command, "depth", (short)Math.Clamp(record.Depth, 0, short.MaxValue));
    }

    /// <summary>
    /// Maps the row the <c>StartRunAsync</c> UPSERT returns. The two attribution columns come first and the rest are
    /// appended after them, in the order the statements list them.
    /// </summary>
    private static StoredRunStart ReadStoredStart(DbDataReader reader)
        => new(
            DbHelpers.GetNullableString(reader, 0),
            JsonStringMapCodec.Deserialize(DbHelpers.GetNullableString(reader, 1)),
            reader.GetString(2),
            DbHelpers.GetNullableString(reader, 3),
            DbHelpers.GetNullableString(reader, 4),
            DbHelpers.GetNullableString(reader, 5),
            DbHelpers.GetNullableString(reader, 6),
            DbHelpers.GetNullableString(reader, 7),
            DbHelpers.GetTimestamp(reader, 8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9));

    /// <summary>The columns of a started run that the <c>StartRunAsync</c> UPSERT reports back as the row holds them.</summary>
    private sealed record StoredRunStart(
        string? UserId,
        IReadOnlyDictionary<string, string>? Labels,
        string AgentName,
        string? SessionId,
        string? ModelId,
        string? ModelProvider,
        string? WorkflowName,
        string? Variant,
        DateTimeOffset StartedAt,
        Guid? ContinuedFromRunId);

    /// <inheritdoc />
    public async ValueTask AppendEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runEvent);

        int affected;

        try
        {
            affected = await _context.ExecuteStatementAsync(
            _sql.InsertRunEvent,
            command =>
            {
                DbHelpers.Add(command, "run_id", runEvent.RunId);
                DbHelpers.Add(command, "seq", runEvent.Sequence);
                DbHelpers.Add(command, "type", (short)runEvent.Type);
                Dialect.AddText(command, "text", ProtectedValue.Write(_context, ProtectedColumn.RunEventText, runEvent.Text));
                AddNullableText(command, "tool_name", ForeignName(runEvent.ToolName));
                AddNullableText(command, "tool_call_id", ForeignName(runEvent.ToolCallId));
                Dialect.AddText(command, "payload", ProtectedValue.Write(_context, ProtectedColumn.RunEventPayload, runEvent.Payload));
                AddNullableText(command, "custom_type", runEvent.CustomType);
                Dialect.AddTimestamp(command, "created_at", runEvent.Timestamp);
                // 🚨 EXPECTED tenant, NOT the ambient tenant. RunStartInfo.TenantId can
                // deliberately override the ambient tenant (this is how workflows and
                // the job queue work), so filtering by the ambient tenant would drop
                // legitimate writes. NULL means no check.
                AddNullableText(command, "tenant_id", AmbientTenantScope.NormalizeOrNull(runEvent.TenantId));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);
        }
        catch (DbException ex) when (Dialect.IsForeignKeyViolation(ex))
        {
            throw new TraconException(
                $"Run with id '{runEvent.RunId}' was not found. " +
                "StartRunAsync must be called before adding an event.",
                ex);
        }
        catch (DbException ex) when (Dialect.IsUniqueViolation(ex))
        {
            // run_events' only unique constraint is (run_id, seq): a
            // duplicate here always means a caller reused a sequence
            // number RunEventWriter had already assigned. That is a
            // caller error, not a legitimate retry -- rejecting it (rather
            // than silently ignoring or overwriting) keeps the append-only
            // sequence gap-free and matches the in-memory store.
            throw new TraconException(
                $"Run '{runEvent.RunId}' already has an event with sequence '{runEvent.Sequence}'. " +
                "The event was not written.",
                ex);
        }

        if (affected == 0)
        {
            throw new TraconException(
                $"Run with id '{runEvent.RunId}' was not found or does not belong to the expected " +
                $"tenant ('{runEvent.TenantId}'). The event was not written.");
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// One statement for the whole group (<see cref="SqlQueriesBase.InsertRunEvents"/>), so the group is written whole or
    /// not at all, a deadlock victim is sent again as a whole (<see cref="SqlStoreContext.ExecuteStatementAsync"/>), and the
    /// group meets neither a parameter limit nor a connection per event. The events must belong to one run and carry one
    /// tenant: the run and the tenant are parameters of the statement, not columns of the array.
    /// </remarks>
    public async ValueTask AppendEventsAsync(IReadOnlyList<RunEvent> events, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);

        if (events.Count == 0)
        {
            return;
        }

        var runId = events[0].RunId;
        var tenantId = events[0].TenantId;

        for (var i = 1; i < events.Count; i++)
        {
            if (events[i].RunId != runId
                || !string.Equals(
                    AmbientTenantScope.NormalizeOrNull(events[i].TenantId),
                    AmbientTenantScope.NormalizeOrNull(tenantId),
                    StringComparison.Ordinal))
            {
                throw new ArgumentException("The events of one group must all belong to the same run and carry the same tenant.", nameof(events));
            }
        }

        var json = RunEventBatchJson.Write(_context, events);
        int affected;

        try
        {
            affected = await _context.ExecuteStatementAsync(
                _sql.InsertRunEvents,
                command =>
                {
                    DbHelpers.Add(command, "run_id", runId);
                    Dialect.AddJsonb(command, "events", json);
                    // 🚨 EXPECTED tenant, NOT the ambient tenant: see AppendEventAsync. NULL means no check.
                    AddNullableText(command, "tenant_id", AmbientTenantScope.NormalizeOrNull(tenantId));
                },
                DbHelpers.ExecuteAsync,
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbException ex) when (Dialect.IsForeignKeyViolation(ex))
        {
            throw new TraconException(
                $"Run with id '{runId}' was not found. " +
                "StartRunAsync must be called before adding an event.",
                ex);
        }
        catch (DbException ex) when (Dialect.IsUniqueViolation(ex))
        {
            // The statement is one unit: the events before the repeated sequence number were not written either.
            throw new TraconException(
                $"Run '{runId}' already has an event with one of the sequence numbers " +
                $"'{events[0].Sequence}' to '{events[^1].Sequence}', or the group repeats one. None of the events was written.",
                ex);
        }

        if (affected == 0)
        {
            throw new TraconException(
                $"Run with id '{runId}' was not found or does not belong to the expected " +
                $"tenant ('{tenantId}'). None of the events was written.");
        }
    }

    /// <inheritdoc />
    public async ValueTask CompleteRunAsync(RunCompletion completion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completion);

        var affected = await _context.ExecuteStatementAsync(
            _sql.UpdateRunCompletion,
            command =>
            {
                DbHelpers.Add(command, "id", completion.RunId);
                DbHelpers.Add(command, "status", (short)completion.Status);
                Dialect.AddTimestamp(command, "completed_at", completion.CompletedAt);
                DbHelpers.Add(command, "event_count", completion.EventCount);
                AddNullableInt64(command, "input_tokens", completion.Usage?.InputTokens);
                AddNullableInt64(command, "output_tokens", completion.Usage?.OutputTokens);
                AddNullableInt64(command, "total_tokens", completion.Usage?.TotalTokens);
                // 🚨 These are counted INSIDE the totals above (the
                // Microsoft.Extensions.AI contract) and are written beside them, never
                // added to them. A counter the provider did not report stays NULL:
                // writing zero claims a measurement that was never made.
                AddNullableInt64(command, "cached_input_tokens", completion.Usage?.CachedInputTokens);
                AddNullableInt64(command, "reasoning_tokens", completion.Usage?.ReasoningTokens);
                AddNullableInt64(command, "audio_input_tokens", completion.Usage?.AudioInputTokens);
                AddNullableInt64(command, "audio_output_tokens", completion.Usage?.AudioOutputTokens);
                AddNullableInt64(command, "cache_write_input_tokens", completion.Usage?.CacheWriteInputTokens);
                AddNullableInt64(command, "cache_write_long_input_tokens", completion.Usage?.CacheWriteLongInputTokens);
                AddNullableText(command, "error_type", completion.Error?.Type);
                AddNullableText(command, "error_message", completion.Error?.Message);
                Dialect.AddInt16(command, "error_class", completion.Error?.Class is { } errorClass ? (short)errorClass : null);
                AddNullableText(command, "error_fingerprint", completion.Error?.Fingerprint);
                AddNullableDecimal(command, "input_cost", completion.Cost?.InputCost);
                AddNullableDecimal(command, "input_price_per_mtok", completion.Cost?.InputPricePerMillionTokens);
                AddNullableDecimal(command, "output_cost", completion.Cost?.OutputCost);
                AddNullableDecimal(command, "output_price_per_mtok", completion.Cost?.OutputPricePerMillionTokens);
                AddNullableDecimal(command, "cached_input_cost", completion.Cost?.CachedInputCost);
                AddNullableDecimal(command, "cached_input_price_per_mtok", completion.Cost?.CachedInputPricePerMillionTokens);
                AddNullableDecimal(command, "cache_write_cost", completion.Cost?.CacheWriteCost);
                AddNullableDecimal(command, "cache_write_price_per_mtok", completion.Cost?.CacheWritePricePerMillionTokens);
                AddNullableDecimal(command, "cache_write_long_price_per_mtok", completion.Cost?.CacheWriteLongPricePerMillionTokens);
                AddNullableText(command, "cost_currency", SqlText.Currency(completion.Cost?.Currency));
                Dialect.AddInt16(command, "pricing_source", completion.Cost is { } cost ? (short)cost.Source : null);
                // The run's reported non-token total, a snapshot like the cost above.
                // `non_token_unsummed` is the PRESENCE marker: NULL means the run reported
                // nothing, and every other column of the group is NULL with it. A run that
                // reported items none of which carried an amount writes unsummed > 0 and a
                // NULL amount -- unknown, not free.
                AddNullableDecimal(command, "non_token_cost", completion.NonTokenCost?.Amount);
                AddNullableText(command, "non_token_currency", SqlText.Currency(completion.NonTokenCost?.Currency));
                Dialect.AddNullableBoolean(command, "non_token_estimated", completion.NonTokenCost?.IsEstimated);
                Dialect.AddInt32(command, "non_token_unsummed", completion.NonTokenCost?.UnsummedItemCount);
                // NULL leaves the column at the value StartRunAsync already wrote
                // — the SQL text COALESCEs it, this is not a conditional here.
                AddNullableText(command, "model_id", completion.ModelId);
                AddNullableText(command, "model_provider", completion.ModelProvider);
                // EXPECTED tenant. NULL means no check.
                AddNullableText(command, "tenant_id", AmbientTenantScope.NormalizeOrNull(completion.TenantId));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);

        if (affected == 0)
        {
            throw new TraconException(
                $"Run with id '{completion.RunId}' was not found" +
                (completion.TenantId is null
                    ? "."
                    : $" or does not belong to the expected tenant ('{completion.TenantId}')."));
        }
    }

    /// <inheritdoc />
    public async ValueTask UpdateRunCostAsync(
        Guid runId,
        RunCost? cost,
        string? tenantId,
        CancellationToken cancellationToken = default)
    {
        await _context.ExecuteStatementAsync(
            _sql.UpdateRunCost,
            command =>
            {
                DbHelpers.Add(command, "id", runId);
                AddNullableDecimal(command, "input_cost", cost?.InputCost);
                AddNullableDecimal(command, "input_price_per_mtok", cost?.InputPricePerMillionTokens);
                AddNullableDecimal(command, "output_cost", cost?.OutputCost);
                AddNullableDecimal(command, "output_price_per_mtok", cost?.OutputPricePerMillionTokens);
                AddNullableDecimal(command, "cached_input_cost", cost?.CachedInputCost);
                AddNullableDecimal(command, "cached_input_price_per_mtok", cost?.CachedInputPricePerMillionTokens);
                AddNullableDecimal(command, "cache_write_cost", cost?.CacheWriteCost);
                AddNullableDecimal(command, "cache_write_price_per_mtok", cost?.CacheWritePricePerMillionTokens);
                AddNullableDecimal(command, "cache_write_long_price_per_mtok", cost?.CacheWriteLongPricePerMillionTokens);
                AddNullableText(command, "cost_currency", SqlText.Currency(cost?.Currency));
                Dialect.AddInt16(command, "pricing_source", cost is { } value ? (short)value.Source : null);
                // EXPECTED tenant. The maintenance endpoint
                // (POST /api/stats/recalculate-costs) gets ids from a query already
                // FILTERED by tenant and carries the same tenant here too, so the
                // two-phase path has no race.
                AddNullableText(command, "tenant_id", AmbientTenantScope.NormalizeOrNull(tenantId));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The ids come from the CALLING process's OWN IRunCancellationRegistry ledger and are " +
        "already scoped to runs that process is actually executing; this is a maintenance signal. It reads " +
        "back only the tenant and the cancellation request of the rows it names, and each request carries " +
        "its own row's tenant.")]
    public async ValueTask<IReadOnlyList<RunCancellationRequest>> TouchHeartbeatAsync(
        IReadOnlyCollection<Guid> runIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runIds);

        // A single bulk UPDATE (WHERE id IN (array)) would require converting
        // the array parameter to JSON text on SQLite/SQL Server; this carried a
        // MISMATCH risk between uuid casing and array serialization
        // (System.Text.Json, lowercase). The number of CONCURRENTLY running
        // runs in this process is small (IRunCancellationRegistry.ActiveRunIds);
        // N single UPDATEs in a loop give the same result without that risk.
        //
        // Each UPDATE reads the row's tenant and cancellation request back
        // (RETURNING / OUTPUT), so a cancel written by another instance reaches this
        // process in the round trip that already exists. The run id is the caller's
        // own value, not read back: the SQLite uuid casing never enters.
        List<RunCancellationRequest>? requests = null;

        foreach (var runId in runIds)
        {
            var rows = await _context.ExecuteStatementAsync(
                _sql.TouchRunHeartbeat,
                command =>
                {
                    DbHelpers.Add(command, "id", runId);
                    Dialect.AddLeaseNow(command, _clock);
                    DbHelpers.Add(command, "status_running", (short)RunStatus.Running);
                    DbHelpers.Add(command, "status_queued", (short)RunStatus.Queued);
                },
                (command, token) => DbHelpers.ReadListAsync(command, static reader => (
                    TenantId: reader.GetString(0),
                    RequestedAt: DbHelpers.GetNullableTimestamp(reader, 1)), token),
                cancellationToken).ConfigureAwait(false);

            foreach (var (tenantId, requestedAt) in rows)
            {
                if (requestedAt is { } value)
                {
                    (requests ??= []).Add(new RunCancellationRequest
                    {
                        RunId = runId,
                        TenantId = tenantId,
                        RequestedAt = value,
                    });
                }
            }
        }

        return requests ?? (IReadOnlyList<RunCancellationRequest>)[];
    }

    /// <inheritdoc />
    public async ValueTask<bool> RequestCancellationAsync(
        Guid runId,
        string tenantId,
        DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.RequestRunCancellation,
            command =>
            {
                DbHelpers.Add(command, "id", runId);
                // EXPECTED tenant: the WHERE clause finds no row of another tenant.
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddTimestamp(command, "at", at);
                DbHelpers.Add(command, "status_running", (short)RunStatus.Running);
                DbHelpers.Add(command, "status_queued", (short)RunStatus.Queued);
                DbHelpers.Add(command, "status_awaiting_input", (short)RunStatus.AwaitingInput);
                DbHelpers.Add(command, "status_awaiting_approval", (short)RunStatus.AwaitingApproval);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "This is a maintenance job and scans orphaned rows across ALL tenants; filtering by the " +
        "ambient tenant would leave other tenants' rows stuck in Running forever.")]
    public async ValueTask<IReadOnlyList<RunRecord>> ClaimOrphanedRunsAsync(
        TimeSpan staleAfter,
        int max,
        CancellationToken cancellationToken = default)
    {
        LeaseTimeRange.ThrowIfInvalid(staleAfter, nameof(staleAfter));

        var now = _clock.GetUtcNow();

        var claimed = await _context.ExecuteStatementAsync(
            _sql.ClaimOrphanedRuns,
            command =>
            {
                DbHelpers.Add(command, "status_failed", (short)RunStatus.Failed);
                Dialect.AddTimestamp(command, "now", now);
                DbHelpers.Add(command, "error_class", (short)RunErrorClass.Infrastructure);
                DbHelpers.Add(command, "error_fingerprint", OrphanedFingerprint);
                DbHelpers.Add(command, "status_running", (short)RunStatus.Running);
                DbHelpers.Add(command, "status_queued", (short)RunStatus.Queued);
                // The threshold is measured back from the lease clock: the database server's on PostgreSQL and SQL Server (the
                // clock the heartbeat was stamped with), this store's steady reading of its clock on SQLite (the reading the
                // heartbeat writer stamps with).
                Dialect.AddOrphanThreshold(command, _clock, staleAfter);
                DbHelpers.Add(command, "max", Math.Max(max, 0));
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadOrphanedRun, token),
            cancellationToken).ConfigureAwait(false);

        // The RunEventWriter no longer exists in that process; we write the
        // event here. The next scan will NEVER see this run_id again (its
        // status is now Failed), so N separate INSERTs (instead of a single
        // batched write) are not a hot-path cost here -- this is a maintenance
        // job bounded by MaxRunsPerScan that runs once a minute.
        foreach (var record in claimed)
        {
            await _context.ExecuteStatementAsync(
                _sql.InsertOrphanRunEvent,
                eventCommand =>
                {
                    DbHelpers.Add(eventCommand, "run_id", record.Id);
                    DbHelpers.Add(eventCommand, "type", (short)RunEventType.RunFailed);
                    Dialect.AddText(eventCommand, "text", ProtectedValue.Write(_context, ProtectedColumn.RunEventText, record.Error?.Message));
                    Dialect.AddTimestamp(eventCommand, "created_at", now);
                },
                DbHelpers.ExecuteAsync,
                cancellationToken).ConfigureAwait(false);
        }

        return claimed;
    }

    /// <summary>
    /// The clustering fingerprint for orphaned run errors. A fixed string --
    /// NOT a SHA-256 hash; the rationale matches the constant of the same
    /// name in <see cref="InMemoryRunStore"/> (Tracon.Core's ErrorFingerprint
    /// is not reachable from this assembly).
    /// </summary>
    private const string OrphanedFingerprint = "orphaned";

    /// <inheritdoc />
    public async ValueTask<RunRecord?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectRun,
            command =>
            {
                DbHelpers.Add(command, "id", runId);
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RunRecord>> QueryRunsAsync(
        RunQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (sql, bind) = PrepareRunList(query);

        return await _context.ExecuteStatementAsync(
            sql,
            bind,
            (command, token) => DbHelpers.ReadListAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The statement and the parameters a run list sends, as <see cref="QueryRunsAsync"/> sends them.</summary>
    /// <param name="query">The query.</param>
    /// <returns>The finished statement text and the action that binds its parameters.</returns>
    /// <remarks>Separate from the call so a test can read the plan of the statement the store really sends.</remarks>
    internal (string Sql, Action<DbCommand> Bind) PrepareRunList(RunQuery query)
    {
        var statuses = DistinctStatuses(query.Statuses);
        var labels = query.Labels is { Count: > 0 } ? query.Labels : null;

        return (
            BuildSelectRuns(statuses, labels),
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                AddNullableText(command, "agent_name", query.AgentName);

                for (var index = 0; index < statuses.Length; index++)
                {
                    Dialect.AddInt16(command, "status_" + index.ToString(CultureInfo.InvariantCulture), statuses[index]);
                }

                Dialect.AddInt16(command, "kind", (short?)query.Kind);
                AddNullableText(command, "session_id", query.SessionId);
                AddNullableText(command, "error_type", query.ErrorType);
                AddNullableText(command, "user_id", query.UserId);

                for (var index = 0; labels is not null && index < labels.Count; index++)
                {
                    Dialect.AddLabelFilter(command, index, labels[index].Key, labels[index].Values);
                }

                Dialect.AddTimestamp(command, "started_after", query.StartedAfter);
                AddNullableUuid(command, "parent_run_id", query.ParentRunId);
                AddNullableUuid(command, "root_run_id", query.RootRunId);
                AddNullableUuid(command, "continued_from_run_id", query.ContinuedFromRunId);
                DbHelpers.Add(command, "only_root_runs", query.OnlyRootRuns);
                DbHelpers.Add(command, "skip", Math.Max(query.Skip, 0));
                DbHelpers.Add(command, "take", Math.Max(query.Take, 0));
            }
        );
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RunRecord>> ListLatestByLabelAsync(
        LatestRunQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (sql, bind) = PrepareLatestRuns(query);

        return await _context.ExecuteStatementAsync(
            sql,
            bind,
            (command, token) => DbHelpers.ReadListAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The statement and the parameters a latest-run query sends, as <see cref="ListLatestByLabelAsync"/> sends them.</summary>
    /// <param name="query">The query.</param>
    /// <returns>The finished statement text and the action that binds its parameters.</returns>
    internal (string Sql, Action<DbCommand> Bind) PrepareLatestRuns(LatestRunQuery query)
    {
        var statuses = DistinctStatuses(query.LatestStatuses);
        var values = query.LabelValues is { Count: > 0 } ? query.LabelValues : null;

        return (
            BuildSelectLatestRuns(statuses, values?.Count ?? 0),
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                AddNullableText(command, "agent_name", query.AgentName);
                Dialect.AddInt16(command, "kind", (short?)query.Kind);
                AddNullableText(command, "user_id", query.UserId);

                // The key that groups the runs, and the same key (with the values) that narrows them. The two read
                // different parameters on purpose: the condition may be written over an index operator, and the grouping
                // expression must stay a plain extraction.
                AddNullableText(command, "group_key", query.LabelKey);
                Dialect.AddLabelFilter(command, 0, query.LabelKey, values);

                for (var index = 0; index < statuses.Length; index++)
                {
                    Dialect.AddInt16(command, "status_" + index.ToString(CultureInfo.InvariantCulture), statuses[index]);
                }

                DbHelpers.Add(command, "only_root_runs", query.OnlyRootRuns);
                DbHelpers.Add(command, "skip", Math.Max(query.Skip, 0));
                DbHelpers.Add(command, "take", Math.Max(query.Take, 0));
            }
        );
    }

    /// <summary>The statuses of a filter as the numbers the column holds, each once; empty when the filter asks for none.</summary>
    private static short[] DistinctStatuses(IReadOnlyList<RunStatus>? statuses)
    {
        if (statuses is not { Count: > 0 })
        {
            return [];
        }

        var distinct = new List<short>(statuses.Count);

        foreach (var status in statuses)
        {
            var number = (short)status;

            if (!distinct.Contains(number))
            {
                distinct.Add(number);
            }
        }

        return [.. distinct];
    }

    /// <summary>The status condition: one <c>=</c> for a single status, <c>IN</c> over <c>@status_0</c>, <c>@status_1</c>, and so on for several.</summary>
    private static string StatusCondition(string column, int count)
    {
        if (count == 0)
        {
            return string.Empty;
        }

        if (count == 1)
        {
            return $"AND {column} = @status_0";
        }

        var names = new string[count];

        for (var index = 0; index < count; index++)
        {
            names[index] = "@status_" + index.ToString(CultureInfo.InvariantCulture);
        }

        return $"AND {column} IN ({string.Join(", ", names)})";
    }

    /// <summary>
    /// Writes the status and label conditions into the run list statement.
    /// </summary>
    /// <remarks>
    /// The two lists have no fixed size, so the statement is finished here rather than written once. The text depends only
    /// on how many statuses, filters and values there are; every key, value and status travels as a parameter. The common
    /// call with neither filter reuses one finished text.
    /// </remarks>
    private string BuildSelectRuns(short[] statuses, IReadOnlyList<RunLabelFilter>? labels)
    {
        if (statuses.Length == 0 && labels is null)
        {
            return _selectRunsWithoutFilters ??= WriteRunListFilters(string.Empty, string.Empty);
        }

        var conditions = new System.Text.StringBuilder();

        for (var index = 0; labels is not null && index < labels.Count; index++)
        {
            conditions
                .Append("AND ")
                .Append(Dialect.LabelFilterCondition("r.labels", index, labels[index].Values?.Count ?? 0))
                .Append('\n');
        }

        return WriteRunListFilters(StatusCondition("r.status", statuses.Length), conditions.ToString());
    }

    private string WriteRunListFilters(string statusCondition, string labelConditions)
        => _sql.SelectRuns
            .Replace(SqlQueriesBase.RunStatusFilterMarker, statusCondition, StringComparison.Ordinal)
            .Replace(SqlQueriesBase.RunLabelFiltersMarker, labelConditions, StringComparison.Ordinal);

    private string BuildSelectLatestRuns(short[] statuses, int valueCount)
        => _sql.SelectLatestRunsByLabel
            .Replace(SqlQueriesBase.LatestRunLabelFilterMarker, Dialect.LabelFilterCondition("r.labels", 0, valueCount), StringComparison.Ordinal)
            .Replace(SqlQueriesBase.LatestRunStatusFilterMarker, StatusCondition("latest.status", statuses.Length), StringComparison.Ordinal);

    /// <summary>The run list statement with no status and no label condition; written on first use.</summary>
    private string? _selectRunsWithoutFilters;

    /// <inheritdoc />
    public async ValueTask<RunStatistics> GetStatisticsAsync(
        RunStatisticsQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        return await _context.ExecuteStatementAsync(
            _sql.SelectRunStatistics,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                AddNullableText(command, "agent_name", query.AgentName);
                AddNullableText(command, "user_id", query.UserId);
                AddLabelFilter(command, query.LabelKey, query.LabelValue);
                Dialect.AddTimestamp(command, "started_after", query.StartedAfter);
                DbHelpers.Add(command, "max_agents", Math.Max(query.MaxAgents, 0));
                DbHelpers.Add(command, "status_running", (short)RunStatus.Running);
                DbHelpers.Add(command, "status_completed", (short)RunStatus.Completed);
                DbHelpers.Add(command, "status_failed", (short)RunStatus.Failed);
                DbHelpers.Add(command, "status_canceled", (short)RunStatus.Canceled);
                DbHelpers.Add(command, "status_awaiting", (short)RunStatus.AwaitingInput);
                DbHelpers.Add(command, "kind_eval", (short)RunKind.Eval);
                DbHelpers.Add(command, "pricing_source_unknown", (short)PricingSource.Unknown);
                DbHelpers.Add(command, "kind_binary", (short)RunScoreKind.Binary);
                DbHelpers.Add(command, "top_clusters", (long)TopErrorClusterCount);
            },
            async (command, _) =>
            {
                await using (command.ConfigureAwait(false))
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                    await using (reader.ConfigureAwait(false))
                    {
                        // First result set: the overall summary. The aggregation query
                        // always returns exactly one row.
                        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            return EmptyStatistics;
                        }

                        var total = reader.GetInt64(0);
                        var completed = reader.GetInt64(1);
                        var failed = reader.GetInt64(2);
                        var canceled = reader.GetInt64(3);
                        var running = reader.GetInt64(4);
                        var awaitingInput = reader.GetInt64(5);
                        var inputTokens = reader.GetInt64(6);
                        var outputTokens = reader.GetInt64(7);
                        var totalTokens = reader.GetInt64(8);
                        var totalCost = DbHelpers.GetNullableDecimal(reader, 9);
                        var currency = DbHelpers.GetNullableString(reader, 10);
                        var runsWithUnknownPricing = reader.GetInt64(11);
                        var scoredRuns = reader.GetInt64(12);
                        var positiveRate = reader.IsDBNull(13) ? (double?)null : reader.GetDouble(13);

                        // 🚨 14-17: appended in so the fixed positions above do
                        // not move. Counted INSIDE inputTokens/outputTokens, reported
                        // beside them.
                        var cachedInputTokens = reader.GetInt64(14);
                        var reasoningTokens = reader.GetInt64(15);
                        var audioInputTokens = reader.GetInt64(16);
                        var audioOutputTokens = reader.GetInt64(17);

                        // 18: amounts in two currencies are never added, and a breakdown
                        // carries no currency of its own, so a mixed window leaves every cost out.
                        var currencies = ToCurrencyCount(reader, 18);
                        var mixed = CurrencyTotals.IsMixed(currencies);

                        // 19-20: the cache writes, counted INSIDE inputTokens like the cache reads.
                        var cacheWriteInputTokens = reader.GetInt64(19);
                        var cacheWriteLongInputTokens = reader.GetInt64(20);

                        // Second result set: the breakdown by agent.
                        var byAgent = new List<RunAgentStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byAgent.Add(new RunAgentStatistics
                                {
                                    AgentName = reader.GetString(0),
                                    TotalRuns = reader.GetInt64(1),
                                    FailedRuns = reader.GetInt64(2),
                                    TotalTokens = reader.GetInt64(3),
                                });
                            }
                        }

                        // Third result set: the breakdown by model. Runs with a NULL
                        // model_id are excluded from the query but are still counted
                        // in the totals.
                        var byModel = new List<RunModelStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byModel.Add(new RunModelStatistics
                                {
                                    ModelId = reader.GetString(0),
                                    TotalRuns = reader.GetInt64(1),
                                    InputTokens = reader.GetInt64(2),
                                    OutputTokens = reader.GetInt64(3),
                                    TotalTokens = reader.GetInt64(4),
                                    TotalCost = mixed ? null : DbHelpers.GetNullableDecimal(reader, 5),
                                });
                            }
                        }

                        // Fourth result set: the breakdown by version. Runs with a
                        // NULL agent_version are excluded from the query but are still
                        // counted in the totals.
                        var byVersion = new List<RunVersionStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byVersion.Add(new RunVersionStatistics
                                {
                                    AgentName = reader.GetString(0),
                                    Version = reader.GetInt32(1),
                                    TotalRuns = reader.GetInt64(2),
                                    FailedRuns = reader.GetInt64(3),
                                    TotalTokens = reader.GetInt64(4),
                                });
                            }
                        }

                        // Fifth result set: the breakdown by error class.
                        var errorTotals = new List<(RunErrorClass Class, long TotalRuns)>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                errorTotals.Add(((RunErrorClass)reader.GetInt16(0), reader.GetInt64(1)));
                            }
                        }

                        // Sixth result set: the top three fingerprints per class,
                        // returned SORTED by class (the SQL text guarantees this).
                        var clustersByClass = new Dictionary<RunErrorClass, List<RunErrorCluster>>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                var errorClass = (RunErrorClass)reader.GetInt16(0);

                                if (!clustersByClass.TryGetValue(errorClass, out var clusters))
                                {
                                    clusters = [];
                                    clustersByClass[errorClass] = clusters;
                                }

                                clusters.Add(new RunErrorCluster
                                {
                                    Fingerprint = reader.GetString(1),
                                    Count = reader.GetInt64(2),
                                    SampleMessage = reader.GetString(3),
                                    SampleRunId = reader.GetGuid(4),
                                    LastSeenAt = DbHelpers.GetTimestamp(reader, 5),
                                });
                            }
                        }

                        // Seventh result set: the breakdown by user. Runs
                        // that carry no user are excluded by the query but are still
                        // counted in the totals.
                        var byUser = new List<RunUserStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byUser.Add(new RunUserStatistics
                                {
                                    UserId = reader.GetString(0),
                                    TotalRuns = reader.GetInt64(1),
                                    FailedRuns = reader.GetInt64(2),
                                    TotalTokens = reader.GetInt64(3),
                                    TotalCost = mixed ? null : DbHelpers.GetNullableDecimal(reader, 4),
                                });
                            }
                        }

                        // Eighth result set: the breakdown by label. 🚨 One row per
                        // distinct key/value pair, so these rows do NOT sum to
                        // TotalRuns -- a run carrying three labels appears three times.
                        var byLabel = new List<RunLabelStatistics>();

                        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                byLabel.Add(new RunLabelStatistics
                                {
                                    Key = reader.GetString(0),
                                    Value = reader.GetString(1),
                                    TotalRuns = reader.GetInt64(2),
                                    FailedRuns = reader.GetInt64(3),
                                    TotalTokens = reader.GetInt64(4),
                                    TotalCost = mixed ? null : DbHelpers.GetNullableDecimal(reader, 5),
                                });
                            }
                        }

                        var byErrorClass = errorTotals
                            .Select(pair => new RunErrorStatistics
                            {
                                Class = pair.Class,
                                TotalRuns = pair.TotalRuns,
                                TopClusters = clustersByClass.TryGetValue(pair.Class, out var clusters)
                                    ? clusters
                                    : [],
                            })
                            .ToList();

                        return new RunStatistics
                        {
                            TotalRuns = total,
                            CompletedRuns = completed,
                            FailedRuns = failed,
                            CanceledRuns = canceled,
                            RunningRuns = running,
                            AwaitingInputRuns = awaitingInput,
                            InputTokens = inputTokens,
                            OutputTokens = outputTokens,
                            TotalTokens = totalTokens,
                            CachedInputTokens = cachedInputTokens,
                            CacheWriteInputTokens = cacheWriteInputTokens,
                            CacheWriteLongInputTokens = cacheWriteLongInputTokens,
                            ReasoningTokens = reasoningTokens,
                            AudioInputTokens = audioInputTokens,
                            AudioOutputTokens = audioOutputTokens,
                            TotalCost = mixed ? null : totalCost,
                            Currency = mixed ? null : currency,
                            CurrencyCount = currencies,
                            RunsWithUnknownPricing = runsWithUnknownPricing,
                            ScoredRuns = scoredRuns,
                            PositiveRate = positiveRate,
                            ByAgent = byAgent,
                            ByModel = byModel,
                            ByVersion = byVersion,
                            ByUser = byUser,
                            ByLabel = byLabel,
                            ByErrorClass = byErrorClass,
                        };
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The upper limit applied when selecting the top cluster set for one error class.</summary>
    private const int TopErrorClusterCount = 3;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TimeSeriesPoint>> GetTimeSeriesAsync(
        RunTimeSeriesQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        RunTimeSeriesBucketing.Validate(query.From, query.To, query.Bucket);

        return await _context.ExecuteStatementAsync(
            _sql.SelectRunTimeSeries,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                Dialect.AddTimestamp(command, "from_ts", query.From);
                Dialect.AddTimestamp(command, "to_ts", query.To);
                DbHelpers.Add(command, "bucket_unit", query.Bucket == TimeSeriesBucket.Hour ? "hour" : "day");
                Dialect.AddInterval(command, "bucket_step", RunTimeSeriesBucketing.StepFor(query.Bucket));
                DbHelpers.Add(command, "status_failed", (short)RunStatus.Failed);
                AddNullableText(command, "agent_name", query.AgentName);
                AddNullableText(command, "model_id", query.ModelId);
                Dialect.AddInt16(command, "kind", (short?)query.Kind);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadTimeSeriesPoint, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RunEvent> ReadEventsAsync(
        Guid runId,
        long fromSequence = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // autocommit-exempt: the rows go to the caller one at a time, so sending the read again after a victim would hand over the rows it had already yielded a second time
        var command = CreateCommand(_sql.SelectRunEvents);
        DbHelpers.Add(command, "run_id", runId);
        DbHelpers.Add(command, "from_sequence", fromSequence);
        DbHelpers.AddTenant(command, _tenantContext.TenantId);

        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    yield return ReadEvent(reader);
                }
            }
        }
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The caller is the run's OWN event writer resuming a run it already holds, and it asks " +
        "only how far its own stream got. A tenant filter would answer 'no events' for a " +
        "legitimate takeover whose ambient tenant differs from the run's - the job queue and " +
        "workflows both do that - and the writer would restart at zero, causing the " +
        "very sequence collision this query exists to avoid. It reads one number, never content.")]
    public async ValueTask<long?> GetLastEventSequenceAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        var result = await _context.ExecuteStatementAsync(
            _sql.SelectLastRunEventSequence,
            command =>
            {
                DbHelpers.Add(command, "run_id", runId);
            },
            DbHelpers.ExecuteScalarAsync,
            cancellationToken).ConfigureAwait(false);

        return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async ValueTask RecordToolInvocationAsync(
        ToolInvocationRecord invocation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        int affected;

        try
        {
            affected = await _context.ExecuteStatementAsync(
            _sql.InsertToolInvocation,
            command =>
            {
                DbHelpers.Add(command, "id", invocation.Id);
                DbHelpers.Add(command, "run_id", invocation.RunId);
                DbHelpers.Add(command, "tool_name", ForeignName(invocation.ToolName)!);
                AddNullableText(command, "tool_call_id", ForeignName(invocation.ToolCallId));
                AddNullableText(command, "source", invocation.Source);
                Dialect.AddText(command, "arguments", ProtectedValue.Write(_context, ProtectedColumn.ToolArguments, invocation.Arguments));
                Dialect.AddText(command, "result", ProtectedValue.Write(_context, ProtectedColumn.ToolResult, invocation.Result));
                // Duration is stored in milliseconds in the `integer` column; a tool
                // call longer than 24 days is unrealistic and does not overflow.
                Dialect.AddInt32(command, "duration_ms", invocation.Duration is { } duration
                        ? (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue)
                        : null);
                AddNullableText(command, "error", invocation.Error);
                Dialect.AddTimestamp(command, "created_at", invocation.CreatedAt);
                // Non-token usage measurement. Most calls carry no
                // measurement and all five columns stay NULL. If the price is
                // undefined, `cost` is written as NULL, not ZERO.
                AddNullableText(command, "usage_unit", invocation.Usage?.Unit);
                Dialect.AddDecimal(command, "usage_quantity", invocation.Usage?.Quantity);
                Dialect.AddNullableBoolean(command, "usage_estimated", invocation.Usage?.IsEstimated);
                Dialect.AddDecimal(command, "cost", invocation.Usage?.Cost);
                AddNullableText(command, "cost_currency", SqlText.Currency(invocation.Usage?.Currency));
                AddNullableText(command, "usage_provider", invocation.Usage?.Provider);
                AddNullableText(command, "usage_model", invocation.Usage?.Model);
                // Authorization decision and timeout marker. Both NOT
                // NULL: a call that is neither denied nor timed out writes false,
                // not NULL — this is a settled fact about the call, not an unknown.
                Dialect.AddBoolean(command, "authorization_denied", invocation.AuthorizationDenied);
                Dialect.AddBoolean(command, "timed_out", invocation.TimedOut);
                // EXPECTED tenant. NULL means no check.
                AddNullableText(command, "tenant_id", AmbientTenantScope.NormalizeOrNull(invocation.TenantId));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);
        }
        catch (DbException ex) when (Dialect.IsForeignKeyViolation(ex))
        {
            throw new TraconException(
                $"Run with id '{invocation.RunId}' was not found. " +
                "StartRunAsync must be called before recording a tool call.",
                ex);
        }

        if (affected == 0)
        {
            throw new TraconException(
                $"Run with id '{invocation.RunId}' was not found or does not belong to the expected " +
                $"tenant ('{invocation.TenantId}'). The tool call was not written.");
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> CompleteLateToolInvocationAsync(
        LateToolCompletion completion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completion);

        // 🚨 No row is NOT an error here, unlike RecordToolInvocationAsync. The
        // call settles after its own run has been reported done, and retention
        // may legitimately have deleted the run in between. The caller logs it.
        return await _context.ExecuteStatementAsync(
            _sql.UpdateLateToolInvocation,
            command =>
            {
                DbHelpers.Add(command, "run_id", completion.RunId);
                AddNullableText(command, "tool_call_id", ForeignName(completion.ToolCallId));
                Dialect.AddText(command, "result", ProtectedValue.Write(_context, ProtectedColumn.ToolResult, completion.Result));
                // Same millisecond clamp as RecordToolInvocationAsync above.
                Dialect.AddInt32(command, "duration_ms", completion.Duration is { } duration
                        ? (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue)
                        : null);
                AddNullableText(command, "usage_unit", completion.Usage?.Unit);
                Dialect.AddDecimal(command, "usage_quantity", completion.Usage?.Quantity);
                Dialect.AddNullableBoolean(command, "usage_estimated", completion.Usage?.IsEstimated);
                Dialect.AddDecimal(command, "cost", completion.Usage?.Cost);
                AddNullableText(command, "cost_currency", SqlText.Currency(completion.Usage?.Currency));
                AddNullableText(command, "usage_provider", completion.Usage?.Provider);
                AddNullableText(command, "usage_model", completion.Usage?.Model);
                Dialect.AddTimestamp(command, "late_completed_at", completion.LateCompletedAt);
                // EXPECTED tenant. NULL means no check.
                AddNullableText(command, "tenant_id", AmbientTenantScope.NormalizeOrNull(completion.TenantId));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ToolInvocationRecord>> ListToolInvocationsAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectToolInvocations,
            command =>
            {
                DbHelpers.Add(command, "run_id", runId);
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadToolInvocation, token),
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask RecordNonTokenUsageAsync(
        NonTokenUsageRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        int affected;

        try
        {
            affected = await _context.ExecuteStatementAsync(
            _sql.InsertNonTokenUsage,
            command =>
            {
                DbHelpers.Add(command, "id", record.Id);
                DbHelpers.Add(command, "run_id", record.RunId);
                AddNullableText(command, "node_name", record.NodeName);
                DbHelpers.Add(command, "unit", record.Usage.Unit);
                Dialect.AddDecimal(command, "quantity", record.Usage.Quantity);
                Dialect.AddDecimal(command, "cost", record.Usage.Cost);
                AddNullableText(command, "currency", SqlText.Currency(record.Usage.Currency));
                Dialect.AddBoolean(command, "estimated", record.Usage.IsEstimated);
                AddNullableText(command, "provider", record.Usage.Provider);
                AddNullableText(command, "model", record.Usage.Model);
                Dialect.AddTimestamp(command, "created_at", record.CreatedAt);
                // EXPECTED tenant. NULL means no check.
                AddNullableText(command, "tenant_id", AmbientTenantScope.NormalizeOrNull(record.TenantId));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);
        }
        catch (DbException ex) when (Dialect.IsForeignKeyViolation(ex))
        {
            throw new TraconException(
                $"Run with id '{record.RunId}' was not found. " +
                "StartRunAsync must be called before recording a non-token usage item.",
                ex);
        }

        if (affected == 0)
        {
            throw new TraconException(
                $"Run with id '{record.RunId}' was not found or does not belong to the expected " +
                $"tenant ('{record.TenantId}'). The non-token usage item was not written.");
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<NonTokenUsageRecord>> ListNonTokenUsageAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectNonTokenUsage,
            command =>
            {
                DbHelpers.Add(command, "run_id", runId);
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadNonTokenUsage, token),
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ToolUsage>> GetToolUsageAsync(
        ToolUsageQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        return await _context.ExecuteStatementAsync(
            _sql.SelectToolUsage,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                Dialect.AddTimestamp(command, "started_after", query.StartedAfter);
                DbHelpers.Add(command, "max_tools", Math.Max(query.MaxTools, 0));
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadToolUsage, token),
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ExperimentVariantResult>> GetExperimentResultsAsync(
        ExperimentResultsQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        return await _context.ExecuteStatementAsync(
            _sql.SelectExperimentResults,
            command =>
            {
                DbHelpers.AddTenant(command, query.TenantId ?? _tenantContext.TenantId);
                DbHelpers.Add(command, "experiment_id", query.ExperimentId);
                DbHelpers.Add(command, "status_completed", (short)RunStatus.Completed);
                DbHelpers.Add(command, "status_failed", (short)RunStatus.Failed);
                DbHelpers.Add(command, "status_canceled", (short)RunStatus.Canceled);
                DbHelpers.Add(command, "score_kind_numeric", (short)RunScoreKind.Numeric);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadExperimentVariantResult, token),
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The neutral result for the summary query when it returns no row.</summary>
    private static RunStatistics EmptyStatistics { get; } = new()
    {
        TotalRuns = 0,
        CompletedRuns = 0,
        FailedRuns = 0,
        CanceledRuns = 0,
        RunningRuns = 0,
    };

    private DbCommand CreateCommand(string sql) => _context.CreateCommand(sql);

    private RunEvent ReadEvent(DbDataReader reader)
        => new()
        {
            RunId = reader.GetGuid(0),
            Sequence = reader.GetInt64(1),
            Type = (RunEventType)reader.GetInt16(2),
            Text = ProtectedValue.Read(_context, DbHelpers.GetNullableString(reader, 3)),
            ToolName = DbHelpers.GetNullableString(reader, 4),
            ToolCallId = DbHelpers.GetNullableString(reader, 5),
            Payload = ProtectedValue.Read(_context, DbHelpers.GetNullableString(reader, 6)),
            Timestamp = DbHelpers.GetTimestamp(reader, 7),
            CustomType = DbHelpers.GetNullableString(reader, 8),
        };

    /// <summary>
    /// Reads the RETURNING/OUTPUT columns of <c>ClaimOrphanedRuns</c>. Deliberately
    /// SEPARATE from <see cref="ReadRun"/>: that one relies on a LATERAL/OUTER
    /// APPLY join for tree totals, which orphan reclamation does not need to
    /// pay for -- a run that has never completed has neither usage nor cost
    /// to aggregate.
    /// </summary>
    private static RunRecord ReadOrphanedRun(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            TenantId = reader.GetString(1),
            AgentName = reader.GetString(2),
            SessionId = DbHelpers.GetNullableString(reader, 3),
            Status = (RunStatus)reader.GetInt16(4),
            StartedAt = DbHelpers.GetTimestamp(reader, 5),
            CompletedAt = reader.IsDBNull(6) ? null : DbHelpers.GetTimestamp(reader, 6),
            IsStreaming = reader.GetBoolean(7),
            ModelId = DbHelpers.GetNullableString(reader, 8),
            Kind = (RunKind)reader.GetInt16(9),
            WorkflowName = DbHelpers.GetNullableString(reader, 10),
            AgentVersion = reader.IsDBNull(11) ? null : reader.GetInt32(11),
            ExperimentId = reader.IsDBNull(12) ? null : reader.GetGuid(12),
            Variant = DbHelpers.GetNullableString(reader, 13),
            ReplayOfRunId = reader.IsDBNull(14) ? null : reader.GetGuid(14),
            ParentRunId = reader.IsDBNull(15) ? null : reader.GetGuid(15),
            RootRunId = reader.IsDBNull(16) ? null : reader.GetGuid(16),
            Depth = reader.GetInt16(17),
            EventCount = reader.GetInt64(18),
            Error = new RunError
            {
                Type = reader.GetString(19),
                Message = DbHelpers.GetNullableString(reader, 20) ?? string.Empty,
                Class = reader.IsDBNull(21) ? null : (RunErrorClass)reader.GetInt16(21),
                Fingerprint = DbHelpers.GetNullableString(reader, 22),
            },

            // 🚨 23: NULL on every row written
            // before the column existed, and on every run that is not a continuation.
            ContinuedFromRunId = reader.IsDBNull(23) ? null : reader.GetGuid(23),

            // 🚨 24: Reconciliation reads it to leave a
            // run the operator asked to cancel closed instead of opening a continuation.
            CancelRequestedAt = DbHelpers.GetNullableTimestamp(reader, 24),
        };

    private static RunRecord ReadRun(DbDataReader reader)
    {
        var errorType = DbHelpers.GetNullableString(reader, RunOrdinals.ErrorType);
        var ownUsage = ReadUsage(reader);
        var ownCost = ReadCost(reader);
        var ownNonTokenCost = ReadNonTokenCost(reader);

        return new RunRecord
        {
            Id = reader.GetGuid(RunOrdinals.Id),
            TenantId = reader.GetString(RunOrdinals.TenantId),
            AgentName = reader.GetString(RunOrdinals.AgentName),
            SessionId = DbHelpers.GetNullableString(reader, RunOrdinals.SessionId),
            Status = (RunStatus)reader.GetInt16(RunOrdinals.Status),
            StartedAt = DbHelpers.GetTimestamp(reader, RunOrdinals.StartedAt),
            CompletedAt = reader.IsDBNull(RunOrdinals.CompletedAt) ? null : DbHelpers.GetTimestamp(reader, RunOrdinals.CompletedAt),
            IsStreaming = reader.GetBoolean(RunOrdinals.IsStreaming),
            Usage = ownUsage,
            EventCount = reader.GetInt64(RunOrdinals.EventCount),
            ModelId = DbHelpers.GetNullableString(reader, RunOrdinals.ModelId),
            ModelProvider = DbHelpers.GetNullableString(reader, RunOrdinals.ModelProvider),
            ParentRunId = reader.IsDBNull(RunOrdinals.ParentRunId) ? null : reader.GetGuid(RunOrdinals.ParentRunId),
            RootRunId = reader.IsDBNull(RunOrdinals.RootRunId) ? null : reader.GetGuid(RunOrdinals.RootRunId),
            Depth = reader.GetInt16(RunOrdinals.Depth),
            ChildRunCount = reader.IsDBNull(RunOrdinals.ChildCount) ? 0 : reader.GetInt32(RunOrdinals.ChildCount),
            TreeUsage = ReadTreeUsage(reader, ownUsage),
            Kind = (RunKind)reader.GetInt16(RunOrdinals.Kind),
            WorkflowName = DbHelpers.GetNullableString(reader, RunOrdinals.WorkflowName),
            AgentVersion = reader.IsDBNull(RunOrdinals.AgentVersion) ? null : reader.GetInt32(RunOrdinals.AgentVersion),
            ExperimentId = reader.IsDBNull(RunOrdinals.ExperimentId) ? null : reader.GetGuid(RunOrdinals.ExperimentId),
            Variant = DbHelpers.GetNullableString(reader, RunOrdinals.Variant),
            Cost = ownCost,
            TreeCost = ReadTreeCost(reader, ownCost),

            // NULL on old rows; that means
            // the row is not a replay.
            ReplayOfRunId = reader.IsDBNull(RunOrdinals.ReplayOfRunId) ? null : reader.GetGuid(RunOrdinals.ReplayOfRunId),

            // Appended at the END. NULL on every row
            // written before the columns existed, and on every run of an
            // application that registers no IRunAttributionContext (no
            // backfill).
            UserId = DbHelpers.GetNullableString(reader, RunOrdinals.UserId),
            Labels = JsonStringMapCodec.Deserialize(DbHelpers.GetNullableString(reader, RunOrdinals.Labels)),

            // Columns ALWAYS appended at the end. On old
            // rows error_class is NULL -- it falls into the Unknown bucket
            // (RunStatistics.ByErrorClass; no backfill).
            Error = errorType is null
                ? null
                : new RunError
                {
                    Type = errorType,
                    Message = DbHelpers.GetNullableString(reader, RunOrdinals.ErrorMessage) ?? string.Empty,
                    Class = reader.IsDBNull(RunOrdinals.ErrorClass) ? null : (RunErrorClass)reader.GetInt16(RunOrdinals.ErrorClass),
                    Fingerprint = DbHelpers.GetNullableString(reader, RunOrdinals.ErrorFingerprint),
                },

            // Added at the END (after tree.cost_cached_input,
            // the last column appended). NULL on every row written
            // before the column existed, and on every run that is not a continuation.
            ContinuedFromRunId = reader.IsDBNull(RunOrdinals.ContinuedFromRunId) ? null : reader.GetGuid(RunOrdinals.ContinuedFromRunId),

            // Appended at the END. NULL on every row written before the
            // columns existed and on every run that reported nothing beyond tokens.
            NonTokenCost = ownNonTokenCost,
            TreeNonTokenCost = ReadTreeNonTokenCost(reader, ownNonTokenCost),

            // Appended at the END. NULL on every row written before the
            // column existed and on every run no operator asked to cancel from another instance.
            CancelRequestedAt = DbHelpers.GetNullableTimestamp(reader, RunOrdinals.CancelRequestedAt),
        };
    }

    /// <summary>Combines the tree's token total with the record's own usage.</summary>
    /// <remarks>
    /// The subquery only aggregates <em>descendant</em> runs; the record's own
    /// usage is added here. If neither the record nor the tree has usage, the
    /// value stays <see langword="null"/>: writing zero would make "the
    /// provider reported no tokens" indistinguishable from "no tokens were
    /// spent at all".
    /// </remarks>
    private static RunUsage? ReadTreeUsage(DbDataReader reader, RunUsage? ownUsage)
    {
        var descendantRows = reader.IsDBNull(RunOrdinals.UsageRows) ? 0 : reader.GetInt64(RunOrdinals.UsageRows);

        if (descendantRows == 0 && ownUsage is null)
        {
            return null;
        }

        return new RunUsage
        {
            InputTokens = (reader.IsDBNull(RunOrdinals.TreeInputTokens) ? 0 : reader.GetInt64(RunOrdinals.TreeInputTokens)) + (ownUsage?.InputTokens ?? 0),
            OutputTokens = (reader.IsDBNull(RunOrdinals.TreeOutputTokens) ? 0 : reader.GetInt64(RunOrdinals.TreeOutputTokens)) + (ownUsage?.OutputTokens ?? 0),
            TotalTokens = (reader.IsDBNull(RunOrdinals.TreeTotalTokens) ? 0 : reader.GetInt64(RunOrdinals.TreeTotalTokens)) + (ownUsage?.TotalTokens ?? 0),

            // 🚨 The tree cache/reasoning/audio ordinals use a NULL-PRESERVING
            // sum, unlike the three totals above: the SQL text deliberately
            // does NOT COALESCE them to zero, so "nobody in this tree reported
            // cache usage" survives as null instead of becoming an observed zero.
            CachedInputTokens = AddTreeCounter(reader, RunOrdinals.TreeCachedInputTokens, ownUsage?.CachedInputTokens),
            ReasoningTokens = AddTreeCounter(reader, RunOrdinals.TreeReasoningTokens, ownUsage?.ReasoningTokens),
            AudioInputTokens = AddTreeCounter(reader, RunOrdinals.TreeAudioInputTokens, ownUsage?.AudioInputTokens),
            AudioOutputTokens = AddTreeCounter(reader, RunOrdinals.TreeAudioOutputTokens, ownUsage?.AudioOutputTokens),
            CacheWriteInputTokens = AddTreeCounter(reader, RunOrdinals.TreeCacheWriteInputTokens, ownUsage?.CacheWriteInputTokens),
            CacheWriteLongInputTokens = AddTreeCounter(reader, RunOrdinals.TreeCacheWriteLongInputTokens, ownUsage?.CacheWriteLongInputTokens),
        };
    }

    /// <summary>Adds a descendant total to the record's own counter, staying null when NEITHER exists.</summary>
    private static long? AddTreeCounter(DbDataReader reader, int ordinal, long? own)
    {
        var descendants = reader.IsDBNull(ordinal) ? (long?)null : reader.GetInt64(ordinal);

        return descendants is null && own is null ? null : (descendants ?? 0) + (own ?? 0);
    }

    /// <remarks>
    /// The token breakdown ordinals participate in the "did the provider report
    /// anything at all" test below: a provider that reports ONLY a cache count
    /// still measured something, and returning <see langword="null"/> would
    /// throw that measurement away.
    /// </remarks>
    private static RunUsage? ReadUsage(DbDataReader reader)
    {
        if (reader.IsDBNull(RunOrdinals.InputTokens) && reader.IsDBNull(RunOrdinals.OutputTokens) && reader.IsDBNull(RunOrdinals.TotalTokens)
            && reader.IsDBNull(RunOrdinals.CachedInputTokens) && reader.IsDBNull(RunOrdinals.ReasoningTokens)
            && reader.IsDBNull(RunOrdinals.AudioInputTokens) && reader.IsDBNull(RunOrdinals.AudioOutputTokens)
            && reader.IsDBNull(RunOrdinals.CacheWriteInputTokens) && reader.IsDBNull(RunOrdinals.CacheWriteLongInputTokens))
        {
            return null;
        }

        return new RunUsage
        {
            InputTokens = reader.IsDBNull(RunOrdinals.InputTokens) ? null : reader.GetInt64(RunOrdinals.InputTokens),
            OutputTokens = reader.IsDBNull(RunOrdinals.OutputTokens) ? null : reader.GetInt64(RunOrdinals.OutputTokens),
            TotalTokens = reader.IsDBNull(RunOrdinals.TotalTokens) ? null : reader.GetInt64(RunOrdinals.TotalTokens),
            CachedInputTokens = reader.IsDBNull(RunOrdinals.CachedInputTokens) ? null : reader.GetInt64(RunOrdinals.CachedInputTokens),
            ReasoningTokens = reader.IsDBNull(RunOrdinals.ReasoningTokens) ? null : reader.GetInt64(RunOrdinals.ReasoningTokens),
            AudioInputTokens = reader.IsDBNull(RunOrdinals.AudioInputTokens) ? null : reader.GetInt64(RunOrdinals.AudioInputTokens),
            AudioOutputTokens = reader.IsDBNull(RunOrdinals.AudioOutputTokens) ? null : reader.GetInt64(RunOrdinals.AudioOutputTokens),
            CacheWriteInputTokens = reader.IsDBNull(RunOrdinals.CacheWriteInputTokens) ? null : reader.GetInt64(RunOrdinals.CacheWriteInputTokens),
            CacheWriteLongInputTokens = reader.IsDBNull(RunOrdinals.CacheWriteLongInputTokens) ? null : reader.GetInt64(RunOrdinals.CacheWriteLongInputTokens),
        };
    }

    /// <summary>
    /// Reads the record's own cost. A NULL <c>pricing_source</c> means the
    /// model was never known at all (different from
    /// <see cref="PricingSource.Unknown"/>): in that case it returns
    /// <see langword="null"/>.
    /// </summary>
    private static RunCost? ReadCost(DbDataReader reader)
    {
        if (reader.IsDBNull(RunOrdinals.PricingSource))
        {
            return null;
        }

        return new RunCost
        {
            InputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.InputCost),
            InputPricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.InputPricePerMillionTokens),
            OutputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.OutputCost),
            OutputPricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.OutputPricePerMillionTokens),

            // Appended. NULL when no cache rate was
            // configured -- which is NOT the same as PricingSource.Unknown.
            CachedInputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CachedInputCost),
            CachedInputPricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CachedInputPricePerMillionTokens),

            // Appended. NULL on every row written before the columns existed,
            // and on every run whose write was not priced (no rate, or none reported).
            CacheWriteCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CacheWriteCost),
            CacheWritePricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CacheWritePricePerMillionTokens),
            CacheWriteLongPricePerMillionTokens = DbHelpers.GetNullableDecimal(reader, RunOrdinals.CacheWriteLongPricePerMillionTokens),
            Currency = DbHelpers.GetNullableString(reader, RunOrdinals.CostCurrency),
            Source = (PricingSource)reader.GetInt16(RunOrdinals.PricingSource),
        };
    }

    /// <summary>Combines the tree's cost total with the record's own cost.</summary>
    /// <remarks>Same rationale as <see cref="ReadTreeUsage"/>.</remarks>
    private static RunTreeCost? ReadTreeCost(DbDataReader reader, RunCost? ownCost)
    {
        var pricedDescendants = reader.IsDBNull(RunOrdinals.PricingRows) ? 0 : reader.GetInt64(RunOrdinals.PricingRows);

        if (pricedDescendants == 0 && ownCost is null)
        {
            return null;
        }

        var inputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeCostInput);
        var outputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeCostOutput);

        if (ownCost?.InputCost is { } ownInput)
        {
            inputCost = (inputCost ?? 0) + ownInput;
        }

        if (ownCost?.OutputCost is { } ownOutput)
        {
            outputCost = (outputCost ?? 0) + ownOutput;
        }

        var unknownPricing = (reader.IsDBNull(RunOrdinals.UnknownPricingRows) ? 0 : reader.GetInt64(RunOrdinals.UnknownPricingRows))
            + (ownCost?.Source == PricingSource.Unknown ? 1 : 0);

        // The descendants' cache charge: a THIRD addend of the tree total, not
        // a subset of InputCost -- every run's own InputCost already excludes
        // its cached tokens.
        var cachedInputCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeCostCachedInput);

        if (ownCost?.CachedInputCost is { } ownCached)
        {
            cachedInputCost = (cachedInputCost ?? 0) + ownCached;
        }

        // The descendants' cache write: a FOURTH addend, for the same reason.
        var cacheWriteCost = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeCostCacheWrite);

        if (ownCost?.CacheWriteCost is { } ownWritten)
        {
            cacheWriteCost = (cacheWriteCost ?? 0) + ownWritten;
        }

        // The query counts the descendants' currencies the own row does not carry,
        // so the own one, when it carries an amount, adds exactly one.
        var currencies = ToCurrencyCount(reader, RunOrdinals.TreeCostCurrencies)
            + (ownCost is { Currency.Length: > 0 } && ownCost.Total() is not null ? 1 : 0);

        return CurrencyTotals.Tree(
            inputCost,
            outputCost,
            cachedInputCost,
            cacheWriteCost,
            DbHelpers.GetNullableString(reader, RunOrdinals.TreeCostCurrency) ?? ownCost?.Currency,
            currencies,
            unknownPricing);
    }

    /// <summary>Reads the run's own reported non-token total.</summary>
    /// <remarks>
    /// <c>non_token_unsummed</c> is the presence marker: NULL means the run reported
    /// nothing (every row written before the column existed included), so no object is constructed --
    /// an empty <see cref="RunNonTokenCost"/> would say "reported, and it was nothing".
    /// </remarks>
    private static RunNonTokenCost? ReadNonTokenCost(DbDataReader reader)
    {
        if (reader.IsDBNull(RunOrdinals.NonTokenUnsummed))
        {
            return null;
        }

        var amount = DbHelpers.GetNullableDecimal(reader, RunOrdinals.NonTokenCost);
        var currency = DbHelpers.GetNullableString(reader, RunOrdinals.NonTokenCurrency);

        return new RunNonTokenCost
        {
            Amount = amount,
            Currency = currency,
            CurrencyCount = amount is null ? 0 : CurrencyTotals.Of(currency),
            IsEstimated = !reader.IsDBNull(RunOrdinals.NonTokenEstimated) &&
                          DbHelpers.ToBoolean(reader.GetValue(RunOrdinals.NonTokenEstimated)),
            UnsummedItemCount = ToCount(reader, RunOrdinals.NonTokenUnsummed),
        };
    }

    /// <summary>Combines the descendants' reported non-token total with the record's own.</summary>
    /// <remarks>
    /// Same rationale as <see cref="ReadTreeCost"/>: the aggregate covers only
    /// <em>descendant</em> runs and the record's own share is added here. A tree in which
    /// nobody reported anything stays <see langword="null"/>.
    /// </remarks>
    private static RunNonTokenCost? ReadTreeNonTokenCost(DbDataReader reader, RunNonTokenCost? ownNonTokenCost)
    {
        var anyDescendantReported = !reader.IsDBNull(RunOrdinals.TreeNonTokenUnsummed);

        if (!anyDescendantReported && ownNonTokenCost is null)
        {
            return null;
        }

        var amount = DbHelpers.GetNullableDecimal(reader, RunOrdinals.TreeNonTokenCost);

        if (ownNonTokenCost?.Amount is { } ownAmount)
        {
            amount = (amount ?? 0m) + ownAmount;
        }

        var unsummed = (anyDescendantReported ? ToCount(reader, RunOrdinals.TreeNonTokenUnsummed) : 0)
            + (ownNonTokenCost?.UnsummedItemCount ?? 0);

        return CurrencyTotals.NonToken(
            amount,
            DbHelpers.GetNullableString(reader, RunOrdinals.TreeNonTokenCurrency) ?? ownNonTokenCost?.Currency,
            ToCurrencyCount(reader, RunOrdinals.TreeNonTokenCurrencies) + (ownNonTokenCost?.CurrencyCount ?? 0),
            ownNonTokenCost?.IsEstimated == true
                || (!reader.IsDBNull(RunOrdinals.TreeNonTokenEstimatedRows)
                    && ToCount(reader, RunOrdinals.TreeNonTokenEstimatedRows) > 0),
            unsummed);
    }

    /// <summary>Reads a currency count, which every dialect returns as a 64-bit integer.</summary>
    /// <remarks>
    /// <c>GetInt64</c>, not <see cref="ToCount"/>: the run list reads it for every row, and
    /// <c>GetValue</c> boxes (measured: +1.5 KB on the 50-row <c>QueryRuns</c> benchmark).
    /// </remarks>
    private static int ToCurrencyCount(DbDataReader reader, int ordinal)
        => (int)Math.Min(reader.GetInt64(ordinal), int.MaxValue);

    /// <summary>Reads an integer count whatever width the provider returned it in.</summary>
    private static int ToCount(DbDataReader reader, int ordinal)
        => (int)Math.Min(Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture), int.MaxValue);

    private static NonTokenUsageRecord ReadNonTokenUsage(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            RunId = reader.GetGuid(1),
            NodeName = DbHelpers.GetNullableString(reader, 2),
            Usage = new ToolCallUsage
            {
                Unit = reader.GetString(3),
                Quantity = reader.GetDecimal(4),
                Cost = DbHelpers.GetNullableDecimal(reader, 5),
                Currency = DbHelpers.GetNullableString(reader, 6),
                IsEstimated = DbHelpers.ToBoolean(reader.GetValue(7)),
                Provider = DbHelpers.GetNullableString(reader, 8),
                Model = DbHelpers.GetNullableString(reader, 9),
            },
            CreatedAt = DbHelpers.GetTimestamp(reader, 10),
        };

    private ToolInvocationRecord ReadToolInvocation(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            RunId = reader.GetGuid(1),
            ToolName = reader.GetString(2),
            ToolCallId = DbHelpers.GetNullableString(reader, 3),
            Source = DbHelpers.GetNullableString(reader, 4),
            Arguments = ProtectedValue.Read(_context, DbHelpers.GetNullableString(reader, 5)),
            Result = ProtectedValue.Read(_context, DbHelpers.GetNullableString(reader, 6)),
            Duration = reader.IsDBNull(7) ? null : TimeSpan.FromMilliseconds(reader.GetInt32(7)),
            Error = DbHelpers.GetNullableString(reader, 8),
            CreatedAt = DbHelpers.GetTimestamp(reader, 9),
            Usage = ReadToolCallUsage(reader),

            // Indexes 15-16. SQLite has no boolean type and
            // returns long (0/1) instead, the same reason
            // ReadToolCallUsage below reads `usage_estimated` through
            // DbHelpers.ToBoolean rather than reader.GetBoolean.
            AuthorizationDenied = DbHelpers.ToBoolean(reader.GetValue(15)),
            TimedOut = DbHelpers.ToBoolean(reader.GetValue(16)),

            // Index 17: set only for a call that outlived its timeout and then
            // settled anyway; NULL for every ordinary call.
            LateCompletedAt = reader.IsDBNull(17) ? null : DbHelpers.GetTimestamp(reader, 17),
        };

    /// <summary>
    /// Reads the non-token measurement columns (indexes 10-14, and 18-19).
    /// </summary>
    /// <remarks>
    /// If the unit is empty, the call reported no measurement at all and no
    /// object is constructed — returning an empty <see cref="ToolCallUsage"/>
    /// would mean "measured, but zero". The boolean value is read with
    /// <c>DbHelpers.ToBoolean</c>: SQLite has no boolean type and returns
    /// <c>long</c> (0/1) instead.
    /// </remarks>
    private static ToolCallUsage? ReadToolCallUsage(DbDataReader reader)
    {
        if (DbHelpers.GetNullableString(reader, 10) is not { Length: > 0 } unit)
        {
            return null;
        }

        return new ToolCallUsage
        {
            Unit = unit,
            Quantity = DbHelpers.GetNullableDecimal(reader, 11) ?? 0m,
            IsEstimated = !reader.IsDBNull(12) && DbHelpers.ToBoolean(reader.GetValue(12)),
            Cost = DbHelpers.GetNullableDecimal(reader, 13),
            Currency = DbHelpers.GetNullableString(reader, 14),

            // Indexes 18-19, appended: who did the work. NULL on every
            // measurement written before the columns existed.
            Provider = DbHelpers.GetNullableString(reader, 18),
            Model = DbHelpers.GetNullableString(reader, 19),
        };
    }

    private static ToolUsage ReadToolUsage(DbDataReader reader)
        => new()
        {
            ToolName = reader.GetString(0),
            TotalCalls = reader.GetInt64(1),
            FailedCalls = reader.GetInt64(2),
            AverageDurationMs = reader.IsDBNull(3) ? null : reader.GetDouble(3),
            LastCalledAt = reader.IsDBNull(4) ? null : DbHelpers.GetTimestamp(reader, 4),
        };

    private static TimeSeriesPoint ReadTimeSeriesPoint(DbDataReader reader)
    {
        // The series' currency count is the same on every row (CurrencyTotals).
        var currencies = ToCurrencyCount(reader, 7);

        return new TimeSeriesPoint
        {
            Bucket = DbHelpers.GetTimestamp(reader, 0),
            Runs = reader.GetInt64(1),
            FailedRuns = reader.GetInt64(2),
            InputTokens = reader.GetInt64(3),
            OutputTokens = reader.GetInt64(4),
            Cost = CurrencyTotals.IsMixed(currencies) ? null : DbHelpers.GetNullableDecimal(reader, 5),
            CurrencyCount = currencies,
            AverageDurationMs = reader.IsDBNull(6) ? null : reader.GetDouble(6),
        };
    }

    private static ExperimentVariantResult ReadExperimentVariantResult(DbDataReader reader)
    {
        // Amounts in two currencies are never added (CurrencyTotals).
        var currencies = ToCurrencyCount(reader, 13);
        var mixed = CurrencyTotals.IsMixed(currencies);

        return new ExperimentVariantResult
        {
            Variant = reader.GetString(0),
            Version = reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
            TotalRuns = reader.GetInt64(2),
            CompletedRuns = reader.GetInt64(3),
            FailedRuns = reader.GetInt64(4),
            CanceledRuns = reader.GetInt64(5),
            InputTokens = reader.GetInt64(6),
            OutputTokens = reader.GetInt64(7),
            TotalTokens = reader.GetInt64(8),
            AverageDurationMs = reader.IsDBNull(9) ? null : reader.GetDouble(9),
            TotalCost = mixed ? null : DbHelpers.GetNullableDecimal(reader, 10),
            Currency = mixed ? null : DbHelpers.GetNullableString(reader, 11),
            CurrencyCount = currencies,
            AverageScore = reader.IsDBNull(12) ? null : reader.GetDouble(12),
        };
    }

    /// <summary>
    /// Binds the label filter parameters.
    /// </summary>
    /// <remarks>
    /// A value with no key is DROPPED rather than applied: a value alone
    /// names no dimension, and every dialect's predicate is gated on the key
    /// being non-null, so leaving the value bound would look like an active
    /// filter that quietly does nothing. Same rationale as the parent/root
    /// contradiction in <see cref="RunQuery.ParentRunId"/>.
    /// </remarks>
    private void AddLabelFilter(DbCommand command, string? labelKey, string? labelValue)
    {
        var key = labelKey is { Length: > 0 } ? labelKey : null;

        Dialect.AddText(command, "label_key", key);
        Dialect.AddText(command, "label_value", key is null ? null : labelValue);
    }

    private void AddNullableText(DbCommand command, string name, string? value)
        => Dialect.AddText(command, name, value);

    private void AddNullableUuid(DbCommand command, string name, Guid? value)
        => Dialect.AddUuid(command, name, value);

    private void AddNullableInt64(DbCommand command, string name, long? value)
        => Dialect.AddInt64(command, name, value);

    private void AddNullableInt32(DbCommand command, string name, int? value)
        => Dialect.AddInt32(command, name, value);

    private void AddNullableDecimal(DbCommand command, string name, decimal? value)
        => Dialect.AddDecimal(command, name, value);
}
