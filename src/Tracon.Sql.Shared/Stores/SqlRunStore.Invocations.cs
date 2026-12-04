using System.Data.Common;

namespace Tracon;

// Tool invocation and non-token usage records of a run.
internal sealed partial class SqlRunStore
{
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
}
