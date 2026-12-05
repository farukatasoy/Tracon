namespace Tracon;

// Cancellation requests across runs and the claim of orphaned runs.
internal sealed partial class SqlRunStore
{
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

                // A cancelled row its job continues takes the request too.
                BindLeftToItsJob(command);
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
}
