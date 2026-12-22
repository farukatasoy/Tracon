using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Tracon;

/// <summary>
/// <see cref="SqlDialect"/> abstraction's SQLite implementation.
/// </summary>
/// <remarks>
/// <para>
/// This is the only <c>Microsoft.Data.Sqlite</c> contact point the shared store code sees.
/// </para>
/// <para>
/// Three points were measured and the behavior here was built on them:
/// </para>
/// <list type="number">
///   <item><description>
///     <strong><c>uuid</c> is written UPPERCASE; no special handling is REQUIRED.</strong>
///     Without a <c>Microsoft.Data.Sqlite</c> type given (as <see cref="DbHelpers.Add"/> does)
///     or with <see cref="DbType.Guid"/> (the base class <see cref="SqlDialect.AddUuid"/>
///     default), it writes the IDENTICAL uppercase, hyphenated text — measured. This is why
///     <c>AddUuid</c> is NOT overridden here specifically: lowercasing it would make
///     non-nullable Guids that pass through <see cref="DbHelpers.Add"/> write UPPERCASE and
///     nullable Guids that pass through this path write lowercase. The same logical identity
///     would then be stored with two different texts, and <c>WHERE</c>/<c>JOIN</c> equality
///     (SQLite's default text comparison is BINARY, i.e. case-sensitive) would fail SILENTLY
///     (example: <c>SqlWorkflowCheckpointStore.CreateAsync</c> writes with <c>Dialect.AddUuid</c>,
///     <c>ListByRunAsync</c> reads with <c>DbHelpers.Add</c> — the same <c>run_id</c>
///     column). As long as casing stays consistent, uuid v7's time-ordered prefix keeps its
///     lexicographic order.
///   </description></item>
///   <item><description>
///     <strong>Timestamp.</strong> <c>Microsoft.Data.Sqlite</c>'s default <see cref="DateTimeOffset"/>
///     write format (space-separated, microsecond precision) is NOT lexicographically
///     time-ordered; this is why <c>AddTimestamp</c> formats it manually
///     (<c>yyyy-MM-ddTHH:mm:ss.fffffffZ</c>). Timestamps ALWAYS pass through
///     <see cref="SqlDialect.AddTimestamp"/>, a single path — the dual-path problem that
///     affects uuid does not exist here.
///   </description></item>
///   <item><description>
///     <strong>No special handling is REQUIRED for <c>decimal</c>.</strong> Even without a
///     driver type given (or with <see cref="DbType.Decimal"/>), it always writes as TEXT and
///     is culture-independent; there is no round-trip through <c>REAL</c>. Measured:
///     <c>0.1m + 0.2m</c> stayed exactly <c>0.3m</c> after a round trip.
///   </description></item>
///   <item><description>
///     <strong>The migration lock is file-based.</strong> SQLite has no equivalent of
///     <c>pg_advisory_lock</c>/<c>sp_getapplock</c>, and holding <c>BEGIN IMMEDIATE</c> open
///     for the entire migration duration CONFLICTS with <see cref="MigrationRunner"/>'s own
///     nested transactions (<c>Microsoft.Data.Sqlite</c> does not support nested transactions).
///     A sidecar file lock (<c>&lt;database&gt;.&lt;prefix&gt;.tracon-migration-lock</c>)
///     gives the same protection without touching the connection's transaction state at all.
///     The lock file is scoped to the TABLE PREFIX: SQLite has no schema concept, the
///     table prefix is the equivalent that separates Tracon installations, and the lock
///     must be scoped the same way. Skipped for <c>:memory:</c> databases.
///   </description></item>
/// </list>
/// </remarks>
internal sealed class SqliteDialect : SqlDialect, IDisposable
{
    /// <summary><c>SQLITE_CONSTRAINT_UNIQUE</c> extended error code.</summary>
    private const int UniqueConstraint = 2067;

