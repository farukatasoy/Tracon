using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Tracon;

/// <summary>
/// The SQL Server implementation of the <see cref="SqlDialect"/> abstraction.
/// </summary>
/// <remarks>
/// <para>
/// This is the only <c>Microsoft.Data.SqlClient</c> touch point the shared
/// store code sees.
/// </para>
/// <para>
/// Two traps are closed here:
/// </para>
/// <list type="number">
///   <item><description>
///     <strong>Decimal truncation.</strong> SQL Server treats an untyped
///     <see cref="decimal"/> parameter as <c>decimal(18,0)</c> and
///     <em>silently drops</em> the fractional part — money amounts would be
///     rounded to whole numbers. Every decimal column is <c>decimal(20,10)</c>,
///     and the same precision is written to the parameter explicitly.
///   </description></item>
///   <item><description>
///     <strong>Array transport.</strong> SQL Server has no array parameter;
///     arrays are sent as JSON text and opened on the SQL side with
///     <c>OPENJSON</c>. The corresponding read also parses JSON.
///   </description></item>
/// </list>
/// </remarks>
internal sealed class SqlServerDialect : SqlDialect
{
    /// <summary>Precision of every decimal column (<c>decimal(20,10)</c>).</summary>
    private const byte DecimalPrecision = 20;

    /// <summary>Scale of every decimal column (<c>decimal(20,10)</c>).</summary>
    private const byte DecimalScale = 10;

    /// <summary>Error numbers for a uniqueness constraint violation.</summary>
    /// <remarks>2601 is for a unique index, 2627 is for a unique constraint.</remarks>
    private static readonly int[] UniqueViolations = [2601, 2627];

    /// <summary>Error number for a foreign key constraint violation.</summary>
    private const int ForeignKeyViolation = 547;

    /// <summary>The transaction was chosen as the deadlock victim and rolled back.</summary>
    private const int DeadlockVictim = 1205;

    /// <summary>Error numbers for a text that does not fit its column.</summary>
    /// <remarks>
    /// 2628 is the text of SQL Server 2019 and later at compatibility level 150, which names the column;
    /// 8152 is the older text and the one still used when <c>VERBOSE_TRUNCATION_WARNINGS</c> is off. A consumer's
    /// database can be at either level, so both count.
    /// </remarks>
    private static readonly int[] TextTooLong = [2628, 8152];

    /// <summary>Error number for an arithmetic overflow while converting a number to the column's type.</summary>
    private const int NumberOutOfRange = 8115;

    /// <summary>The resource name prefix for the migration lock.</summary>
    /// <remarks>
    /// The value is specific to Tracon and <strong>must not change</strong>.
    /// The lock is SCOPED TO THE SCHEMA: <c>SchemaName</c> exists so
    /// two independent Tracon deployments can share one database, and the
    /// resource the lock protects is exactly the schema — locking both under
    /// the same name would create an unnecessary startup dependency between
    /// independent deployments. In a rolling upgrade, if an old replica
    /// starts before this name change, the worst outcome is that single
    /// replica hitting the <c>__migrations</c> uniqueness constraint and
    /// restarting; the schema is not corrupted (migrations run in their own
    /// transaction).
    /// </remarks>
    private const string MigrationLockResourcePrefix = "Tracon.Migrations:";

    /// <summary>The upper wait time for the lock (milliseconds).</summary>
    private const int LockTimeoutMilliseconds = 30000;

    private readonly SqlServerQueries _queries;
    private readonly string _migrationLockResource;

    /// <summary>Creates a new SQL Server dialect.</summary>
    /// <param name="schemaName">The schema name to validate.</param>
    public SqlServerDialect(string schemaName)
    {
        _queries = new SqlServerQueries(schemaName);
        _migrationLockResource = MigrationLockResourcePrefix + _queries.Schema;
    }

    /// <inheritdoc />
    public override SqlQueriesBase Queries => _queries;

    /// <inheritdoc />
    public override string MigrationResourcePrefix => "Tracon.SqlServer.Migrations.";

    /// <inheritdoc />
    public override string TenantIdTableCatalogSql =>
        """
        SELECT t.name
          FROM sys.columns c
          JOIN sys.tables t ON t.object_id = c.object_id
          JOIN sys.schemas s ON s.schema_id = t.schema_id
         WHERE s.name = '{schema}'
           AND c.name = 'tenant_id'
         ORDER BY t.name
        """;

