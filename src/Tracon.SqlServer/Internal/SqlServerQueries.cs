namespace Tracon;

/// <summary>
/// Holds the SQL Server (T-SQL) text for the <see cref="SqlQueriesBase"/> surface.
/// </summary>
/// <remarks>
/// <para>
/// Query <em>names</em> and the column order they return are identical to
/// PostgreSQL; the shared store code cannot tell the two apart. The
/// differences live only inside the text.
/// </para>
/// <para>Translation rules applied:</para>
/// <list type="bullet">
/// <item><description>
/// <strong><c>MERGE</c> IS NOT USED.</strong> The statement has known
/// concurrency and correctness problems. Upserts are written as
/// <c>UPDATE ... WITH (UPDLOCK, SERIALIZABLE) ... OUTPUT</c> followed by
/// <c>IF @@ROWCOUNT = 0 INSERT ... OUTPUT</c>. The <c>SERIALIZABLE</c> hint
/// takes a range lock, so two sessions cannot insert the same key at the
/// same time - but only while the lock lives: the store runs the text inside
/// a transaction (<c>SqlStoreContext.ExecuteUpsertAsync</c>). In autocommit
/// the lock ends with the UPDATE and both sessions insert.
/// </description></item>
/// <item><description>
/// <strong>An upsert's WHERE compares each key column BARE.</strong> A wrapped
/// column (<c>ISNULL(col, N'') = ISNULL(@p, N'')</c>) cannot seek: the UPDATE
/// reads the neighbouring keys, the locks on the rows it rejects drop to
/// shared range locks, and two sessions that both hold one then wait for each
/// other's INSERT - a deadlock. A nullable key column uses
/// <c>EXISTS (SELECT col INTERSECT SELECT @p)</c>: NULL-safe equality that
/// still seeks. <c>IS NOT DISTINCT FROM</c> says the same thing but needs SQL
/// Server 2022; 2019 is supported.
/// </description></item>
/// <item><description>
/// <c>RETURNING</c> -> <c>OUTPUT inserted.*</c> / <c>OUTPUT deleted.*</c>.
/// Both branches of the upsert return <em>the same columns</em>, so a
/// single reader suffices on the C# side.
/// </description></item>
/// <item><description>
/// <c>COUNT(*) FILTER (WHERE p)</c> -> <c>COALESCE(SUM(CASE WHEN p THEN 1 ELSE 0 END), 0)</c>.
/// <c>COALESCE</c> is required: <c>SUM</c> returns <c>NULL</c> over an
/// empty set, whereas PostgreSQL's <c>COUNT</c> returned zero.
/// </description></item>
/// <item><description>
/// <c>LEAST</c> / <c>GREATEST</c> <strong>do not exist</strong> in SQL
/// Server 2019 (added in 2022) and are written with <c>CASE</c> instead.
/// </description></item>
/// <item><description>
/// <c>FOR UPDATE SKIP LOCKED</c> -> <c>WITH (UPDLOCK, READPAST, ROWLOCK)</c>.
/// </description></item>
/// <item><description>
/// <c>UNNEST</c> and <c>= ANY(array)</c> -> <c>OPENJSON</c>; arrays travel
/// as JSON text.
/// </description></item>
/// <item><description>
/// <c>OFFSET ... FETCH NEXT @take ROWS ONLY</c> <strong>raises an
/// error</strong> when <c>@take = 0</c>, whereas PostgreSQL's <c>LIMIT 0</c>
/// returned an empty list. To keep behavior equal, paged queries add an
/// <c>@take &gt; 0</c> condition to the WHERE clause and clamp the
/// <c>FETCH</c> value to at least one.
/// </description></item>
/// </list>
/// </remarks>
internal sealed partial class SqlServerQueries : SqlQueriesBase
{
    /// <inheritdoc />
    /// <remarks>
    /// The server's UTC clock at offset zero, so the stored value has the same offset the application writes.
    /// <c>SYSDATETIMEOFFSET()</c> would carry the offset of the server's time zone. Each reference is a separate read of the
    /// clock: a statement that stamps a start and an end with it can see two instants a few milliseconds apart under
    /// load. The column it is compared with is <c>datetimeoffset(7)</c>, so the 100-ns precision is kept.
    /// </remarks>
    protected override string LeaseNow => "TODATETIMEOFFSET(SYSUTCDATETIME(), 0)";