    /// <summary><c>SQLITE_CONSTRAINT_PRIMARYKEY</c> extended error code.</summary>
    private const int PrimaryKeyConstraint = 1555;

    /// <summary><c>SQLITE_CONSTRAINT_FOREIGNKEY</c> extended error code.</summary>
    private const int ForeignKeyConstraint = 787;

    /// <summary>
    /// <c>SQLITE_BUSY</c> (5) and <c>SQLITE_LOCKED</c> (6). SQLite serializes writers
    /// instead of detecting a cycle, so it never reports a deadlock; the CALLER sees the
    /// same thing — a write that was refused and succeeds when it is sent again.
    /// </summary>
    private static readonly int[] WriteLockConflicts = [5, 6];

    /// <summary>Suffix appended to the database file name for the migration lock file.</summary>
    private const string LockFileSuffix = ".tracon-migration-lock";

    /// <summary>Lock retry interval (milliseconds).</summary>
    private const int PollIntervalMilliseconds = 100;

    /// <summary>Default lock wait duration (seconds) used when <c>commandTimeout</c> is 0 (unlimited).</summary>
    private const int DefaultLockWaitSeconds = 30;

    private readonly SqliteQueries _queries;
    private readonly string _tablePrefix;
    private readonly TimeProvider _clock;

    private FileStream? _lockFile;

    /// <summary>Creates a new SQLite dialect.</summary>
    /// <param name="tablePrefix">The table prefix to validate.</param>
    /// <param name="timeProvider">
    /// The clock the migration lock wait is measured on and sleeps on; the system clock when omitted.
    /// </param>
    public SqliteDialect(string tablePrefix, TimeProvider? timeProvider = null)
    {
        _queries = new SqliteQueries(tablePrefix);
        _tablePrefix = _queries.Schema;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public override SqlQueriesBase Queries => _queries;

    /// <inheritdoc />
    public override string MigrationResourcePrefix => "Tracon.Sqlite.Migrations.";

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// SQLite has no schema namespace; the prefix is part of the table name
    /// (see <see cref="SqlDialect.QualifyTable"/>), so the catalog is filtered
    /// by name prefix instead of by schema.
    /// </para>
    /// <para>
    /// <c>substr</c>, not <c>LIKE</c>. The default prefix is
    /// <c>tracon_</c> and <c>_</c> is a single-character wildcard in
    /// <c>LIKE</c>, so <c>LIKE 'tracon_%'</c> also matches an unrelated
    /// application table such as <c>traconics_customers</c> living in the same
    /// file. The guard would then refuse to start over a table that is not
    /// Tracon's.
    /// </para>
    /// </remarks>
    public override string TenantIdTableCatalogSql =>
        """
        SELECT m.name
          FROM sqlite_master m
          JOIN pragma_table_info(m.name) p
         WHERE m.type = 'table'
           AND p.name = 'tenant_id'
           AND substr(m.name, 1, length('{schema}')) = '{schema}'
         ORDER BY m.name
        """;

    /// <inheritdoc />
    /// <remarks>
    /// The catalog already reports the prefixed name, so it is used unchanged.
    /// </remarks>
    public override string QualifyCatalogTable(string tableName) => tableName;

    /// <inheritdoc />
    /// <remarks>
    /// <c>GLOB</c> compares by code point and is case-sensitive, so a capital letter, an accent and a character
    /// outside the tenant alphabet are all found by the negated bracket.
    /// </remarks>
    public override string NonCanonicalTenantIdPredicate =>
        "tenant_id IS NOT NULL AND tenant_id GLOB '*[^a-z0-9_.-]*'";

    /// <inheritdoc />
    /// <remarks>
    /// The "views" set is opt-in for the same reason as PostgreSQL's
    /// "knowledge" set — a published view is a permanent data contract, and a
    /// consumer who never opts in should see no surprise object in their
    /// database.
    /// </remarks>
    public override IReadOnlyDictionary<string, string> OptionalMigrationResourcePrefixes { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["views"] = "Tracon.Sqlite.MigrationsViews.",
        };

    /// <inheritdoc />
    /// <remarks>
    /// Opens a lock file next to the SQLite file (<see cref="FileShare.None"/>); a second
    /// process cannot open the same file and waits, polling, for up to
    /// <paramref name="commandTimeout"/> seconds, measured on the monotonic clock: a wall clock that steps
    /// while another process applies a long migration neither ends the wait early nor stretches it.
    /// Skipped for <c>:memory:</c> databases
    /// (<see cref="SqliteConnection.DataSource"/> empty): another process cannot share the
    /// same in-memory database anyway.
    /// </remarks>
    public override async ValueTask AcquireMigrationLockAsync(
        DbConnection connection,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // DbConnection.DataSource is enough; a hard cast to SqliteConnection
        // would break every caller that wraps the connection (a proxy, a
        // telemetry decorator, a test fault injector) with an
        // InvalidCastException, and the cast buys nothing.
        var dataSource = connection.DataSource;

        if (string.IsNullOrEmpty(dataSource))
        {
            return;
        }

        var lockPath = dataSource + "." + _tablePrefix + LockFileSuffix;
        var waitSeconds = commandTimeout > 0 ? commandTimeout : DefaultLockWaitSeconds;
        var waitStarted = _clock.GetTimestamp();
        var waitFor = TimeSpan.FromSeconds(waitSeconds);

        while (true)
        {
            try
            {
                _lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

                return;
            }
            catch (IOException) when (_clock.GetElapsedTime(waitStarted) < waitFor)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(PollIntervalMilliseconds), _clock, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new TraconException(
                    $"Could not acquire the Tracon migration lock: '{lockPath}' is in use by " +
                    $"another process. The lock is waited on for at most {waitSeconds} seconds; another " +
                    "instance may be applying a long-running migration.",
                    ex);
            }
        }
    }

