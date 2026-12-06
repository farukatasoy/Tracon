using System.Globalization;

namespace Tracon;

/// <summary>
/// The <see cref="RetentionTargets.WorkflowSessionContent"/> target: erases what a workflow's agent steps kept under the
/// workflow's session, and deletes no row.
/// </summary>
/// <remarks>
/// <para>
/// A workflow's session has no <c>sessions</c> record. Its anchor is the root workflow runs that carry its id, and the copies
/// a step kept (conversation memory, session workspace files) are found through them. A session is due when every one of those
/// runs has ended before the cutoff, no session record carries the id (the <see cref="RetentionTargets.Sessions"/> target
/// governs that one), and a run is still unmarked.
/// </para>
/// <para>
/// <c>runs.content_erased_at</c> is the mark that the copies are gone. The executor asks for batches until one comes back
/// empty, and the runs stay, so a target with no mark would find the same sessions on every round and never end. The mark is
/// written only AFTER every eraser finished: a failing eraser leaves it unwritten and the next round finds the session again.
/// Its <c>UPDATE</c> checks each run again, so a run that started after the read is not marked; it makes the session due once
/// more when it ends.
/// </para>
/// <para>
/// A run still going is read from its status, never from <c>completed_at</c>: a run waiting for input has one. A run with
/// no completion time is never treated as ended.
/// </para>
/// <para>
/// No transaction is opened: on SQLite an eraser that writes on a second connection while this store held the write lock
/// would wait for itself.
/// </para>
/// </remarks>
internal sealed partial class SqlRetentionStore
{
    /// <summary>The most session ids one marking statement binds; SQL Server takes at most 2100 parameters.</summary>
    private const int MaxSessionIdsPerMark = 500;

    private static void RefuseRowlessTarget(string target)
    {
        if (RetentionTargets.DeletesNoRows(target))
        {
            throw new NotSupportedException(
                $"The '{target}' retention target erases copies kept outside the database and deletes no row: it has no row to " +
                "archive and no row count to limit.");
        }
    }

    private async ValueTask<long> CountWorkflowSessionsAsync(string? tenantId, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var result = await _context.ExecuteStatementAsync(
            _dialect.BuildRetentionCountSql(DueWorkflowSessions(tenantId), "1 = 1"),
            command =>
            {
                _dialect.AddTimestamp(command, "cutoff", cutoff);
                AddTenant(command, tenantId);
            },
            DbHelpers.ExecuteScalarAsync,
            cancellationToken).ConfigureAwait(false);

        return result switch
        {
            null => 0L,
            long count => count,
            int count => count,
            _ => Convert.ToInt64(result, CultureInfo.InvariantCulture),
        };
    }

    private async ValueTask<int> EraseWorkflowSessionBatchAsync(
        string? tenantId,
        DateTimeOffset cutoff,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var sessions = await _context.ExecuteStatementAsync(
            _dialect.BuildRetentionSelectBatchSql(DueWorkflowSessions(tenantId), "tenant_id, session_id", "1 = 1"),
            select =>
            {
                _dialect.AddTimestamp(select, "cutoff", cutoff);
                AddTenant(select, tenantId);
                DbHelpers.Add(select, "batchSize", Math.Max(1, batchSize));
            },
            (select, token) => DbHelpers.ReadListAsync(select, static reader => (Tenant: ReadTenant(reader), Id: reader.GetString(1)), token),
            cancellationToken)
            .ConfigureAwait(false);

        // 🚨 A session id is unique inside one tenant only: copies are erased, and runs marked, tenant by tenant, each with the
        // tenant in the filter.
        foreach (var group in sessions.GroupBy(static session => session.Tenant, StringComparer.Ordinal))
        {
            var ids = group.Select(static session => session.Id).Distinct(StringComparer.Ordinal).ToList();

            foreach (var eraser in _contentErasers)
            {
                await eraser.EraseAsync(group.Key, ids, cancellationToken).ConfigureAwait(false);
            }

            await MarkWorkflowSessionsErasedAsync(group.Key, ids, cutoff, cancellationToken).ConfigureAwait(false);
        }

        return sessions.Count;
    }

    private async ValueTask MarkWorkflowSessionsErasedAsync(
        string tenantId,
        List<string> sessionIds,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        var erasedAt = _timeProvider.GetUtcNow();

        for (var offset = 0; offset < sessionIds.Count; offset += MaxSessionIdsPerMark)
        {
            var chunk = sessionIds.GetRange(offset, Math.Min(MaxSessionIdsPerMark, sessionIds.Count - offset));
            var names = string.Join(", ", Enumerable.Range(0, chunk.Count).Select(static index => $"@session_{index}"));

            await _context.ExecuteStatementAsync(
                $"""
                UPDATE {_dialect.QualifyTable("runs")}
                   SET content_erased_at = @erased_at
                 WHERE {_dialect.TenantPredicate("tenant_id")}
                   AND session_id IN ({names})
                   AND kind = {(int)RunKind.Workflow}
                   AND parent_run_id IS NULL
                   AND content_erased_at IS NULL
                   AND status NOT IN ({LiveRunStatuses})
                   AND completed_at < @cutoff;
                """,
                command =>
                {
                    DbHelpers.AddTenant(command, tenantId);
                    _dialect.AddTimestamp(command, "erased_at", erasedAt);
                    _dialect.AddTimestamp(command, "cutoff", cutoff);

                    for (var index = 0; index < chunk.Count; index++)
                    {
                        DbHelpers.Add(command, $"session_{index}", chunk[index]);
                    }
                },
                DbHelpers.ExecuteAsync,
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The statuses of a run that is still going, as the SQL list of their values.</summary>
    private static readonly string LiveRunStatuses = string.Join(
        ", ",
        new[] { RunStatus.Running, RunStatus.Queued, RunStatus.AwaitingInput, RunStatus.AwaitingApproval }
            .Select(static status => ((int)status).ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// The due workflow sessions as a derived table of <c>(tenant_id, session_id)</c>, one row per session.
    /// </summary>
    /// <param name="tenantId">The tenant, or <see langword="null"/> for every tenant.</param>
    /// <returns>The derived table, aliased; binds <c>@cutoff</c> and, for a tenant, <c>@tenant_id</c>.</returns>
    private string DueWorkflowSessions(string? tenantId)
    {
        var runs = _dialect.QualifyTable("runs");
        var sessions = _dialect.QualifyTable("sessions");
        var workflow = (int)RunKind.Workflow;
        var tenant = tenantId is null ? string.Empty : $"AND {_dialect.TenantPredicate("r.tenant_id")} ";

        return "(SELECT DISTINCT r.tenant_id, r.session_id " +
               $"FROM {runs} r " +
               $"WHERE r.kind = {workflow} AND r.parent_run_id IS NULL AND r.session_id IS NOT NULL " +
               "AND r.content_erased_at IS NULL " +
               tenant +
               $"AND r.status NOT IN ({LiveRunStatuses}) AND r.completed_at < @cutoff " +
               $"AND NOT EXISTS (SELECT 1 FROM {runs} o " +
               "WHERE o.tenant_id = r.tenant_id AND o.session_id = r.session_id " +
               $"AND o.kind = {workflow} AND o.parent_run_id IS NULL " +
               $"AND (o.status IN ({LiveRunStatuses}) OR o.completed_at IS NULL OR o.completed_at >= @cutoff)) " +
               $"AND NOT EXISTS (SELECT 1 FROM {sessions} s " +
               "WHERE s.tenant_id = r.tenant_id AND s.id = r.session_id)) due_sessions";
    }
}
