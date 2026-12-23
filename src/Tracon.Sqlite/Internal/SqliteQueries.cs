namespace Tracon;

/// <summary>
/// The SQLite text of the <see cref="SqlQueriesBase"/> surface.
/// </summary>
/// <remarks>
/// <para>
/// Query <em>names</em> and the column order they return are identical to
/// PostgreSQL; the shared store code does not distinguish the two providers
/// either. The differences are only in the text itself.
/// </para>
/// <para>
/// SQLite has no schema concept; <see cref="SqlQueriesBase.Schema"/> here
/// carries a validated TABLE PREFIX (default <c>tracon_</c>) and is
/// prepended directly to the table name — there is NO dot
/// (not <c>{Schema}.table</c>, but <c>{Schema}table</c>).
/// </para>
/// <para>Translation rules applied (measured):</para>
/// <list type="bullet">
///   <item><description>
///     <strong>Upserts follow the SAME pattern as PostgreSQL:</strong>
///     <c>INSERT ... ON CONFLICT (cols) DO UPDATE ... RETURNING</c>. SQLite 3.35+
///     supports this in a single statement, with IDENTICAL semantics to
///     PostgreSQL's <c>ON CONFLICT ... RETURNING</c> — SQL Server's two-branch
///     <c>UPDATE ... OUTPUT</c> + <c>IF @@ROWCOUNT = 0 INSERT ... OUTPUT</c>
///     pattern is NOT NEEDED here. Expressions like <c>COALESCE(col, '')</c>
///     in the <c>ON CONFLICT</c> target also behave like PostgreSQL: SQLite's
///     unique constraint treats NULLs as DISTINCT from each other, same as
///     PostgreSQL (the opposite of SQL Server, so that rule does not apply to
///     SQLite).
///   </description></item>
///   <item><description>
///     <c>COUNT(*) FILTER (WHERE p)</c> works DIRECTLY in SQLite (3.30+);
///     SQL Server's <c>COALESCE(SUM(CASE...))</c> conversion is NOT NEEDED.
///   </description></item>
///   <item><description>
///     <c>LEFT JOIN LATERAL ... ON TRUE</c> DOES NOT EXIST in SQLite (tried:
///     "near SELECT: syntax error"). Tree aggregates (<c>SelectRun</c>,
///     <c>SelectRuns</c>) are written as separate CORRELATED SCALAR SUBQUERIES
///     in the SELECT list; each carries its own <c>WHERE</c> condition.
///   </description></item>
///   <item><description>
///     There is no <c>generate_series</c>; a recursive CTE is used instead
///     (same pattern as SQL Server). <c>strftime(format, x)</c> is used instead
///     of <c>date_trunc(@unit, x)</c>; since timestamps are already
///     <c>yyyy-MM-ddTHH:mm:ss.fffffffZ</c> text, <c>strftime</c> works directly.
///   </description></item>
///   <item><description>
///     <c>EXTRACT(EPOCH FROM (a-b)) * 1000</c> -> <c>(julianday(a) - julianday(b)) * 86400000.0</c>.
///   </description></item>
///   <item><description>
///     <c>UNNEST(@ids, @inputs) WITH ORDINALITY</c> -> two <c>json_each()</c>
///     calls joined on <c>key</c> (0-based index).
///   </description></item>
///   <item><description>
///     <c>= ANY(array)</c> -> <c>EXISTS (SELECT 1 FROM json_each(array) WHERE value = @p)</c>.
///   </description></item>
///   <item><description>
///     <c>FOR UPDATE SKIP LOCKED</c> is NOT NEEDED: SQLite is a single writer,
///     only one write operation runs at a time. A plain
///     <c>WHERE id = (SELECT ... LIMIT 1)</c> subquery gives the same result.
///   </description></item>
///   <item><description>
///     <c>LEAST</c>/<c>GREATEST</c> could be met by SQLite's multi-argument
///     <c>min()</c>/<c>max()</c>, BUT the NULL behavior is REVERSED: SQLite's
///     <c>max(a,b)</c> returns NULL if any argument is NULL (tried), while
///     PostgreSQL's <c>GREATEST</c> SKIPS NULLs. This is why a <c>CASE</c>
///     chain is used, same as on SQL Server.
///   </description></item>
///   <item><description>
///     A data-modifying CTE (<c>WITH updated AS (UPDATE ... RETURNING) UPDATE ...</c>)
///     DOES NOT EXIST in SQLite (tried: "near UPDATE: syntax error", same limit
///     as SQL Server). <c>ReportJobItem</c> is split into two separate
///     statements; the second uses SQLite's <c>changes()</c> function — this
///     function returns the number of rows affected by the MOST RECENTLY
///     completed INSERT/UPDATE/DELETE on the SAME connection. It naturally
///     preserves idempotency: if the first UPDATE affects 0 rows (item already
///     reported), <c>changes()</c> returns zero.
///   </description></item>
///   <item><description>
///     Pagination <c>LIMIT @take OFFSET @skip</c> is IDENTICAL to PostgreSQL;
///     SQL Server's <c>@take = 0</c> trap (FETCH errors) DOES NOT EXIST here —
///     SQLite's <c>LIMIT 0</c> returns an empty list, like PostgreSQL.
///   </description></item>
/// </list>
/// </remarks>
internal sealed partial class SqliteQueries : SqlQueriesBase
{
    /// <inheritdoc />
    /// <remarks>SQLite has no schema; the prefix is concatenated directly, with no dot.</remarks>
    protected override string Table(string name) => $"{Schema}{name}";

