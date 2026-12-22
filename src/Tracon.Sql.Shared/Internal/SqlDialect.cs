using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;

namespace Tracon;

/// <summary>
/// The single gateway that every provider-specific behaviour passes through.
/// </summary>
/// <remarks>
/// <para>
/// The store implementations under <c>Tracon.Sql.Shared</c> know only the ADO.NET
/// base types (<see cref="DbCommand"/>, <see cref="DbDataReader"/>, <see
/// cref="DbDataSource"/>). <strong>No</strong> shared file may reference the
/// <c>Npgsql</c> or <c>Microsoft.Data.SqlClient</c> namespace; all the differences are
/// collected in the derived types of this class.
/// </para>
/// <para>
/// The differences fall into three groups:
/// </para>
/// <list type="number">
/// <item>
/// <description> <strong>Parameter typing.</strong> Types such as <c>jsonb</c>, arrays and intervals have no common counterpart in ADO.NET. </description>
/// </item>
/// <item>
/// <description> <strong>Array transport format.</strong> PostgreSQL sends a native array (<c>unnest</c>); SQL Server sends JSON text (<c>OPENJSON</c>). The text difference stays inside the SQL and the C# flow is the same. </description>
/// </item>
/// <item>
/// <description> <strong>Migration lock.</strong> <c>pg_advisory_lock</c> and <c>sp_getapplock</c>. </description>
/// </item>
/// </list>
/// </remarks>
internal abstract class SqlDialect
{
    /// <summary>Gets the SQL texts of this provider.</summary>
    public abstract SqlQueriesBase Queries { get; }

    /// <summary>
    /// Gets the name prefix of the embedded migration resources.
    /// </summary>
    /// <remarks>
    /// Every provider has its own migration set and the numbering starts at
    /// <c>0001</c>. The numbers of two sets do <strong>not</strong> have to match.
    /// </remarks>
    public abstract string MigrationResourcePrefix { get; }

    /// <summary>
    /// Gets the optional migration sets this provider offers, keyed by set
    /// name, each value the embedded resource prefix for that set.
    /// </summary>
    /// <remarks>
    /// Empty by default: a provider opts in by overriding this. Today
    /// only PostgreSQL offers one ("knowledge") — it needs the
    /// <c>pgvector</c> extension and is therefore not part of the core set
    /// that every consumer pays for. <see cref="SqlStoreContext.EnabledMigrationSets"/>
    /// selects which of these actually apply.
    /// </remarks>
    public virtual IReadOnlyDictionary<string, string> OptionalMigrationResourcePrefixes { get; }
        = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty;

    /// <summary>
    /// Gets the core-set sequence numbers that used to belong to a migration
    /// file later relocated into an optional set, mapped to the set it moved
    /// to.
    /// </summary>
    /// <remarks>
    /// Empty by default. A database that applied the migration back when it
    /// was still numbered under the core set carries a ledger row the current
    /// core file list no longer discovers; <see cref="MigrationRunner"/> uses
    /// this map to log (once, at information level) that the row is orphaned
    /// but harmless when the corresponding optional set stays disabled
    /// (no migration code, a diagnostic only).
    /// </remarks>
    public virtual IReadOnlyDictionary<int, string> RelocatedCoreMigrationSets { get; }
        = System.Collections.Immutable.ImmutableDictionary<int, string>.Empty;

    // --- Migration lock ---

    /// <summary>Acquires the migration lock.</summary>
    /// <param name="connection">The connection the lock is held on.</param>
    /// <param name="commandTimeout">The command timeout, in seconds.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the lock is acquired.</returns>
    /// <remarks>
    /// The lock is <em>session scoped</em>; every migration step therefore runs over
    /// the same connection.
    /// </remarks>
    public abstract ValueTask AcquireMigrationLockAsync(
        DbConnection connection,
        int commandTimeout,
        CancellationToken cancellationToken);

    /// <summary>Releases the migration lock.</summary>
    /// <param name="connection">The connection the lock is held on.</param>
    /// <param name="commandTimeout">The command timeout, in seconds.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the lock is released.</returns>
    public abstract ValueTask ReleaseMigrationLockAsync(
        DbConnection connection,
        int commandTimeout,
        CancellationToken cancellationToken);

