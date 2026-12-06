using System.Data.Common;
using System.Text.Json;

namespace Tracon;

/// <summary>Stores schedule definitions in the SQL database.</summary>
/// <remarks>
/// The behavior contract is identical to <c>InMemoryJobScheduleStore</c>
/// and is guarded by the shared contract tests.
/// </remarks>
internal sealed class SqlJobScheduleStore : IJobScheduleStore
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;

    /// <summary>Creates a new schedule store.</summary>
    /// <param name="context">The store context.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public SqlJobScheduleStore(SqlStoreContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _sql = context.Sql;
    }

    /// <summary>The gateway for provider-specific behavior.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public async ValueTask<JobSchedule?> GetAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return await _context.ExecuteStatementAsync(
            _sql.SelectJobSchedule,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "name", name);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadSchedule, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<JobSchedule>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        return await _context.ExecuteStatementAsync(
            _sql.SelectJobSchedules,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadSchedule, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<JobSchedule> SaveAsync(JobSchedule schedule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        if (!JobLanes.IsValidName(schedule.Lane))
        {
            throw new ArgumentException(
                $"'{schedule.Lane}' is not a valid lane name. A lane name must be 1-64 characters: lowercase " +
                "ASCII letters, digits, '.', '_', or '-', starting with a letter or digit.",
                nameof(schedule));
        }

        if (RunLabels.ValidateUserId(schedule.UserId) is { } userProblem)
        {
            throw new ArgumentException(userProblem, nameof(schedule));
        }

        var id = schedule.Id == Guid.Empty ? TraconId.NewId() : schedule.Id;

        var written = await _context.ExecuteUpsertAsync(
            _sql.UpsertJobSchedule,
            command =>
            {
                DbHelpers.Add(command, "id", id);
                DbHelpers.AddTenant(command, schedule.TenantId);
                DbHelpers.Add(command, "name", schedule.Name);
                DbHelpers.Add(command, "handler_key", schedule.HandlerKey);
                DbHelpers.Add(command, "target_name", schedule.TargetName);
                AddNullableText(command, "cron", schedule.Cron);
                DbHelpers.Add(command, "time_zone", schedule.TimeZone);
                Dialect.AddJsonb(command, "payload", RawJson(schedule.Payload));
                DbHelpers.Add(command, "enabled", schedule.Enabled);
                AddNullableTimestamp(command, "next_run_at", schedule.NextRunAt);
                AddNullableTimestamp(command, "last_run_at", schedule.LastRunAt);
                AddNullableText(command, "created_by", schedule.CreatedBy);
                Dialect.AddTimestamp(command, "created_at", schedule.CreatedAt);
                Dialect.AddTimestamp(command, "updated_at", schedule.UpdatedAt);
                DbHelpers.Add(command, "lane", schedule.Lane);
                AddNullableText(command, "user_id", schedule.UserId);
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, ReadSchedule, token),
            cancellationToken).ConfigureAwait(false)
            ?? throw new TraconException($"'{schedule.Name}' zamanlamasi kaydedilemedi.");

        // The row the statement wrote, read by the reader a later GET uses: the text and the times as the store holds
        // them (U+0000 is stored as U+FFFD, PostgreSQL keeps microseconds, jsonb drops the spaces of a payload), not
        // those of the call.
        return written;
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return await _context.ExecuteStatementAsync(
            _sql.DeleteJobSchedule,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "name", name);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The scheduler scans ALL tenants' due schedules in a single pass; the tenant travels in the generated job's record (JobRecord.TenantId), and the worker runs with that tenant.")]
    public async ValueTask<IReadOnlyList<JobSchedule>> ListDueAsync(
        DateTimeOffset asOfUtc,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectDueJobSchedules,
            command =>
            {
                Dialect.AddTimestamp(command, "as_of", asOfUtc);
            },
            (command, token) => DbHelpers.ReadListAsync(command, ReadSchedule, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    [TenantAgnostic(
        "The schedule id comes from a row returned by ListDueAsync; it is an optimistic-lock race resolution, not a tenant restriction.")]
    public async ValueTask<bool> TryClaimNextRunAsync(
        Guid scheduleId,
        DateTimeOffset expectedNextRunAt,
        DateTimeOffset newNextRunAt,
        DateTimeOffset ranAt,
        CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.TryClaimJobScheduleNextRun,
            command =>
            {
                DbHelpers.Add(command, "id", scheduleId);
                Dialect.AddTimestamp(command, "expected_next_run_at", expectedNextRunAt);
                Dialect.AddTimestamp(command, "new_next_run_at", newNextRunAt);
                Dialect.AddTimestamp(command, "ran_at", ranAt);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    private static JobSchedule ReadSchedule(DbDataReader reader)
        => new()
        {
            Id = reader.GetGuid(0),
            TenantId = reader.GetString(1),
            Name = reader.GetString(2),
            HandlerKey = reader.GetString(3),
            TargetName = reader.GetString(4),
            Cron = DbHelpers.GetNullableString(reader, 5),
            TimeZone = reader.GetString(6),
            Payload = ReadJsonb(reader, 7),
            Enabled = reader.GetBoolean(8),
            NextRunAt = DbHelpers.GetNullableTimestamp(reader, 9),
            LastRunAt = DbHelpers.GetNullableTimestamp(reader, 10),
            CreatedBy = DbHelpers.GetNullableString(reader, 11),
            CreatedAt = DbHelpers.GetTimestamp(reader, 12),
            UpdatedAt = DbHelpers.GetTimestamp(reader, 13),
            Lane = reader.GetString(14),
            UserId = DbHelpers.GetNullableString(reader, 15),
        };

    /// <summary>
    /// Reads a jsonb column as a <see cref="JsonElement"/>.
    /// </summary>
    /// <remarks>
    /// When a <see cref="JsonDocument"/> is disposed it returns its buffer, and
    /// a <see cref="JsonElement"/> taken from it becomes invalid; <c>Clone()</c>
    /// copies the buffer and makes the value independent of the caller's lifetime.
    /// </remarks>
    private static JsonElement ReadJsonb(DbDataReader reader, int ordinal)
    {
        using var document = JsonDocument.Parse(reader.GetString(ordinal));

        return document.RootElement.Clone();
    }

    /// <remarks>
    /// An unset value is written as the empty JSON ARRAY, not as the literal
    /// <c>null</c>: every column this helper feeds carries SQL Server's
    /// <c>CHECK (ISJSON(...) = 1)</c>, and <c>ISJSON(N'null')</c> is <c>0</c>.
    /// The records normalize on the way in (<c>FreeFormJson</c>), so this is
    /// the second line of the same rule, not the first.
    /// </remarks>
    private static string RawJson(JsonElement payload)
        => payload.ValueKind == JsonValueKind.Undefined ? "[]" : payload.GetRawText();

    private void AddNullableText(DbCommand command, string name, string? value)
        => Dialect.AddText(command, name, value);

    private void AddNullableTimestamp(DbCommand command, string name, DateTimeOffset? value)
        => Dialect.AddTimestamp(command, name, value);
}