    /// <inheritdoc />
    /// <remarks>
    /// <c>COLLATE Latin1_General_BIN2</c> is load-bearing. SQL Server's
    /// default collation is case-INsensitive and treats a composed letter and its
    /// decomposed spelling as equal, so without it neither a capital letter nor an accent
    /// would be found. The binary collation makes the range <c>a-z</c> the code points a to z.
    /// The hyphen comes FIRST in the bracket: written last, T-SQL reads
    /// <c>.-]</c> as the range from a dot to a closing bracket, which takes every capital letter and
    /// <c>:</c> into the set and drops the hyphen out of it (measured over all 65 535 UTF-16 code units; the
    /// guard test repeats the measurement).
    /// </remarks>
    public override string NonCanonicalTenantIdPredicate =>
        "tenant_id IS NOT NULL AND tenant_id COLLATE Latin1_General_BIN2 LIKE N'%[^-a-z0-9_.]%'";

    /// <inheritdoc />
    /// <remarks>
    /// The default collation treats a full-width asterisk (<c>U+FF0A</c>) as equal to <c>*</c>, measured on SQL Server
    /// 2022, so a plain <c>&lt;&gt;</c> would take a row that holds it for the default policy.
    /// </remarks>
    public override string NotTheDefaultPolicyTenantPredicate =>
        $"tenant_id COLLATE Latin1_General_BIN2 <> N'{RetentionPolicyTenant.AllTenants}'";

    /// <inheritdoc />
    /// <remarks>
    /// The "views" set needs no extra permission; it is opt-in for the same
    /// reason as PostgreSQL's "knowledge" set — a published view is a
    /// permanent data contract, and a consumer who never opts in should see
    /// no surprise object in their database.
    /// </remarks>
    public override IReadOnlyDictionary<string, string> OptionalMigrationResourcePrefixes { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["views"] = "Tracon.SqlServer.MigrationsViews.",
        };