    /// <inheritdoc />
    public override ValueTask ReleaseMigrationLockAsync(
        DbConnection connection,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        _lockFile?.Dispose();
        _lockFile = null;

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// SQLite cannot express "add this column only if missing" or change a
    /// primary key in a single static SQL string, so this is done in code
    /// instead of through <see cref="SqlQueriesBase.UpgradeMigrationsTable"/>
    /// (left empty). The rebuild technique is the same as
    /// 0006_sessions_tenant_key.sql: SQLite cannot alter a primary
    /// key in place.
    /// </remarks>
    /// <remarks>
    /// The rebuild must be RE-RUNNABLE: <c>MigrationRunner</c> retries this
    /// step when the database reports a transient conflict. SQLite gives each
    /// statement of the batch its own implicit transaction, so a failure between
    /// the CREATE and the RENAME would leave the scratch table behind and the
    /// next attempt would die on "table already exists" — which is NOT transient
    /// and would not clear on its own. Dropping the scratch table first makes
    /// every attempt start from the same state.
    /// </remarks>
    public override async ValueTask UpgradeMigrationsTableAsync(
        DbConnection connection,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var table = $"{_tablePrefix}__migrations";

        var checkCommand = connection.CreateCommand();
        checkCommand.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = 'set_name';";
        checkCommand.CommandTimeout = commandTimeout;

        var hasSetNameColumn = Convert.ToInt64(
            await checkCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) > 0;

        if (hasSetNameColumn)
        {
            return;
        }

        var rebuildCommand = connection.CreateCommand();
        rebuildCommand.CommandText = $"""
            DROP TABLE IF EXISTS {table}_new;

            CREATE TABLE {table}_new (
                set_name   TEXT    NOT NULL DEFAULT 'core',
                id         INTEGER NOT NULL,
                name       TEXT    NOT NULL,
                checksum   TEXT    NOT NULL,
                applied_at TEXT    NOT NULL,
                PRIMARY KEY (set_name, id)
            );

            INSERT INTO {table}_new (set_name, id, name, checksum, applied_at)
            SELECT 'core', id, name, checksum, applied_at FROM {table};

            DROP TABLE {table};

            ALTER TABLE {table}_new RENAME TO {table};
            """;
        rebuildCommand.CommandTimeout = commandTimeout;

        await DbHelpers.ExecuteAsync(rebuildCommand, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override string? DescribeDatabaseError(Exception exception)
        => exception is SqliteException sql
            ? $"{sql.Message.TrimEnd()} (error {sql.SqliteErrorCode}, extended {sql.SqliteExtendedErrorCode})"
            : null;

    /// <inheritdoc />
    /// <remarks>
    /// SQLite returns <c>SQLITE_CONSTRAINT</c> (19) as the base error code for both UNIQUE and
    /// PRIMARY KEY violations; the distinguishing information is in the EXTENDED code.
    /// </remarks>
    public override bool IsUniqueViolation(Exception exception)
        => exception is SqliteException sql
            && sql.SqliteExtendedErrorCode is UniqueConstraint or PrimaryKeyConstraint;

    /// <inheritdoc />
    public override bool IsForeignKeyViolation(Exception exception)
        => exception is SqliteException sql && sql.SqliteExtendedErrorCode == ForeignKeyConstraint;

    /// <inheritdoc />
    public override bool IsDeadlock(Exception exception)
        => exception is SqliteException sql
            && Array.IndexOf(WriteLockConflicts, sql.SqliteErrorCode) >= 0;

    /// <inheritdoc />
    /// <remarks>Every column is an untyped <c>TEXT</c> without a length, so SQLite never refuses a text for its size.</remarks>
    public override bool IsTextTooLong(Exception exception) => false;

    /// <inheritdoc />
    /// <remarks>SQLite stores a number of any size in an untyped column, so it never refuses one for its range.</remarks>
    public override bool IsNumberOutOfRange(Exception exception) => false;

    /// <inheritdoc />
    public override bool SerializesWriters => true;

    /// <inheritdoc />
    /// <remarks>SQLite never sends the regular expression to a server; this path is never hit.</remarks>
    public override bool IsInvalidRegexError(Exception exception) => false;

    /// <inheritdoc />
    public override void AddJson(DbCommand command, string name, string? value)
        => AddTyped(command, name, DbType.String, SqlText.InJson(value));

    /// <inheritdoc />
    public override void AddJsonb(DbCommand command, string name, string? value)
        => AddTyped(command, name, DbType.String, SqlText.InJson(value));

    /// <inheritdoc />
    public override void AddTextArray(DbCommand command, string name, IReadOnlyList<string>? values)
        => AddTyped(
            command,
            name,
            DbType.String,
            values is null
                ? null
                : SqlText.InJson(JsonSerializer.Serialize(
                    values.ToArray(),
                    TraconJsonContext.Default.StringArray)));

    /// <inheritdoc />
    /// <remarks>
    /// Serialized through <see cref="TraconJsonContext.StringArray"/> as
    /// UPPERCASE text, NOT through the <c>GuidArray</c> converter's default
    /// (lowercase) formatting. Measured: every scalar Guid parameter in this
    /// dialect writes UPPERCASE text (see <see cref="SqlDialect.AddUuid"/>'s
    /// remarks on this type), but <c>System.Text.Json</c>'s built-in
    /// <see cref="Guid"/> converter always writes LOWERCASE — comparing a
    /// lowercase array element against an uppercase stored id inside
    /// <see cref="ArrayContains"/> then fails for every id containing an a-f
    /// hex digit, SILENTLY (SQLite text comparison is case-sensitive), and
    /// only for SOME rows depending on which hex digits their id happens to
    /// contain, which read as flaky test failures before the pattern was clear.
    /// </remarks>
    public override void AddUuidArray(DbCommand command, string name, IReadOnlyList<Guid>? values)
        => AddTyped(
            command,
            name,
            DbType.String,
            values is null
                ? null
                : JsonSerializer.Serialize(
                    values.Select(static value => value.ToString("D", CultureInfo.InvariantCulture).ToUpperInvariant()).ToArray(),
                    TraconJsonContext.Default.StringArray));

    /// <inheritdoc />
    public override void AddTenantCaps(DbCommand command, IReadOnlyList<JobTenantCapRules.KeyCeiling> ceilings)
        => AddTyped(command, "cap_rows", DbType.String, TenantCapRows(ceilings));

    /// <inheritdoc />
    /// <remarks>
    /// SQLite has no <c>interval</c> type. The time-series query derives bucket width from
    /// the <c>@bucket_unit</c> text; this parameter is only sent in minutes to satisfy the
    /// shared signature (same pattern as SQL Server).
    /// </remarks>
    public override void AddInterval(DbCommand command, string name, TimeSpan value)
        => AddTyped(command, name, DbType.Int32, (int)value.TotalMinutes);

    /// <inheritdoc />
    public override string ArrayContains(string column, string paramName)
        => $"EXISTS (SELECT 1 FROM json_each(@{paramName}) WHERE value = {column})";

    /// <inheritdoc />
    /// <remarks>
    /// The labels column is JSON text with no index. <c>json_each</c> lists its entries and the key is compared with a
    /// parameter, so no JSON path is built from the key and nothing needs escaping. <c>json_each</c> is a built-in table-valued function and carries no schema prefix.
    /// </remarks>
    public override string LabelFilterCondition(string column, int index, int valueCount)
    {
        var prefix = $"@label_{index.ToString(CultureInfo.InvariantCulture)}_";

        if (valueCount <= 0)
        {
            return $"({column} IS NOT NULL AND EXISTS (SELECT 1 FROM json_each({column}) AS kv WHERE kv.key = {prefix}key))";
        }

        var names = new string[valueCount];

        for (var position = 0; position < valueCount; position++)
        {
            names[position] = prefix + "v" + position.ToString(CultureInfo.InvariantCulture);
        }

        return $"({column} IS NOT NULL AND EXISTS (SELECT 1 FROM json_each({column}) AS kv WHERE kv.key = {prefix}key AND kv.value IN ({string.Join(", ", names)})))";
    }

    /// <inheritdoc />
    public override void AddLabelFilter(DbCommand command, int index, string key, IReadOnlyList<string>? values)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(key);

        var prefix = $"label_{index.ToString(CultureInfo.InvariantCulture)}_";

        AddText(command, prefix + "key", key);

        for (var position = 0; values is not null && position < values.Count; position++)
        {
            AddText(command, prefix + "v" + position.ToString(CultureInfo.InvariantCulture), values[position]);
        }
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> ReadTextArray(DbDataReader reader, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(reader);

        if (reader.IsDBNull(ordinal))
        {
            return [];
        }

        return JsonSerializer.Deserialize(
            reader.GetString(ordinal),
            TraconJsonContext.Default.StringArray) ?? [];
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>Microsoft.Data.Sqlite</c>'s default <see cref="DateTimeOffset"/> format
    /// (<c>2026-08-05 06:41:38.390129+00:00</c>) is NOT lexicographically time-ordered
    /// (space separator, six fractional digits). The format is fixed manually:
    /// <c>yyyy-MM-ddTHH:mm:ss.fffffffZ</c>, always converted to UTC.
    /// </remarks>
    public override void AddTimestamp(DbCommand command, string name, DateTimeOffset? value)
        => AddTyped(
            command,
            name,
            DbType.String,
            value?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture));

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// SQLite keeps the application clock: one process uses the file, so no second node can disagree about the time.
    /// </para>
    /// <para>
    /// Two readings are bound. <c>now</c> is the wall clock, for what is promised on the calendar (<c>scheduled_for</c>,
    /// <c>started_at</c>). <c>lease_now</c> and <c>lease_until</c> come from a reading a step of the wall clock does not
    /// move (<see cref="SteadyClock"/>): a lease is a span of time, and a wall clock that stepped forward past it while its
    /// owner kept renewing must not make the statements read the lease as over and hand the job to a second worker.
    /// </para>
    /// </remarks>
    public override void AddLeaseWindow(DbCommand command, TimeProvider clock, TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(clock);

        var leaseNow = SteadyClock.For(clock).Now;

        AddTimestamp(command, "now", clock.GetUtcNow());
        AddTimestamp(command, "lease_now", leaseNow);
        AddTimestamp(command, "lease_until", leaseNow + duration);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A heartbeat is a sign of life, so it is stamped on the reading a step of the wall clock does not move
    /// (<see cref="SteadyClock"/>), as a lease is.
    /// </remarks>
    public override void AddLeaseNow(DbCommand command, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);

        AddTimestamp(command, "now", SteadyClock.For(clock).Now);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A run with a heartbeat is aged on the same reading the heartbeat was stamped with (<c>stale_before</c>). A run that
    /// never beat is aged by its start time, which is a wall-clock time the run's own record holds, so it is compared with
    /// the wall clock (<c>stale_before_start</c>): the two never meet on one line.
    /// </remarks>
    public override void AddOrphanThreshold(DbCommand command, TimeProvider clock, TimeSpan staleAfter)
    {
        ArgumentNullException.ThrowIfNull(clock);

        AddTimestamp(command, "stale_before", SteadyClock.For(clock).Now - staleAfter);
        AddTimestamp(command, "stale_before_start", clock.GetUtcNow() - staleAfter);
    }

    /// <inheritdoc />
    public override void AddLeaseInstant(DbCommand command, string name, TimeProvider clock, TimeSpan? after)
    {
        ArgumentNullException.ThrowIfNull(clock);

        AddTimestamp(command, name, after is { } distance ? clock.GetUtcNow() + distance : null);
    }

    /// <inheritdoc />
    public override string BuildRetentionCountSql(string table, string wherePredicate)
        => $"SELECT COUNT(*) FROM {table} WHERE {wherePredicate};";

    /// <inheritdoc />
    public override string BuildRetentionArchiveSelectSql(string table, string wherePredicate, string orderColumn, string columns)
        => $"""
            SELECT {columns}
            FROM {table}
            WHERE {wherePredicate}
            ORDER BY {orderColumn}
            LIMIT @batchSize;
            """;

    /// <inheritdoc />
    /// <remarks>
    /// SQLite does not support <c>DELETE ... LIMIT</c> in the default build
    /// (<c>SQLITE_ENABLE_UPDATE_DELETE_LIMIT</c> is required); a <c>rowid</c> subquery is used
    /// for the same reason as PostgreSQL's <c>ctid</c> pattern.
    /// </remarks>
    public override string BuildRetentionDeleteBatchSql(string table, string wherePredicate)
        => $"""
            DELETE FROM {table}
             WHERE rowid IN (
                   SELECT rowid FROM {table}
                    WHERE {wherePredicate}
                    LIMIT @batchSize);
            """;

    /// <inheritdoc />
    public override string BuildRetentionSelectBatchSql(string table, string columns, string wherePredicate)
        => $"""
            SELECT {columns}
            FROM {table}
            WHERE {wherePredicate}
            LIMIT @batchSize;
            """;

    /// <inheritdoc />
    public override string BuildRetentionFindNthRowCutoffSql(
        string table,
        string orderExpression,
        string? extraPredicate)
        => $"""
            SELECT {orderExpression}
            FROM {table}
            WHERE {orderExpression} IS NOT NULL{AndAlso(extraPredicate)}
            ORDER BY {orderExpression} DESC
            LIMIT 1 OFFSET @n - 1;
            """;

    /// <summary>Releases the migration lock if it is still open.</summary>
    public void Dispose()
    {
        _lockFile?.Dispose();
        _lockFile = null;
    }
}