    /// <inheritdoc />
    /// <remarks>
    /// One call over every addend, not <c>COALESCE(SUM(a), 0) + COALESCE(SUM(b), 0)</c>: SQLite adds a TEXT decimal as a
    /// binary double, in <c>SUM</c> and in <c>+</c> alike, so the sum of three exact amounts came back as
    /// <c>6865.1708977361004</c>. The connection's <c>tracon_decimal_sum</c> adds them as <see cref="decimal"/>. An empty set
    /// is <c>'0'</c>, as <c>COALESCE(SUM(...), 0)</c> was; the <c>CASE</c> around the call keeps "nothing priced" as NULL.
    /// </remarks>
    protected override string CostTotal(string? alias = null)
    {
        var prefix = alias is null ? string.Empty : $"{alias}.";

        return $"COALESCE({SqliteDecimalFunctions.SumName}({string.Join(", ", CostAddends.Select(addend => prefix + addend))}), '0')";
    }

    /// <summary>The exact sum of one money column over the current aggregate; NULL when there is nothing to add, as <c>SUM</c> is.</summary>
    /// <param name="column">The column, alias included.</param>
    /// <returns>The aggregate call.</returns>
    private static string ExactSum(string column) => $"{SqliteDecimalFunctions.SumName}({column})";

    /// <inheritdoc />
    /// <remarks>
    /// The parameter the store binds from the application clock. A SQLite file is used by one process
    /// (<c>StateSharing.AcrossProcesses</c> is false), so the lease statements have no second node to disagree with
    /// and keep the clock the store was given. This is the wall clock: it stamps what is promised on the calendar
    /// (<c>scheduled_for</c>, <c>started_at</c>, a heartbeat). The end of a lease is a span of time, so a statement
    /// compares <c>lease_until</c> and <c>expires_at</c> with <c>@lease_now</c>, which the store binds from a reading a
    /// step of the wall clock does not move (see <c>SqliteDialect.AddLeaseWindow</c>).
    /// </remarks>
    protected override string LeaseNow => "@now";

    /// <inheritdoc />
    /// <remarks>The instant itself, bound by <c>SqliteDialect.AddLeaseInstant</c> under the name asked for.</remarks>
    protected override string LeaseInstant(string name) => $"@{name}";