    /// <summary>
    /// Upgrades an existing ledger table created before optional sets existed (no
    /// <c>set_name</c> column, a single-column primary key) to the shape a
    /// fresh database now gets directly from <see cref="SqlQueriesBase.CreateMigrationsTable"/>.
    /// </summary>
    /// <param name="connection">The connection to run on. Runs OUTSIDE any migration's own transaction (see remarks).</param>
    /// <param name="commandTimeout">The command timeout, in seconds.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <remarks>
    /// <para>
    /// Called once per <see cref="MigrationRunner.ApplyAsync"/>, right after
    /// <see cref="SqlQueriesBase.CreateMigrationsTable"/> and BEFORE any
    /// migration applies. It must be idempotent — safe to run on every
    /// startup, including a fresh database that already has the target shape.
    /// </para>
    /// <para>
    /// This intentionally runs as ITS OWN command, never combined with a
    /// migration's <c>InsertMigration</c> text. SQL Server compiles a whole
    /// batch up front; a statement that references a column ADDED earlier IN
    /// THE SAME BATCH via plain <c>ALTER TABLE</c> fails with "Invalid column
    /// name" (the same trap documented on PostgreSQL 0031/SqlServer
    /// 0018_audit_chain.sql) — and <c>InsertMigration</c>'s fixed text
    /// references <c>set_name</c> on <em>every</em> migration insert from
    /// onward. Running the upgrade as a separate, already-completed
    /// command before the per-migration loop starts means the column exists
    /// in the catalog by the time any <c>InsertMigration</c> text is compiled.
    /// </para>
    /// <para>
    /// The default implementation runs <see cref="SqlQueriesBase.UpgradeMigrationsTable"/>
    /// as plain SQL when it is not empty (PostgreSQL, SQL Server: a single
    /// idempotent statement suffices). SQLite cannot express "add this column
    /// only if missing" or change a primary key in a static SQL string at
    /// all — <c>SqliteDialect</c> overrides this method with the check +
    /// rebuild done in code (the same technique/0006_sessions_tenant_key.sql).
    /// </para>
    /// </remarks>
    public virtual async ValueTask UpgradeMigrationsTableAsync(
        DbConnection connection,
        int commandTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (Queries.UpgradeMigrationsTable.Length == 0)
        {
            return;
        }

        var command = connection.CreateCommand();
        command.CommandText = Queries.UpgradeMigrationsTable;
        command.CommandTimeout = commandTimeout;

        await DbHelpers.ExecuteAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Converts a provider-specific error raised while a migration is applied into
    /// an understandable <see cref="TraconException"/> message.
    /// </summary>
    /// <param name="exception">The caught exception.</param>
    /// <returns>
    /// The description text when it is a database error of this provider; otherwise
    /// <see langword="null"/> (the exception is rethrown).
    /// </returns>
    public abstract string? DescribeDatabaseError(Exception exception);

    /// <summary>Determines whether the exception is a unique constraint violation.</summary>
    /// <param name="exception">The caught exception.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    /// <remarks>
    /// PostgreSQL gives SQLSTATE <c>23505</c>; SQL Server uses error numbers 2601
    /// and 2627. The stores do not see this difference.
    /// </remarks>
    public abstract bool IsUniqueViolation(Exception exception);

    /// <summary>Determines whether the exception is a foreign key constraint violation.</summary>
    /// <param name="exception">The caught exception.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    /// <remarks>
    /// PostgreSQL gives SQLSTATE <c>23503</c>; SQL Server uses error number 547.
    /// </remarks>
    public abstract bool IsForeignKeyViolation(Exception exception);

    /// <summary>Determines whether the exception is a deadlock the server resolved by killing this transaction.</summary>
    /// <param name="exception">The caught exception.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    /// <remarks>
    /// A deadlock victim is TRANSIENT: the server rolled the transaction back and
    /// the same statement succeeds when it is sent again. SQL Server reports error
    /// 1205; PostgreSQL gives SQLSTATE <c>40P01</c>; SQLite serializes writers and
    /// reports <c>SQLITE_BUSY</c>/<c>SQLITE_LOCKED</c> instead of detecting a cycle.
    /// Only callers whose work is safe to repeat may retry on this — see
    /// <c>MigrationRunner.ApplyOneAsync</c>, whose DDL is "IF NOT EXISTS"-guarded.
    /// </remarks>
    public abstract bool IsDeadlock(Exception exception);

    /// <summary>Determines whether the exception is the server refusing a text that does not fit its column.</summary>
    /// <param name="exception">The caught exception.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    /// <remarks>
    /// <para>
    /// The server ANSWERED: the caller's value is what it rejected, and sending the same request again gets the same
    /// answer. That is the opposite of a deadlock (<see cref="IsDeadlock"/>) and of a connection that never opened, which
    /// is why the host tells it apart from them.
    /// </para>
    /// <para>
    /// SQL Server reports error 2628 (SQL Server 2019 and later at compatibility level 150) or 8152 (the older text, also
    /// used when <c>VERBOSE_TRUNCATION_WARNINGS</c> is off); PostgreSQL gives SQLSTATE <c>22001</c>. SQLite keeps every text
    /// in a column without a length and never refuses one.
    /// </para>
    /// </remarks>
    public abstract bool IsTextTooLong(Exception exception);

    /// <summary>Determines whether the exception is the server refusing a number that does not fit its column.</summary>
    /// <param name="exception">The caught exception.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    /// <remarks>
    /// SQL Server reports error 8115 (arithmetic overflow) and PostgreSQL gives SQLSTATE <c>22003</c>. SQLite stores a
    /// number of any size in an untyped column and never refuses one.
    /// </remarks>
    public abstract bool IsNumberOutOfRange(Exception exception);

    /// <summary>
    /// Gets the longest text, in UTF-16 code units, that the actor, action and entity columns of the audit trail hold.
    /// </summary>
    /// <remarks>
    /// <see cref="int.MaxValue"/> where the columns hold text of any length. The audit trail shortens a longer label
    /// instead of failing the write (see <c>SqlText.Fit</c>): an entry that is refused is an entry that is lost.
    /// </remarks>
    public virtual int AuditLabelLimit => int.MaxValue;

    /// <summary>
    /// Gets the width of the narrow columns that hold a name the platform did not choose: the name of a tool a model called,
    /// the identifier the provider gave the call, the name of a span.
    /// </summary>
    /// <remarks>
    /// <see cref="int.MaxValue"/> where the columns hold text of any length. A name over the width is shortened
    /// (<c>SqlText.Fit</c>: its start and a digest of the whole), the same way wherever the store writes or looks it up, so
    /// the record of a run is not lost because a model called a tool by a name nobody registered.
    /// </remarks>
    public virtual int ForeignNameLimit => int.MaxValue;

    /// <summary>
    /// Gets the width of the columns that hold an identifier Tracon hands back to Microsoft Agent Framework: the id of a tool
    /// approval request, of a workflow request and its port, of a workflow checkpoint and its parent.
    /// </summary>
    /// <remarks>
    /// <see cref="int.MaxValue"/> where the columns hold text of any length. Unlike <see cref="AuditLabelLimit"/> and
    /// <see cref="ForeignNameLimit"/> this limit does not shorten: the framework finds the waiting call, request or
    /// checkpoint by the same id when it comes back, and a shortened id matches nothing. A store refuses a longer id with an
    /// <see cref="ArgumentException"/> before it writes (<c>SqlText.RequireWithin</c>); a lookup by a longer id finds nothing,
    /// the same answer every store gives.
    /// </remarks>
    public virtual int ExternalKeyLimit => int.MaxValue;

    /// <summary>
    /// Gets a value indicating whether this provider's upsert texts are more than one
    /// statement and therefore must run inside a transaction to be atomic.
    /// </summary>
    /// <remarks>
    /// <para>
    /// PostgreSQL and SQLite write an upsert as one <c>INSERT … ON CONFLICT</c>
    /// statement; the statement is atomic on its own, and a transaction around
    /// it only costs two round trips. SQL Server writes it as
    /// <c>UPDATE … WITH (UPDLOCK, SERIALIZABLE)</c> followed by
    /// <c>IF @@ROWCOUNT = 0 INSERT</c>. The range lock that keeps a second
    /// session out of the INSERT branch lives as long as the transaction around it; in
    /// autocommit each statement is its own transaction, so the lock ends with the
    /// UPDATE and two sessions writing a new key both insert.
    /// </para>
    /// <para>
    /// <see cref="SqlStoreContext.ExecuteUpsertAsync{T}"/> reads this value; a store
    /// never branches on the provider itself.
    /// </para>
    /// </remarks>
    public virtual bool UpsertRequiresTransaction => false;

    /// <summary>
    /// Gets a value indicating whether a store call that is one autocommit statement is sent again, whole, when the server
    /// picks it as a deadlock victim.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A victim's statement was rolled back whole, so sending it again is the same safe boundary as running a
    /// transaction again (<see cref="SqlStoreContext.ExecuteInTransactionAsync{T}"/>). It holds only where the statement
    /// is one unit: a batch whose earlier statements already committed is not repeated by this boundary (see
    /// <see cref="SqlStoreContext.ExecuteStatementAsync{T}"/>).
    /// </para>
    /// <para>
    /// <see langword="true"/> for SQL Server, where an event append, a read and a delete have met a deadlock victim's
    /// error with a transaction of another call (measured). PostgreSQL did not produce one in the same race, and SQLite
    /// reports a busy database after its own wait, which a repeat would multiply.
    /// </para>
    /// </remarks>
    public virtual bool RetriesStatementDeadlocks => false;

    /// <summary>
    /// Gets a value indicating whether an upsert that fails with a unique violation is sent again, once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// PostgreSQL's <c>INSERT … ON CONFLICT (a, b)</c> arbitrates on one index. Two statements that insert the same new
    /// record (the same identifier and the same name) can both pass the check of that index before either has written to
    /// it; the second then fails on the primary key (<c>23505</c>) when the first commits. The statement was never in
    /// conflict with a row it could have updated, it lost a race. Sent again, it finds the committed row through the
    /// arbiter and updates it, the answer of either serial order.
    /// </para>
    /// <para>
    /// A violation of a constraint the upsert does not arbitrate on (a second unique index) fails the same way the second
    /// time, and the second failure is the one the caller sees: the cost of that case is one more round trip.
    /// <see langword="true"/> for PostgreSQL; SQL Server serializes the update and the insert in one transaction, and SQLite
    /// has one writer at a time.
    /// </para>
    /// </remarks>
    public virtual bool RetriesUpsertUniqueViolation => false;

    /// <summary>
    /// Gets the condition that keeps the rows of the tenant bound as <c>@tenant_id</c>, for a statement the shared code builds
    /// outside the query set: a retention sweep, a data subject export or erasure, a store's own text.
    /// </summary>
    /// <param name="column">The tenant column, with its table alias when the predicate runs in a subquery.</param>
    /// <returns>A condition on <c>@tenant_id</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="column"/> is empty or white space.</exception>
    /// <remarks>
    /// <para>
    /// The text is the query set's (<see cref="SqlQueriesBase.TenantPredicate"/>), so every statement of this provider keeps
    /// a tenant with one condition. Where the column is compared with the rules of the database, two tenant names can be
    /// equal that differ in case or width, and a statement for one would reach the rows of the other. The stores never write
    /// a name outside the tenant alphabet, but a row from an earlier release or from a script can hold one. SQL Server's
    /// default collation does that; the other providers compare the characters.
    /// </para>
    /// </remarks>
    public string TenantPredicate(string column) => Queries.TenantPredicate(column);

    /// <summary>
    /// Gets a value indicating whether the database lets only one connection write at a time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SQLite holds one write lock for the whole database. While a transaction holds it, a
    /// write from a second connection waits for the lock until its command times out, also
    /// when both connections belong to the same process. PostgreSQL and SQL Server lock rows,
    /// so a second connection waits only for the rows the transaction touched.
    /// </para>
    /// <para>
    /// <see cref="SqlDataSubjectStore"/> reads this value to lend its erasure transaction to
    /// the audit write (<see cref="SqlStoreContext.LentTransaction"/>); a store never
    /// branches on the provider itself.
    /// </para>
    /// </remarks>
    public virtual bool SerializesWriters => false;

    /// <summary>
    /// Determines whether the exception comes from this provider treating a regular
    /// expression pushed down to the server as invalid.
    /// </summary>
    /// <param name="exception">The caught exception.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    /// <remarks>
    /// Only PostgreSQL uses the <c>~</c> operator as a prefilter (item A);
    /// the <see cref="System.Text.RegularExpressions.Regex"/> syntax of .NET is
    /// richer than the ARE syntax of PostgreSQL (named groups, for example). When
    /// such a pattern is sent to the server, <see cref="SqlAgentFileStore"/> detects
    /// it with this method and retries WITHOUT the prefilter; the final match is
    /// always done on the client with the .NET <c>Regex</c>, so the behaviour does
    /// not change. SQL Server and SQLite never take this path and always return
    /// <see langword="false"/>.
    /// </remarks>
    public abstract bool IsInvalidRegexError(Exception exception);

    // --- Provider-specific parameter typing ---

    /// <summary>Binds a JSON text to a parameter for a <c>json</c> column.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The JSON text; it can be <see langword="null"/>.</param>
    /// <remarks>
    /// On PostgreSQL the distinction between <c>json</c> and <c>jsonb</c> matters:
    /// <c>jsonb</c> reorders the object keys and breaks the polymorphic <c>$type</c>
    /// discriminator. On SQL Server both are <c>nvarchar(max)</c>
    /// and the order is preserved anyway; the distinction is inert there but
    /// <em>harmless</em> — the shared code uses a single contract.
    /// </remarks>
    public abstract void AddJson(DbCommand command, string name, string? value);

    /// <summary>Binds a JSON text to a parameter for a <c>jsonb</c> column.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The JSON text; it can be <see langword="null"/>.</param>
    public abstract void AddJsonb(DbCommand command, string name, string? value);

    /// <summary>Binds a text array to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="values">The array; it can be <see langword="null"/>.</param>
    public abstract void AddTextArray(DbCommand command, string name, IReadOnlyList<string>? values);

    /// <summary>Binds an identifier array to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="values">The array; it can be <see langword="null"/>.</param>
    public abstract void AddUuidArray(DbCommand command, string name, IReadOnlyList<Guid>? values);

    /// <summary>
    /// Binds the ceilings of a lease request as the parameters <see cref="SqlQueriesBase.LeaseJobWithTenantCaps"/> reads:
    /// one row for each handler key, with the number of its ceiling and the ceiling's size.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="ceilings">The handler keys with their ceilings (<see cref="JobTenantCapRules.Flatten"/>); not empty.</param>
    /// <remarks>
    /// PostgreSQL binds three arrays of the same length (<c>@cap_keys</c>, <c>@cap_groups</c>, <c>@cap_maxes</c>) and
    /// reads them with <c>UNNEST</c>. SQL Server and SQLite have no array parameter and bind one JSON text,
    /// <c>@cap_rows</c>, an array of <c>{"k": key, "g": ceiling, "m": size}</c> that <c>OPENJSON</c> and <c>json_each</c>
    /// open. The statement is the same shape for any number of ceilings; only the rows change.
    /// </remarks>
    public abstract void AddTenantCaps(DbCommand command, IReadOnlyList<JobTenantCapRules.KeyCeiling> ceilings);

    /// <summary>Writes the ceilings of a lease request as the JSON text the providers without array parameters read.</summary>
    /// <param name="ceilings">The handler keys with their ceilings.</param>
    /// <returns>An array of <c>{"k": key, "g": ceiling, "m": size}</c>.</returns>
    protected static string TenantCapRows(IReadOnlyList<JobTenantCapRules.KeyCeiling> ceilings)
    {
        ArgumentNullException.ThrowIfNull(ceilings);

        using var buffer = new MemoryStream();

        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();

            foreach (var ceiling in ceilings)
            {
                writer.WriteStartObject();
                writer.WriteString("k", SqlText.WithoutNul(ceiling.HandlerKey));
                writer.WriteNumber("g", ceiling.Group);
                writer.WriteNumber("m", ceiling.Max);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Binds a time interval to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The interval.</param>
    public abstract void AddInterval(DbCommand command, string name, TimeSpan value);

    /// <summary>Reads a text array column.</summary>
    /// <param name="reader">The reader.</param>
    /// <param name="ordinal">The column ordinal.</param>
    /// <returns>The array; an empty array when the column is <c>NULL</c>.</returns>
    public abstract IReadOnlyList<string> ReadTextArray(DbDataReader reader, int ordinal);

    /// <summary>Qualifies a bare table name with the schema/prefix rule of this provider.</summary>
    /// <param name="tableName">The table name without schema or prefix (for example <c>"sessions"</c>).</param>
    /// <returns>The qualified name, ready to embed into runnable SQL.</returns>
    /// <remarks>
    /// PostgreSQL and SQL Server use <c>{schema}.{table}</c> (with a dot); on SQLite
    /// the object names share a single namespace across the database, so the prefix
    /// is concatenated directly and there is NO dot. Provider-independent SQL
    /// generation such as <see cref="RetentionTargetRegistry"/> uses this.
    /// </remarks>
    public virtual string QualifyTable(string tableName) => Queries.QualifyTable(tableName);

    // --- Tenant id canonical form ---

    /// <summary>
    /// The query that lists the tables in the Tracon schema carrying a
    /// <c>tenant_id</c> column, one name per row.
    /// </summary>
    /// <remarks>
    /// Read from the server's catalog rather than from a list in the source:
    /// a hand-written list goes stale the first time a table is added, and the
    /// guard would then pass over the very table that broke.
    /// <see cref="SqlQueriesBase.ApplySchema"/> is applied to the text before
    /// it runs.
    /// </remarks>
    public abstract string TenantIdTableCatalogSql { get; }

    /// <summary>
    /// Turns a name returned by <see cref="TenantIdTableCatalogSql"/> into the
    /// form a <c>FROM</c> clause accepts.
    /// </summary>
    /// <param name="tableName">The name as the catalog reported it.</param>
    /// <returns>The qualified name.</returns>
    /// <remarks>
    /// Separate from <see cref="QualifyTable"/> because the two inputs are
    /// not the same. On PostgreSQL and SQL Server the catalog reports the bare
    /// table name and the schema still has to be prefixed. On SQLite the
    /// "schema" is a name prefix that is already part of what the catalog
    /// reports, so prefixing again would name a table that does not exist.
    /// </remarks>
    public virtual string QualifyCatalogTable(string tableName) => QualifyTable(tableName);

    /// <summary>
    /// The predicate that matches a row whose <c>tenant_id</c> is not canonical: it holds a character other than a
    /// lower-case ASCII letter, a digit, <c>_</c>, <c>.</c> or <c>-</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every dialect states the comparison by code point, never by the collation of the database. Under
    /// SQL Server's case-INsensitive default collation <c>tenant_id &lt;&gt; lower(tenant_id)</c> is always false
    /// - the comparison itself ignores the difference it is meant to find - and the guard would report a clean
    /// database while the offending rows sit in it. The same holds for the range <c>a-z</c>: under a collation
    /// that folds case or accents it would admit a capital letter or a composed one. One expression covers a
    /// capital letter and a character outside the tenant alphabet, since neither belongs to the lower-case set.
    /// </para>
    /// <para>
    /// A row of <c>retention_policies</c> whose <c>tenant_id</c> is <c>*</c> is the default policy of every tenant and
    /// is not a finding; the guard adds that exception for that table alone.
    /// </para>
    /// </remarks>
    public abstract string NonCanonicalTenantIdPredicate { get; }

    /// <summary>
    /// A predicate over <c>tenant_id</c> that is true for every value except the <c>*</c> of the default retention
    /// policy.
    /// </summary>
    /// <remarks>
    /// Compared by code point for the reason <see cref="NonCanonicalTenantIdPredicate"/> is: under a collation that
    /// folds the width of a character, a full-width asterisk is equal to <c>*</c>, and a row that holds it would pass
    /// for the default policy it is not.
    /// </remarks>
    public virtual string NotTheDefaultPolicyTenantPredicate => $"tenant_id <> '{RetentionPolicyTenant.AllTenants}'";

    // --- Retention: data plane batch queries ---

    /// <summary>
    /// Builds the SQL text that returns the number of rows in a target matching
    /// <paramref name="wherePredicate"/>.
    /// </summary>
    /// <param name="table">The schema-prefixed table name.</param>
    /// <param name="wherePredicate">The SQL condition that refers to <c>@cutoff</c>.</param>
    /// <returns>Runnable SQL. Single parameter: <c>@cutoff</c>.</returns>
    /// <remarks>
    /// This one is identical across the providers (just <c>COUNT(*)</c>); it still
    /// goes through the dialect, because the text produced by
    /// <see cref="RetentionTargetRegistry"/> is provider-INDEPENDENT and under
    /// the no-surprises rule, the dialect is the single gateway for all SQL text.
    /// </remarks>
    public abstract string BuildRetentionCountSql(string table, string wherePredicate);

    /// <summary>
    /// Builds the SQL text that reads one batch of rows matching
    /// <paramref name="wherePredicate"/> (in order to archive them). It does not
    /// delete.
    /// </summary>
    /// <param name="table">The schema-prefixed table name.</param>
    /// <param name="wherePredicate">The SQL condition that refers to <c>@cutoff</c>.</param>
    /// <param name="orderColumn">The ordering column used for determinism.</param>
    /// <param name="columns">The select list: <c>*</c>, or the columns of a table the driver cannot read whole.</param>
    /// <returns>Runnable SQL. Parameters: <c>@cutoff</c>, <c>@batchSize</c>.</returns>
    public abstract string BuildRetentionArchiveSelectSql(string table, string wherePredicate, string orderColumn, string columns);

    /// <summary>
    /// Builds the SQL text that deletes one batch of rows matching
    /// <paramref name="wherePredicate"/>. It is NOT a single bulk <c>DELETE</c>.
    /// </summary>
    /// <param name="table">The schema-prefixed table name.</param>
    /// <param name="wherePredicate">The SQL condition that refers to <c>@cutoff</c>.</param>
    /// <returns>Runnable SQL. Parameters: <c>@cutoff</c>, <c>@batchSize</c>.</returns>
    /// <remarks>
    /// The three providers use three different techniques: PostgreSQL a <c>ctid</c>
    /// subquery, SQL Server <c>DELETE TOP (n)</c>, SQLite a <c>rowid</c> subquery.
    /// None of them guarantees that the rows are deleted in a particular order — the
    /// order of the batch does not matter, only its size does.
    /// </remarks>
    public abstract string BuildRetentionDeleteBatchSql(string table, string wherePredicate);

    /// <summary>
    /// Builds the SQL text that reads the given columns of one batch of rows
    /// matching <paramref name="wherePredicate"/>. It does not delete.
    /// </summary>
    /// <param name="table">The schema-prefixed table name.</param>
    /// <param name="columns">The column list to read.</param>
    /// <param name="wherePredicate">The SQL condition that refers to <c>@cutoff</c>.</param>
    /// <returns>Runnable SQL. Parameters: <c>@cutoff</c>, <c>@batchSize</c>.</returns>
    /// <remarks>
    /// The read half of a delete that must do work outside the database BEFORE
    /// the rows go (an attachment's external content). There is NO ordering, the
    /// same as <see cref="BuildRetentionDeleteBatchSql"/>: a row the caller
    /// keeps does not always come first, so it cannot fill every batch.
    /// </remarks>
    public abstract string BuildRetentionSelectBatchSql(string table, string columns, string wherePredicate);

    /// <summary>
    /// Builds the SQL text that deletes the rows matching
    /// <paramref name="wherePredicate"/> whose key is one of
    /// <paramref name="rowCount"/> given keys.
    /// </summary>
    /// <param name="table">The schema-prefixed table name.</param>
    /// <param name="wherePredicate">The SQL condition that refers to <c>@cutoff</c>.</param>
    /// <param name="keyColumns">The target's key columns, unquoted.</param>
    /// <param name="rowCount">The number of keys; at least 1.</param>
    /// <returns>
    /// Runnable SQL. Parameters: <c>@cutoff</c> and, for each row and key column,
    /// the name <see cref="RetentionKeyParameterName"/> gives.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The delete half of the archive mode: the rows it deletes are the rows
    /// that were archived, so their keys are listed instead of a batch size. The condition is checked again, and a row that stopped matching
    /// after it was read stays.
    /// </para>
    /// <para>
    /// A one-column key is an <c>IN</c> list. A composite key is an <c>OR</c> of
    /// equalities, because SQL Server has no row-value <c>IN</c>. The same text
    /// runs on every provider; only <see cref="QuoteIdentifier"/> differs.
    /// </para>
    /// </remarks>
    public virtual string BuildRetentionDeleteKeysSql(
        string table,
        string wherePredicate,
        IReadOnlyList<string> keyColumns,
        int rowCount)
    {
        ArgumentNullException.ThrowIfNull(keyColumns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowCount);

        if (keyColumns.Count == 0)
        {
            throw new ArgumentException("A retention target needs at least one key column.", nameof(keyColumns));
        }

        var columns = keyColumns.Select(column => $"{table}.{QuoteIdentifier(column)}").ToArray();
        var keys = new StringBuilder();

        if (columns.Length == 1)
        {
            keys.Append(columns[0]).Append(" IN (");

            for (var row = 0; row < rowCount; row++)
            {
                keys.Append(row == 0 ? "@" : ", @").Append(RetentionKeyParameterName(row, 0));
            }

            keys.Append(')');
        }
        else
        {
            for (var row = 0; row < rowCount; row++)
            {
                keys.Append(row == 0 ? "(" : " OR (");

                for (var column = 0; column < columns.Length; column++)
                {
                    keys.Append(column == 0 ? string.Empty : " AND ")
                        .Append(columns[column])
                        .Append(" = @")
                        .Append(RetentionKeyParameterName(row, column));
                }

                keys.Append(')');
            }
        }

        return $"DELETE FROM {table} WHERE ({wherePredicate}) AND ({keys});";
    }

    /// <summary>
    /// Gets the parameter name, without the leading <c>@</c>, that
    /// <see cref="BuildRetentionDeleteKeysSql"/> uses for one key column of one row.
    /// </summary>
    /// <param name="row">The row's position in the key list.</param>
    /// <param name="column">The column's position in the key.</param>
    /// <returns>The parameter name.</returns>
    public static string RetentionKeyParameterName(int row, int column)
        => string.Create(CultureInfo.InvariantCulture, $"key_{row}_{column}");

    /// <summary>Quotes a column name so that a reserved word (<c>key</c>) is safe to use.</summary>
    /// <param name="name">The unquoted name.</param>
    /// <returns>The quoted name. PostgreSQL and SQLite use double quotes.</returns>
    public virtual string QuoteIdentifier(string name) => $"\"{name}\"";

    /// <summary>
    /// Builds the SQL text that returns the value of the ordering expression for the
    /// Nth row counted from the newest (<c>MaxRows</c>).
    /// </summary>
    /// <param name="table">The schema-prefixed table name.</param>
    /// <param name="orderExpression">
    /// The SQL expression used for counting and ordering (see the
    /// <c>RowLimitOrderExpression</c> produced by
    /// <see cref="RetentionTargetRegistry.Resolve"/>). NULL values are filtered out.
    /// </param>
    /// <param name="extraPredicate">
    /// An additional condition such as the tenant filter; when it is
    /// <see langword="null"/> the query runs over all rows.
    /// </param>
    /// <returns>Runnable SQL. Parameters: <c>@n</c> (bigint) and, when present, <c>@tenant_id</c>.</returns>
    /// <remarks>
    /// The caller feeds the single returned value straight into the other three
    /// templates (count/read/delete) as <c>@cutoff</c> — volume-based trimming uses
    /// THE SAME batch mechanism as age-based deletion.
    /// </remarks>
    public abstract string BuildRetentionFindNthRowCutoffSql(string table, string orderExpression, string? extraPredicate);

    /// <summary>
    /// Converts the given condition into a fragment that can be appended with <c>AND</c>.
    /// </summary>
    /// <param name="predicate">The additional condition; when it is empty nothing is appended.</param>
    /// <returns>An empty string or <c>" AND (condition)"</c>.</returns>
    protected static string AndAlso(string? predicate)
        => string.IsNullOrWhiteSpace(predicate) ? string.Empty : $" AND ({predicate})";

    /// <summary>
    /// Combines two conditions with <c>AND</c>.
    /// </summary>
    /// <param name="predicate">The required condition.</param>
    /// <param name="extraPredicate">The additional condition; it can be empty.</param>
    /// <returns>The combined condition.</returns>
    public static string Combine(string predicate, string? extraPredicate)
        => string.IsNullOrWhiteSpace(extraPredicate) ? predicate : $"({predicate}) AND ({extraPredicate})";

    // --- Data subject export/erasure ---

    /// <summary>
    /// Builds a fragment that is true when <paramref name="column"/>'s value is one
    /// of the values bound to the array parameter <paramref name="paramName"/>
    /// (bound with <see cref="AddTextArray"/> or <see cref="AddUuidArray"/>).
    /// </summary>
    /// <param name="column">The column to test, already schema-qualified if needed.</param>
    /// <param name="paramName">The array parameter's name, WITHOUT the leading <c>@</c>.</param>
    /// <returns>A boolean SQL fragment, safe to combine with <c>AND</c>/<c>OR</c>.</returns>
    /// <remarks>
    /// PostgreSQL has a native array type and uses <c>= ANY(@array)</c>; SQL Server
    /// and SQLite receive the array as JSON text and test membership with
    /// <c>OPENJSON</c>/<c>json_each</c> — the mirror image of the <c>= ANY(events)</c>
    /// pattern already used elsewhere (matching a stored JSON array against one
    /// scalar parameter), with which value is the array and which is scalar swapped.
    /// </remarks>
    public abstract string ArrayContains(string column, string paramName);

    /// <summary>
    /// Builds the condition that holds when the JSON label map in <paramref name="column"/> satisfies one label filter
    /// (<see cref="RunLabelFilter"/>).
    /// </summary>
    /// <param name="column">The labels column, already qualified with its table alias.</param>
    /// <param name="index">The position of the filter in its query. It names the parameters, so two filters never share one.</param>
    /// <param name="valueCount">How many values the filter lists; <c>0</c> asks only for the key.</param>
    /// <returns>A boolean SQL fragment, safe to combine with <c>AND</c>.</returns>
    /// <remarks>
    /// <para>
    /// The condition reads the parameters <see cref="AddLabelFilter"/> binds for the same <paramref name="index"/>. The key
    /// and the values always travel as parameters and never become part of the text, so a key with a quote, a dot or a
    /// dollar sign in it needs no escaping and cannot change the statement.
    /// </para>
    /// <para>
    /// The text depends only on <paramref name="valueCount"/>, so one statement text exists for each number of values.
    /// </para>
    /// <para>
    /// PostgreSQL writes the condition so that the GIN index on the labels column answers it; SQL Server and SQLite have
    /// no index on the labels and read the map with <c>OPENJSON</c>/<c>json_each</c>.
    /// </para>
    /// </remarks>
    public abstract string LabelFilterCondition(string column, int index, int valueCount);

    /// <summary>Binds the parameters <see cref="LabelFilterCondition"/> reads.</summary>
    /// <param name="command">The command.</param>
    /// <param name="index">The position of the filter in its query; the same number given to <see cref="LabelFilterCondition"/>.</param>
    /// <param name="key">The label key.</param>
    /// <param name="values">The values the key may have, or <see langword="null"/> or empty to ask only for the key.</param>
    public abstract void AddLabelFilter(DbCommand command, int index, string key, IReadOnlyList<string>? values);

    /// <summary>
    /// Builds the SQL text that reads the given columns of the rows matching
    /// <paramref name="wherePredicate"/>
    /// .
    /// </summary>
    /// <param name="table">The schema-prefixed table name.</param>
    /// <param name="columns">The column list (<c>"*"</c> for every column; see <see cref="DataSubjectTargetRegistry"/>).</param>
    /// <param name="wherePredicate">The <c>WHERE</c> condition.</param>
    /// <returns>Runnable SQL.</returns>
    /// <remarks>
    /// Identical across all three providers — there is no provider-specific
    /// batching or cursor concern here, unlike the retention read,
    /// because an export runs once for one data subject, not batch by batch over
    /// an entire table. It still passes through the dialect so every runnable SQL
    /// string has the same single gateway.
    /// </remarks>
    public virtual string BuildDataSubjectSelectSql(string table, string columns, string wherePredicate)
        => $"SELECT {columns} FROM {table} WHERE {wherePredicate};";

    /// <summary>Builds the SQL text that deletes every row matching <paramref name="wherePredicate"/>.</summary>
    /// <param name="table">The schema-prefixed table name.</param>
    /// <param name="wherePredicate">The <c>WHERE</c> condition.</param>
    /// <returns>Runnable SQL.</returns>
    /// <remarks>
    /// A single unbounded <c>DELETE</c>: a data subject's own rows are never large
    /// enough to need retention's batch loop.
    /// </remarks>
    public virtual string BuildDataSubjectDeleteSql(string table, string wherePredicate)
        => $"DELETE FROM {table} WHERE {wherePredicate};";

    /// <summary>
    /// Builds the SQL text that deletes every row matching
    /// <paramref name="wherePredicate"/> and returns one column of each deleted row.
    /// </summary>
    /// <param name="table">The schema-prefixed table name.</param>
    /// <param name="wherePredicate">The <c>WHERE</c> condition.</param>
    /// <param name="returnedColumn">The column to return, one row per deleted row.</param>
    /// <returns>Runnable SQL.</returns>
    /// <remarks>
    /// The delete and the read are one statement, so a row that appears between
    /// a separate read and the delete cannot be deleted without being returned.
    /// PostgreSQL and SQLite use <c>RETURNING</c>; SQL Server overrides this
    /// with <c>OUTPUT deleted.column</c>.
    /// </remarks>
    public virtual string BuildDataSubjectDeleteReturningSql(string table, string wherePredicate, string returnedColumn)
        => $"DELETE FROM {table} WHERE {wherePredicate} RETURNING {returnedColumn};";

    // --- Common typings (overridden in a derived type when needed) ---

    /// <summary>Binds a timestamp to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The timestamp; it can be <see langword="null"/>.</param>
    /// <remarks>
    /// The value is always converted to UTC before it is written. PostgreSQL expects
    /// a <see cref="DateTime"/> (<c>Kind = Utc</c>) for <c>timestamptz</c>; SQL
    /// Server takes a <see cref="DateTimeOffset"/> for <c>datetimeoffset</c>. The
    /// conversion lives in the derived types.
    /// </remarks>
    public abstract void AddTimestamp(DbCommand command, string name, DateTimeOffset? value);

    /// <summary>
    /// The longest duration a lease statement is handed, in milliseconds: a little over 68 years, which is as far as
    /// SQL Server's <c>DATEADD</c> reaches in whole seconds. The stores refuse a duration outside the range before
    /// they build a statement (<see cref="LeaseTimeRange"/>), so this cut is no longer how a duration is checked: it is
    /// the last defence of a caller that reaches the dialect without going through a store, so that a duration too long
    /// for the database never fails there with an arithmetic overflow.
    /// </summary>
    protected const long MaxLeaseMilliseconds = LeaseTimeRange.MaximumMilliseconds;

    /// <summary>
    /// Binds what a lease statement needs to know about time to take a lease of <paramref name="duration"/> from now:
    /// the instant it ends (<c>lease_until</c>) and, where the statement stamps it, the current time.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="clock">The application clock; a provider that reads the database server's clock does not use it.</param>
    /// <param name="duration">How long the lease lasts.</param>
    /// <remarks>
    /// <para>
    /// The default binds the duration in whole milliseconds as <c>lease_until_ms</c> and nothing else: the statement
    /// reads the database server's clock itself (<see cref="SqlQueriesBase"/> says how), so every node that shares the
    /// database decides on the same time. A provider whose statements take the instants as parameters (SQLite)
    /// overrides this together with the query texts.
    /// </para>
    /// </remarks>
    public virtual void AddLeaseWindow(DbCommand command, TimeProvider clock, TimeSpan duration)
        => AddLeaseInstant(command, "lease_until", clock, duration);

    /// <summary>
    /// Binds the time a statement stamps when it reads the lease clock as a parameter (<c>now</c>), for a statement that
    /// takes no duration (a run's heartbeat).
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="clock">The application clock; a provider that reads the database server's clock does not use it.</param>
    /// <remarks>The default binds nothing: the statement reads the database server's clock itself. See <see cref="AddLeaseWindow"/>.</remarks>
    public virtual void AddLeaseNow(DbCommand command, TimeProvider clock)
    {
    }

    /// <summary>
    /// Binds the thresholds the claim of orphaned runs compares a run's last sign of life with: <c>stale_before</c> for a run
    /// that has a heartbeat, and where a run that never beat is aged by its start time, the one for that time.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="clock">The application clock; a provider that reads the database server's clock does not use it.</param>
    /// <param name="staleAfter">How long a run may go without a sign of life.</param>
    /// <remarks>
    /// The default binds <c>stale_before</c> as <see cref="AddLeaseInstant"/> does. See <see cref="AddLeaseWindow"/>.
    /// </remarks>
    public virtual void AddOrphanThreshold(DbCommand command, TimeProvider clock, TimeSpan staleAfter)
        => AddLeaseInstant(command, "stale_before", clock, -staleAfter);

    /// <summary>
    /// Binds the instant that lies <paramref name="after"/> from now on the lease clock, for a statement that writes it
    /// (a lease renewal, the end of a retry delay).
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The name the statement refers to the instant by, without the <c>@</c>.</param>
    /// <param name="clock">The application clock; a provider that reads the database server's clock does not use it.</param>
    /// <param name="after">The distance from now; <see langword="null"/> binds <c>NULL</c> (no instant).</param>
    /// <remarks>See <see cref="AddLeaseWindow"/>; this one binds <c>&lt;name&gt;_ms</c>.</remarks>
    public virtual void AddLeaseInstant(DbCommand command, string name, TimeProvider clock, TimeSpan? after)
        => AddInt64(
            command,
            $"{name}_ms",
            after is { } distance ? (long)Math.Clamp(distance.TotalMilliseconds, -MaxLeaseMilliseconds, MaxLeaseMilliseconds) : null);

    /// <summary>Binds a nullable text to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; it can be <see langword="null"/>.</param>
    public virtual void AddText(DbCommand command, string name, string? value)
        => AddTyped(command, name, DbType.String, value);

    /// <summary>Binds a nullable identifier to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; it can be <see langword="null"/>.</param>
    public virtual void AddUuid(DbCommand command, string name, Guid? value)
        => AddTyped(command, name, DbType.Guid, value);

    /// <summary>Binds a nullable <c>smallint</c> value to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; it can be <see langword="null"/>.</param>
    public virtual void AddInt16(DbCommand command, string name, short? value)
        => AddTyped(command, name, DbType.Int16, value);

    /// <summary>Binds a nullable <c>integer</c> value to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; it can be <see langword="null"/>.</param>
    public virtual void AddInt32(DbCommand command, string name, int? value)
        => AddTyped(command, name, DbType.Int32, value);

    /// <summary>Binds a nullable <c>bigint</c> value to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; it can be <see langword="null"/>.</param>
    public virtual void AddInt64(DbCommand command, string name, long? value)
        => AddTyped(command, name, DbType.Int64, value);

    /// <summary>Binds a nullable double-precision value to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; it can be <see langword="null"/>.</param>
    /// <remarks>
    /// For a measured quantity that is not money. Money uses
    /// <see cref="AddDecimal"/>: SQL Server needs an explicit precision/scale
    /// there, and a binary float would round it.
    /// </remarks>
    public virtual void AddDouble(DbCommand command, string name, double? value)
        => AddTyped(command, name, DbType.Double, value);

    /// <summary>Binds a nullable decimal value to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; it can be <see langword="null"/>.</param>
    public virtual void AddDecimal(DbCommand command, string name, decimal? value)
        => AddTyped(command, name, DbType.Decimal, value);

    /// <summary>Binds nullable binary data to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; it can be <see langword="null"/>.</param>
    public virtual void AddBinary(DbCommand command, string name, byte[]? value)
        => AddTyped(command, name, DbType.Binary, value);

    /// <summary>Binds a boolean value to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value.</param>
    public virtual void AddBoolean(DbCommand command, string name, bool value)
        => AddTyped(command, name, DbType.Boolean, value);

    /// <summary>Binds a nullable boolean value to a parameter.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; it can be <see langword="null"/>.</param>
    /// <remarks>
    /// It is for a three-state field ("yes" / "no" / "unknown"). Do not confuse it
    /// with <c>AddBoolean</c>: there a <see langword="null"/> cannot be written and
    /// missing information would silently become <see langword="false"/>.
    /// </remarks>
    public virtual void AddNullableBoolean(DbCommand command, string name, bool? value)
        => AddTyped(command, name, DbType.Boolean, value);

    /// <summary>
    /// Adds a parameter with the given type.
    /// </summary>
    /// <param name="command">
    /// The command.
    /// </param>
    /// <param name="name">
    /// The parameter name.
    /// </param>
    /// <param name="type">
    /// The parameter type.
    /// </param>
    /// <param name="value">
    /// The value; when it is <see langword="null"/>, <see cref="DBNull"/> is written.
    /// </param>
    /// <returns>
    /// The added parameter.
    /// </returns>
    /// <remarks>
    /// Optional filter parameters (the <c>@p IS NULL OR col = @p</c> pattern) must
    /// <strong>always</strong> be typed explicitly. When an untyped <c>NULL</c> is
    /// sent, PostgreSQL cannot infer the type and gives <c>42P08</c>; the error appears
    /// at run time only.
    /// </remarks>
    protected static DbParameter AddTyped(DbCommand command, string name, DbType type, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = (value is string text ? SqlText.WithoutNul(text) : value) ?? DBNull.Value;
        command.Parameters.Add(parameter);

        return parameter;
    }
}