    /// <inheritdoc />
    /// <remarks>
    /// <c>DATEADD</c> takes an <c>int</c>, so a count of milliseconds that may be past 24 days is added as whole seconds
    /// and a remainder. A <see langword="null"/> count gives <c>NULL</c>.
    /// </remarks>
    protected override string LeaseInstant(string name)
        => $"DATEADD(MILLISECOND, @{name}_ms % 1000, DATEADD(SECOND, @{name}_ms / 1000, {LeaseNow}))";

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The first condition is the one an index can serve; the second keeps out a row whose name only looks the same to the
    /// database's collation (a full-width letter, a composed accent). A tenant is the same tenant in any letter case, and an
    /// earlier release may have stored one in capitals, so the stored name is folded to lower case before the binary
    /// comparison with the canonical parameter. A binary comparison alone could not use the index on the column; the second
    /// condition is a residual filter on the rows the first one found.
    /// </para>
    /// <para>
    /// The condition is in parentheses because it goes inside <c>OR</c>, <c>NOT</c> and <c>(@tenant_id IS NULL OR …)</c>;
    /// without them an <c>OR</c> next to it would bind to its second half alone.
    /// </para>
    /// </remarks>
    public override string TenantPredicate(string column)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);

        return $"({column} = @tenant_id AND LOWER({column} COLLATE Latin1_General_BIN2) = @tenant_id COLLATE Latin1_General_BIN2)";
    }

    /// <inheritdoc />
    /// <remarks>SQL Server has no <c>FILTER</c> clause; <c>COUNT</c> is emulated with a conditional <c>SUM</c>.</remarks>
    protected override string CountWhereAnyNotNull(IReadOnlyList<string> columns, string? alias)
    {
        var prefix = alias is null ? string.Empty : $"{alias}.";
        var condition = string.Join(" OR ", columns.Select(column => $"{prefix}{column} IS NOT NULL"));

        return $"COALESCE(SUM(CASE WHEN {condition} THEN 1 ELSE 0 END), 0)";
    }

    /// <summary>
    /// The skip/take clause appended to the end of paged queries.
    /// </summary>
    /// <remarks>
    /// The <c>@take = 0</c> case is eliminated on the WHERE side (see
    /// <see cref="TakeGuard"/>); the <c>CASE</c> here only stops <c>FETCH</c>
    /// from ever seeing zero.
    /// </remarks>
    private const string Paging = "OFFSET @skip ROWS FETCH NEXT (CASE WHEN @take < 1 THEN 1 ELSE @take END) ROWS ONLY;";

    /// <summary>The zero-guard condition appended to the WHERE clause of paged queries.</summary>
    private const string TakeGuard = "AND @take > 0";

    /// <summary>The closing mark appended to both sides of a text comparison, so that trailing spaces count.</summary>
    internal const string TextEnd = "N'|'";

    /// <summary>
    /// Writes a text expression so that SQL Server compares and groups it exactly: letter case counts, and so do
    /// trailing spaces.
    /// </summary>
    /// <param name="expression">The expression, usually a column of <c>OPENJSON</c>.</param>
    /// <returns>The expression with a binary collation and the closing mark; the other side of a comparison needs the mark only.</returns>
    /// <remarks>
    /// <para>
    /// The <c>key</c> and <c>value</c> columns of <c>OPENJSON</c> carry the collation of the database, which is case
    /// insensitive by default, so <c>N'Payments' = N'payments'</c> is true. SQL Server also pads the shorter text with
    /// spaces before it compares, so <c>N'a' = N'a '</c> is true in every collation, and grouping treats the two as one
    /// group. A label key or value is an exact text. The collation is explicit, which wins over the collation of the
    /// parameter on the other side; the closing mark keeps the last character of the text from being a space.
    /// </para>
    /// </remarks>
    internal static string ExactText(string expression)
        => $"({expression} COLLATE Latin1_General_100_BIN2) + {TextEnd}";

    /// <summary>
    /// Writes an identifier column as the text order the other stores sort it in.
    /// </summary>
    /// <param name="column">The <c>uniqueidentifier</c> column, qualified with its alias.</param>
    /// <returns>The column as 36 characters under a binary collation.</returns>
    /// <remarks>
    /// SQL Server orders a <c>uniqueidentifier</c> by its LAST six bytes first. PostgreSQL, SQLite and the in-memory store order
    /// an identifier by its text (the first group of digits decides), so a tie broken with the plain column picks another run
    /// on SQL Server. The text of the identifier is the same text in every store, and a binary collation sorts its digits and
    /// letters the way the others do.
    /// </remarks>
    internal static string TextOrderOf(string column)
        => $"(CONVERT(char(36), {column}) COLLATE Latin1_General_100_BIN2)";

    /// <summary>
    /// The instant a time bucket is counted from: a Monday, so a week is a whole number of days from it.
    /// </summary>
    /// <remarks>
    /// A <c>datetime2</c>, never the bare <c>0</c> that T-SQL reads as a <c>datetime</c>: that type starts in 1753, and an
    /// instant before it fails the query with error 242 instead of landing in a bucket.
    /// </remarks>
    private const string EpochAnchor = "CONVERT(datetime2(7), '1900-01-01')";

    /// <summary>
    /// The upsert of a run's start. With <paramref name="onlyIfQueued"/> it is the write that moves a run out of the queue
    /// (<see cref="SqlQueriesBase.PromoteQueuedRun"/>): a row that exists and does not read Queued is left as it is, because the
    /// job of a run that waited for a slot can be cancelled on another instance meanwhile, and that instance closes the row.
    /// The statement returns no row then, which is how the caller learns it wrote nothing. The text of the ordinary start is
    /// the one without the guard, so it binds nothing the guard needs.
    /// </summary>
    private string InsertRunText(bool onlyIfQueued)
    {
        // A row that exists and was left alone is not inserted again, which would be a duplicate key. The count is read into a
        // variable first, because the EXISTS is a statement of its own and T-SQL does not say which half of an AND comes first.
        // A row never changes hands: an id another tenant's run holds is left as it is, so the update finds nothing and the insert
        // is not tried against a key that is taken. The statement returns no row then.
        // A cancelled row is left as it is to an ordinary start too, unless its job continues it: a cancel that lands before the
        // start stays.
        var where = onlyIfQueued ? $" AND {TenantPredicate("tenant_id")} AND status = @status_queued" : $" AND {TenantPredicate("tenant_id")} AND {RunOpensToAStart()}";
        var insertWhenNone = $"DECLARE @updated int = @@ROWCOUNT;\n\nIF @updated = 0 AND NOT EXISTS (SELECT 1 FROM {Schema}.runs WHERE id = @id)";

        return $"""
            UPDATE {Schema}.runs WITH (XLOCK, SERIALIZABLE)
               SET tenant_id     = @tenant_id,
                   agent_name    = @agent_name,
                   session_id    = @session_id,
                   model_id      = @model_id,
                   model_provider = @model_provider,
                   status        = @status,
                   started_at    = @started_at,
                   completed_at  = NULL,
                   error_type    = NULL,
                   error_message = NULL,
                   error_class   = NULL,
                   error_fingerprint = NULL,
                   is_streaming  = @is_streaming,
                   parent_run_id = @parent_run_id,
                   root_run_id   = @root_run_id,
                   depth         = @depth,
                   kind          = @kind,
                   workflow_name = @workflow_name,
                   agent_version = @agent_version,
                   experiment_id = @experiment_id,
                   variant       = @variant,
                   replay_of_run_id = @replay_of_run_id,
                   -- COALESCE for the same reason as the attribution below. The
                   -- party that opens a continuation writes the row with the link; the
                   -- engine that runs it writes it again and does not know the link.
                   continued_from_run_id = COALESCE(@continued_from_run_id, continued_from_run_id),
                   -- COALESCE for the same reason: the queued row holds the requested culture, and a later write of the same
                   -- run that carries none keeps it.
                   culture       = COALESCE(@culture, culture),
                   -- 🚨 COALESCE, not a plain overwrite. This is an UPSERT:
                   -- a queued run's placeholder row is written during the HTTP
                   -- request, where the user IS known, and rewritten later by the
                   -- background worker, where it is NOT (an HTTP-bound
                   -- IRunAttributionContext has no request to read). A plain
                   -- overwrite would ERASE the attribution the first write got
                   -- right. Attribution never legitimately goes from set back to
                   -- unset for the same run, so preserving is always correct.
                   user_id       = COALESCE(@user_id, user_id),
                   labels        = COALESCE(@labels, labels),
                   -- A queued run is marked when it starts running (the second write); a mark the row already has is kept, so a
                   -- second start of a run that stopped beating does not make it look alive.
                   heartbeat_at  = COALESCE(heartbeat_at, CASE WHEN @status = @status_running THEN {LeaseNow} END)
            OUTPUT inserted.user_id, inserted.labels, inserted.agent_name, inserted.session_id, inserted.model_id, inserted.model_provider, inserted.workflow_name, inserted.variant, inserted.started_at, inserted.continued_from_run_id, inserted.culture
             WHERE id = @id{where};

            {insertWhenNone}
            INSERT INTO {Schema}.runs (id, tenant_id, agent_name, session_id, model_id, model_provider, status, started_at, is_streaming, event_count,
                                       parent_run_id, root_run_id, depth, kind, workflow_name, agent_version, experiment_id, variant,
                                       replay_of_run_id, user_id, labels, continued_from_run_id, heartbeat_at, culture)
            OUTPUT inserted.user_id, inserted.labels, inserted.agent_name, inserted.session_id, inserted.model_id, inserted.model_provider, inserted.workflow_name, inserted.variant, inserted.started_at, inserted.continued_from_run_id, inserted.culture
            VALUES (@id, @tenant_id, @agent_name, @session_id, @model_id, @model_provider, @status, @started_at, @is_streaming, 0,
                    @parent_run_id, @root_run_id, @depth, @kind, @workflow_name, @agent_version, @experiment_id, @variant,
                    @replay_of_run_id, @user_id, @labels, @continued_from_run_id,
                    -- 🚨 A run that is running is born with its first heartbeat, stamped by the database server's clock. Left
                    -- NULL, the orphan sweep would age the run by started_at, which is the clock of the node that started it:
                    -- a node whose clock is behind the server by more than the orphan threshold would have its new run closed
                    -- by the first scan, before its writer had beaten once. A queued run stays NULL: the job queue owns it.
                    CASE WHEN @status = @status_running THEN {LeaseNow} END, @culture);
            """;
    }

    /// <summary>Creates a new query set.</summary>
    /// <param name="schemaName">The schema name to validate.</param>
    /// <exception cref="TraconException">The schema name is not a valid identifier.</exception>
    public SqlServerQueries(string schemaName)
        : base(schemaName)
    {
        InitCatalogAndSessionsQueries();
        InitRunsQueries();
        InitExperimentsAndWorkflowsQueries();
        InitSchedulingAndEvalsQueries();
        InitGovernanceAndScoresQueries();
        InitProviderFilesQueries();
    }
}