    /// <summary>
    /// The upsert of a run's start. With <paramref name="onlyIfQueued"/> it is the write that moves a run out of the queue
    /// (<see cref="SqlQueriesBase.PromoteQueuedRun"/>): a row that exists and does not read Queued is left as it is, because the
    /// job of a run that waited for a slot can be cancelled on another instance meanwhile, and that instance closes the row.
    /// The statement returns no row then, which is how the caller learns it wrote nothing. The text of the ordinary start is
    /// the one without the guard, so it binds nothing the guard needs.
    /// </summary>
    private string InsertRunText(bool onlyIfQueued)
    {
        // A row never changes hands: an id another tenant's run holds is left as it is, and the statement returns no row. A
        // cancelled row is left as it is too, unless its job continues it: a cancel that lands before the start stays.
        var guard = onlyIfQueued
            ? "\nWHERE tenant_id = excluded.tenant_id AND status = @status_queued"
            : $"\nWHERE tenant_id = excluded.tenant_id AND {RunOpensToAStart()}";

        return $"""
            INSERT INTO {Schema}runs (id, tenant_id, agent_name, session_id, model_id, model_provider, status, started_at, is_streaming, event_count,
                                       parent_run_id, root_run_id, depth, kind, workflow_name, agent_version, experiment_id, variant,
                                       replay_of_run_id, user_id, labels, continued_from_run_id, culture)
            VALUES (@id, @tenant_id, @agent_name, @session_id, @model_id, @model_provider, @status, @started_at, @is_streaming, 0,
                    @parent_run_id, @root_run_id, @depth, @kind, @workflow_name, @agent_version, @experiment_id, @variant,
                    @replay_of_run_id, @user_id, @labels, @continued_from_run_id, @culture)
            ON CONFLICT (id) DO UPDATE SET
                tenant_id     = excluded.tenant_id,
                agent_name    = excluded.agent_name,
                session_id    = excluded.session_id,
                model_id      = excluded.model_id,
                model_provider = excluded.model_provider,
                status        = excluded.status,
                started_at    = excluded.started_at,
                completed_at  = NULL,
                error_type    = NULL,
                error_message = NULL,
                error_class   = NULL,
                error_fingerprint = NULL,
                is_streaming  = excluded.is_streaming,
                parent_run_id = excluded.parent_run_id,
                root_run_id   = excluded.root_run_id,
                depth         = excluded.depth,
                kind          = excluded.kind,
                workflow_name = excluded.workflow_name,
                agent_version = excluded.agent_version,
                experiment_id = excluded.experiment_id,
                variant       = excluded.variant,
                replay_of_run_id = excluded.replay_of_run_id,
                -- COALESCE for the same reason as the attribution below. The
                -- party that opens a continuation writes the row with the link; the
                -- engine that runs it writes it again and does not know the link.
                continued_from_run_id = COALESCE(excluded.continued_from_run_id, continued_from_run_id),
                -- COALESCE for the same reason: the queued row holds the requested culture, and a later write of the same
                -- run that carries none keeps it.
                culture       = COALESCE(excluded.culture, culture),
                -- 🚨 COALESCE, not a plain overwrite. This is an UPSERT:
                -- a queued run's placeholder row is written during the HTTP
                -- request, where the user IS known, and rewritten later by the
                -- background worker, where it is NOT (an HTTP-bound
                -- IRunAttributionContext has no request to read). A plain
                -- overwrite would ERASE the attribution the first write got
                -- right. Attribution never legitimately goes from set back to
                -- unset for the same run, so preserving is always correct.
                user_id       = COALESCE(excluded.user_id, user_id),
                labels        = COALESCE(excluded.labels, labels){guard}
            RETURNING user_id, labels, agent_name, session_id, model_id, model_provider, workflow_name, variant, started_at, continued_from_run_id, culture;
            """;
    }

    /// <summary>Creates a new query set.</summary>
    /// <param name="tablePrefix">The table prefix to validate.</param>
    /// <exception cref="TraconException">The prefix is not a valid identifier.</exception>
    public SqliteQueries(string tablePrefix)
        : base(tablePrefix)
    {
        InitCatalogAndSessionsQueries();
        InitRunsQueries();
        InitExperimentsAndWorkflowsQueries();
        InitSchedulingAndEvalsQueries();
        InitGovernanceAndScoresQueries();
        InitProviderFilesQueries();
    }
}
