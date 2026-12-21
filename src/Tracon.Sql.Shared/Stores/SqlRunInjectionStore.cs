using System.Data.Common;
using System.Text;

namespace Tracon;

/// <summary>Stores injected run messages in the SQL database.</summary>
/// <remarks>
/// The behavior contract matches <c>InMemoryRunInjectionStore</c> and is
/// guarded by the shared contract tests.
/// </remarks>
internal sealed class SqlRunInjectionStore : IRunInjectionStore
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;

    /// <summary>Creates a new SQL run-injection store.</summary>
    /// <param name="context">The store context.</param>
    public SqlRunInjectionStore(SqlStoreContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _sql = context.Sql;
    }

    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public async ValueTask<bool> EnqueueAsync(RunInjection injection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(injection);

        if (string.IsNullOrWhiteSpace(injection.TenantId))
        {
            throw new ArgumentException("The tenant id must not be empty.", nameof(injection));
        }

        if (injection.Id == Guid.Empty)
        {
            throw new ArgumentException("The injection id must not be empty.", nameof(injection));
        }

        if (injection.RunId == Guid.Empty)
        {
            throw new ArgumentException("The run id must not be empty.", nameof(injection));
        }

        if (injection.DeliveredAt is not null)
        {
            throw new ArgumentException("A newly enqueued injection must not already have DeliveredAt set.", nameof(injection));
        }

        var tenantId = AmbientTenantScope.Normalize(injection.TenantId);
        var protectedText = ProtectedValue.Write(_context, ProtectedColumn.RunInjectionText, SqlText.WithoutNul(injection.Text)!)!;

        var affected = await _context.ExecuteStatementAsync(
            _sql.InsertRunInjection,
            command =>
            {
                Dialect.AddUuid(command, "id", injection.Id);
                Dialect.AddUuid(command, "run_id", injection.RunId);
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "text", protectedText);
                DbHelpers.Add(command, "user_id", injection.UserId is null ? DBNull.Value : SqlText.WithoutNul(injection.UserId)!);
                Dialect.AddTimestamp(command, "created_at", injection.CreatedAt);
                DbHelpers.Add(command, "max_pending", RunInjection.MaxPendingPerRun);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);

        return affected > 0;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RunInjection>> ClaimPendingAsync(
        string tenantId,
        IReadOnlyList<Guid> runIds,
        DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(runIds);

        var unique = new List<Guid>(runIds.Count);
        var seen = new HashSet<Guid>();

        foreach (var runId in runIds)
        {
            if (runId != Guid.Empty && seen.Add(runId))
            {
                unique.Add(runId);
            }
        }

        if (unique.Count == 0)
        {
            return [];
        }

        tenantId = AmbientTenantScope.Normalize(tenantId);
        var sql = BuildClaimSql(unique.Count);

        var claimed = await _context.ExecuteStatementAsync(
            sql,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddTimestamp(command, "delivered_at", at);

                for (var index = 0; index < unique.Count; index++)
                {
                    Dialect.AddUuid(command, $"run_id_{index}", unique[index]);
                }
            },
            (command, token) => DbHelpers.ReadListAsync(command, Read, token),
            cancellationToken).ConfigureAwait(false);

        if (claimed.Count > 1)
        {
            claimed.Sort(CompareAcceptanceOrder);
        }

        return claimed;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RunInjection>> ListAsync(
        string tenantId,
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        tenantId = AmbientTenantScope.Normalize(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectRunInjections,
            command =>
            {
                Dialect.AddUuid(command, "run_id", runId);
                DbHelpers.AddTenant(command, tenantId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, Read, token),
            cancellationToken).ConfigureAwait(false);
    }

    private string BuildClaimSql(int count)
    {
        var placeholders = new StringBuilder(count * 12);

        for (var index = 0; index < count; index++)
        {
            if (index > 0)
            {
                placeholders.Append(", ");
            }

            placeholders.Append("@run_id_").Append(index);
        }

        return _sql.ClaimRunInjections.Replace(
            SqlQueriesBase.RunInjectionIdsMarker,
            placeholders.ToString(),
            StringComparison.Ordinal);
    }

    private RunInjection Read(DbDataReader reader)
        => new()
        {
            Id = DbHelpers.ToGuid(reader.GetValue(0)),
            RunId = DbHelpers.ToGuid(reader.GetValue(1)),
            TenantId = reader.GetString(2),
            Text = ProtectedValue.Read(_context, reader.GetString(3))!,
            UserId = DbHelpers.GetNullableString(reader, 4),
            CreatedAt = DbHelpers.GetTimestamp(reader, 5),
            DeliveredAt = DbHelpers.GetNullableTimestamp(reader, 6),
        };

    private static int CompareAcceptanceOrder(RunInjection left, RunInjection right)
    {
        var timeCompare = left.CreatedAt.CompareTo(right.CreatedAt);
        return timeCompare != 0 ? timeCompare : left.Id.CompareTo(right.Id);
    }
}