    /// <inheritdoc />
    /// <remarks>
    /// <c>sp_getapplock</c> is taken at session scope. A negative return value
    /// means the lock was not acquired; silently continuing would let two
    /// replicas apply the same migration at the same time.
    /// </remarks>
    public override async ValueTask AcquireMigrationLockAsync(
        DbConnection connection,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var command = connection.CreateCommand();
        command.CommandText = "sys.sp_getapplock";
        command.CommandType = CommandType.StoredProcedure;
        command.CommandTimeout = commandTimeout;

        AddTyped(command, "@Resource", DbType.String, _migrationLockResource);
        AddTyped(command, "@LockMode", DbType.String, "Exclusive");
        AddTyped(command, "@LockOwner", DbType.String, "Session");
        AddTyped(command, "@LockTimeout", DbType.Int32, LockTimeoutMilliseconds);

        var result = command.CreateParameter();
        result.ParameterName = "@Result";
        result.DbType = DbType.Int32;
        result.Direction = ParameterDirection.ReturnValue;
        command.Parameters.Add(result);

        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            if (result.Value is int code && code < 0)
            {
                throw new TraconException(
                    $"Could not acquire the Tracon migration lock (sp_getapplock returned {code}). " +
                    $"The lock is waited on for at most {LockTimeoutMilliseconds} ms; another instance may " +
                    "be applying a long-running migration.");
            }
        }
    }

    /// <inheritdoc />
    public override async ValueTask ReleaseMigrationLockAsync(
        DbConnection connection,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // The lock belongs to the session. A connection that is no longer open has none, and the failure that closed it
        // must reach the caller instead of the failure to release.
        if (connection.State != ConnectionState.Open)
        {
            return;
        }

        var command = connection.CreateCommand();
        command.CommandText = "sys.sp_releaseapplock";
        command.CommandType = CommandType.StoredProcedure;
        command.CommandTimeout = commandTimeout;

        AddTyped(command, "@Resource", DbType.String, _migrationLockResource);
        AddTyped(command, "@LockOwner", DbType.String, "Session");

        await DbHelpers.ExecuteAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override string? DescribeDatabaseError(Exception exception)
        => exception is SqlException sql
            ? $"{sql.Message.TrimEnd()} (error {sql.Number}, state {sql.State})"
            : null;

    /// <inheritdoc />
    public override bool IsUniqueViolation(Exception exception)
        => exception is SqlException sql && Array.IndexOf(UniqueViolations, sql.Number) >= 0;

    /// <inheritdoc />
    public override bool IsForeignKeyViolation(Exception exception)
        => exception is SqlException { Number: ForeignKeyViolation };

    /// <inheritdoc />
    public override bool IsDeadlock(Exception exception)
        => exception is SqlException { Number: DeadlockVictim };

    /// <inheritdoc />
    public override bool IsTextTooLong(Exception exception)
        => exception is SqlException sql && Array.IndexOf(TextTooLong, sql.Number) >= 0;

    /// <inheritdoc />
    public override bool IsNumberOutOfRange(Exception exception)
        => exception is SqlException { Number: NumberOutOfRange };

    /// <inheritdoc />
    /// <remarks>
    /// The <c>actor</c>, <c>action</c> and <c>entity</c> columns of <c>audit_log</c> are <c>nvarchar(200)</c>; a test reads
    /// the width from the database and fails when it is no longer this number.
    /// </remarks>
    public override int AuditLabelLimit => 200;

    /// <inheritdoc />
    /// <remarks>
    /// <c>tool_name</c> and <c>tool_call_id</c> of <c>run_events</c> and <c>tool_invocations</c>, <c>tool_name</c> of
    /// <c>pending_approvals</c> and <c>name</c> of <c>spans</c> are <c>nvarchar(200)</c>; a test reads the width from the
    /// database and fails when one of them is no longer this number.
    /// </remarks>
    public override int ForeignNameLimit => 200;

    /// <inheritdoc />
    /// <remarks>
    /// <c>request_id</c> of <c>pending_approvals</c>, <c>workflow_requests</c> and <c>workflow_responses</c>,
    /// <c>port_id</c> of <c>workflow_requests</c>, and <c>checkpoint_id</c> and <c>parent_id</c> of
    /// <c>workflow_checkpoints</c> are <c>nvarchar(400)</c>, the widest every index over them still holds; a test reads the
    /// width from the database and fails when one of them is no longer this number.
    /// </remarks>
    public override int ExternalKeyLimit => ExternalKeyWidth.MaxLength;

    /// <inheritdoc />
    /// <remarks>Every upsert in <see cref="SqlServerQueries"/> is a two-statement text.</remarks>
    public override bool UpsertRequiresTransaction => true;

    /// <inheritdoc />
    public override bool RetriesStatementDeadlocks => true;

    /// <inheritdoc />
    /// <remarks>SQL Server never sends a regular expression to the server; this path is never hit.</remarks>
    public override bool IsInvalidRegexError(Exception exception) => false;

    /// <inheritdoc />
    /// <remarks>
    /// SQL Server has no <c>json</c>/<c>jsonb</c> distinction; both are
    /// <c>nvarchar(max)</c>. The key-ordering problem <em>does not exist
    /// here by construction</em>: the text is stored as-is.
    /// </remarks>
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
    public override void AddUuidArray(DbCommand command, string name, IReadOnlyList<Guid>? values)
        => AddTyped(
            command,
            name,
            DbType.String,
            values is null
                ? null
                : JsonSerializer.Serialize(
                    values.ToArray(),
                    TraconJsonContext.Default.GuidArray));

    /// <inheritdoc />
    public override void AddTenantCaps(DbCommand command, IReadOnlyList<JobTenantCapRules.KeyCeiling> ceilings)
        => AddTyped(command, "cap_rows", DbType.String, TenantCapRows(ceilings));

    /// <inheritdoc />
    /// <remarks>
    /// SQL Server has no <c>interval</c> type. The time-series query derives
    /// the bucket from the <c>bucket_unit</c> text; this parameter is sent in
    /// minutes only to satisfy the shared signature.
    /// </remarks>
    public override void AddInterval(DbCommand command, string name, TimeSpan value)
        => AddTyped(command, name, DbType.Int32, (int)value.TotalMinutes);

    /// <inheritdoc />
    public override string ArrayContains(string column, string paramName)
        => $"EXISTS (SELECT 1 FROM OPENJSON(@{paramName}) WHERE value = {column})";

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The labels column is JSON text with no index. <c>OPENJSON</c> lists its entries and the key is compared with a
    /// parameter, so no JSON path is built from the key and nothing needs escaping. The <c>key</c> and <c>value</c>
    /// columns are bracketed: both are reserved words in T-SQL. The caller narrows by tenant first, so the scan is over
    /// that tenant's rows.
    /// </para>
    /// <para>
    /// A label is an exact text. SQL Server compares case insensitively under the default collation and ignores
    /// trailing spaces under every collation, so the entry side is written with a binary collation and a closing mark
    /// (<see cref="SqlServerQueries.ExactText"/>) and the parameter side carries the mark.
    /// </para>
    /// </remarks>
    public override string LabelFilterCondition(string column, int index, int valueCount)
    {
        var prefix = $"@label_{index.ToString(CultureInfo.InvariantCulture)}_";
        const string end = SqlServerQueries.TextEnd;
        var key = SqlServerQueries.ExactText("kv.[key]");

        if (valueCount <= 0)
        {
            return $"({column} IS NOT NULL AND EXISTS (SELECT 1 FROM OPENJSON({column}) AS kv WHERE {key} = {prefix}key + {end}))";
        }

        var names = new string[valueCount];

        for (var position = 0; position < valueCount; position++)
        {
            names[position] = $"{prefix}v{position.ToString(CultureInfo.InvariantCulture)} + {end}";
        }

        return $"({column} IS NOT NULL AND EXISTS (SELECT 1 FROM OPENJSON({column}) AS kv WHERE {key} = {prefix}key + {end} AND {SqlServerQueries.ExactText("kv.[value]")} IN ({string.Join(", ", names)})))";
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
    /// The <c>datetimeoffset(7)</c> column takes a <see cref="DateTimeOffset"/>.
    /// The value is always converted to UTC before writing, so the offset
    /// read back is zero, matching PostgreSQL's <c>timestamptz</c> behavior.
    /// </remarks>
    public override void AddTimestamp(DbCommand command, string name, DateTimeOffset? value)
        => AddTyped(command, name, DbType.DateTimeOffset, value?.ToUniversalTime());

    /// <inheritdoc />
    /// <remarks>
    /// Precision and scale are given explicitly; if not, SQL Server
    /// assumes <c>decimal(18,0)</c> and silently truncates the fractional part.
    /// </remarks>
    public override void AddDecimal(DbCommand command, string name, decimal? value)
    {
        var parameter = AddTyped(command, name, DbType.Decimal, value);
        parameter.Precision = DecimalPrecision;
        parameter.Scale = DecimalScale;
    }

    /// <inheritdoc />
    public override void AddBinary(DbCommand command, string name, byte[]? value)
    {
        ArgumentNullException.ThrowIfNull(command);

        // Length -1 is given for varbinary(max); without it, SqlClient infers
        // the size from the value's length and errors above 8000 bytes.
        var parameter = new SqlParameter(name, SqlDbType.VarBinary, -1)
        {
            Value = (object?)value ?? DBNull.Value,
        };

        command.Parameters.Add(parameter);
    }

    /// <inheritdoc />
    public override string BuildRetentionCountSql(string table, string wherePredicate)
        => $"SELECT COUNT(*) FROM {table} WHERE {wherePredicate};";

    /// <inheritdoc />
    public override string BuildRetentionArchiveSelectSql(string table, string wherePredicate, string orderColumn, string columns)
        => $"""
            SELECT TOP (@batchSize) {columns}
            FROM {table}
            WHERE {wherePredicate}
            ORDER BY {orderColumn};
            """;

    /// <inheritdoc />
    /// <remarks>
    /// <c>DELETE TOP (n)</c> is T-SQL-specific and needs no subquery.
    /// <c>TOP (0)</c> does NOT error (unlike OFFSET/FETCH) — no separate
    /// zero-guard line is needed.
    /// </remarks>
    public override string BuildRetentionDeleteBatchSql(string table, string wherePredicate)
        => $"DELETE TOP (@batchSize) FROM {table} WHERE {wherePredicate};";

    /// <inheritdoc />
    public override string BuildRetentionSelectBatchSql(string table, string columns, string wherePredicate)
        => $"SELECT TOP (@batchSize) {columns} FROM {table} WHERE {wherePredicate};";

    /// <inheritdoc />
    /// <remarks>Square brackets: they do not depend on the session's <c>QUOTED_IDENTIFIER</c> setting.</remarks>
    public override string QuoteIdentifier(string name) => $"[{name}]";

    /// <inheritdoc />
    /// <remarks>
    /// T-SQL has no <c>RETURNING</c>; <c>OUTPUT deleted.column</c> returns the
    /// same rows. <c>OUTPUT</c> without <c>INTO</c> fails on a table with an
    /// enabled trigger; the Tracon schema creates none (the same form as
    /// <c>DeleteAttachment</c>).
    /// </remarks>
    public override string BuildDataSubjectDeleteReturningSql(string table, string wherePredicate, string returnedColumn)
        => $"DELETE FROM {table} OUTPUT deleted.{returnedColumn} WHERE {wherePredicate};";

    /// <inheritdoc />
    /// <remarks>
    /// <c>OFFSET</c>/<c>FETCH</c> errors WITHOUT an <c>ORDER BY</c>
    /// (a known trap); this query always carries an <c>ORDER BY</c>.
    /// </remarks>
    public override string BuildRetentionFindNthRowCutoffSql(
        string table,
        string orderExpression,
        string? extraPredicate)
        => $"""
            SELECT {orderExpression}
            FROM {table}
            WHERE {orderExpression} IS NOT NULL{AndAlso(extraPredicate)}
            ORDER BY {orderExpression} DESC
            OFFSET (@n - 1) ROWS FETCH NEXT 1 ROWS ONLY;
            """;
}
