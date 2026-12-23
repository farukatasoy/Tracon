using System.Data.Common;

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
internal sealed partial class SqlRunStore : IRunStore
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
            Culture = info.Culture,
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
            // The ordinary start leaves a cancelled row as it is, unless the row's job continues it: the condition is in the
            // statement's text and binds nothing.
            bind = command => BindStart(command, record);
        }

        // The UPSERT's OUTPUT/RETURNING clause reports what the row holds after the
        // write, not the values `record` was built from. Two things make them
        // differ. The COALESCEd columns (user_id, labels, continued_from_run_id, culture):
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
                Culture = stored.Culture,
            };
        }

        // The statement returns the row it wrote; no row means it left the row alone. The write that leaves the queue says so. An
        // ordinary start gets a row unless the row is the tenant's and cancelled, or the id is held by a run of another tenant.
        // The cancelled row is returned as it is, so the caller reads that its start did not happen. Nothing writes over a
        // cancelled row once it is closed for good, so the read cannot find it changed. A row never changes hands: an id another
        // tenant holds is not found by the read, and the caller is told its start did not happen.
        if (stored is null && !onlyIfQueued)
        {
            var held = await ReadRunAsync(info.RunId, record.TenantId!, cancellationToken).ConfigureAwait(false);

            if (held is { Status: RunStatus.Canceled })
            {
                return (held, false);
            }

            throw new TraconException($"A run with id '{info.RunId}' already exists.");
        }

        return (record, stored is not null);
    }

    /// <summary>Reads a run of the named tenant, whatever the ambient tenant is.</summary>
    private async ValueTask<RunRecord?> ReadRunAsync(Guid runId, string tenantId, CancellationToken cancellationToken)
        => await _context.ExecuteStatementAsync(
            _sql.SelectRun,
            command =>
            {
                DbHelpers.Add(command, "id", runId);
                DbHelpers.AddTenant(command, tenantId);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadRun, token),
            cancellationToken).ConfigureAwait(false);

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
        AddNullableText(command, "culture", record.Culture);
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
            reader.IsDBNull(9) ? null : reader.GetGuid(9),
            DbHelpers.GetNullableString(reader, 10));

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
        Guid? ContinuedFromRunId,
        string? Culture);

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
    public async ValueTask<bool> CompleteRunAsync(RunCompletion completion, CancellationToken cancellationToken = default)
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
                // A marker, not an amount: never summed into a cost total. NULL is "not known".
                Dialect.AddNullableBoolean(command, "cost_includes_other_models", completion.Cost?.IncludesOtherModels);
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

        if (affected > 0)
        {
            return true;
        }

        // No row written: either the row was closed already, or there is no such row of the expected tenant. Only a row that is
        // closed for good is left alone, and nothing opens a closed row but a start, so a row found here was closed when the
        // statement ran, or was opened again since: either way this call did not close it.
        var status = await _context.ExecuteStatementAsync(
            _sql.SelectRunStatus,
            command =>
            {
                DbHelpers.Add(command, "id", completion.RunId);
                AddNullableText(command, "tenant_id", AmbientTenantScope.NormalizeOrNull(completion.TenantId));
            },
            DbHelpers.ExecuteScalarAsync,
            cancellationToken).ConfigureAwait(false);

        if (status is not null)
        {
            return false;
        }

        throw new TraconException(
            $"Run with id '{completion.RunId}' was not found" +
            (completion.TenantId is null
                ? "."
                : $" or does not belong to the expected tenant ('{completion.TenantId}')."));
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
                // Every cost column is written, the marker too: a caller that leaves it out writes NULL.
                Dialect.AddNullableBoolean(command, "cost_includes_other_models", cost?.IncludesOtherModels);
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

    /// <summary>
    /// The clustering fingerprint for orphaned run errors. A fixed string --
    /// NOT a SHA-256 hash; the rationale matches the constant of the same
    /// name in <see cref="InMemoryRunStore"/> (Tracon.Core's ErrorFingerprint
    /// is not reachable from this assembly).
    /// </summary>
    private const string OrphanedFingerprint = "orphaned";

    /// <summary>The run list statement with no status and no label condition; written on first use.</summary>
    private string? _selectRunsWithoutFilters;

    /// <summary>The upper limit applied when selecting the top cluster set for one error class.</summary>
    private const int TopErrorClusterCount = 3;
}
