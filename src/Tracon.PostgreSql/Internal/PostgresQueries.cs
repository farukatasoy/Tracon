namespace Tracon;

/// <summary>
/// Holds the PostgreSQL texts for the <see cref="SqlQueriesBase"/> surface.
/// </summary>
/// <remarks>
/// Upserts use <c>ON CONFLICT ... DO UPDATE ... RETURNING</c>; a single round
/// trip both writes and returns the result. The same contract is met on the
/// SQL Server side with <c>UPDATE ... OUTPUT</c> + <c>IF ROWCOUNT = 0 INSERT
/// ... OUTPUT</c>.
/// </remarks>
internal sealed partial class PostgresQueries : SqlQueriesBase
{
    /// <inheritdoc />
    /// <remarks>
    /// <c>statement_timestamp()</c>, the start of the statement the client sent: the same instant everywhere in one
    /// statement, and STABLE, so the planner can use it as an index scan key (<c>clock_timestamp()</c> is volatile and
    /// cannot be one). <c>now()</c> is not used: it is the start of the TRANSACTION, which a statement run inside a longer
    /// one would read as earlier than it is.
    /// </remarks>
    protected override string LeaseNow => "statement_timestamp()";

    /// <inheritdoc />
    /// <remarks>A <see langword="null"/> millisecond count gives <c>NULL</c>: <c>make_interval</c> is strict.</remarks>
    protected override string LeaseInstant(string name)
        => $"(statement_timestamp() + make_interval(secs => @{name}_ms / 1000.0))";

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
            ? $"\nWHERE {Schema}.runs.tenant_id = EXCLUDED.tenant_id AND {Schema}.runs.status = @status_queued"
            : $"\nWHERE {Schema}.runs.tenant_id = EXCLUDED.tenant_id AND {RunOpensToAStart($"{Schema}.runs.")}";

        return $"""
            INSERT INTO {Schema}.runs (id, tenant_id, agent_name, session_id, model_id, model_provider, status, started_at, is_streaming, event_count,
                                       parent_run_id, root_run_id, depth, kind, workflow_name, agent_version, experiment_id, variant,
                                       replay_of_run_id, user_id, labels, continued_from_run_id, heartbeat_at, culture)
            VALUES (@id, @tenant_id, @agent_name, @session_id, @model_id, @model_provider, @status, @started_at, @is_streaming, 0,
                    @parent_run_id, @root_run_id, @depth, @kind, @workflow_name, @agent_version, @experiment_id, @variant,
                    @replay_of_run_id, @user_id, @labels, @continued_from_run_id,
                    -- 🚨 A run that is running is born with its first heartbeat, stamped by the database server's clock. Left
                    -- NULL, the orphan sweep would age the run by started_at, which is the clock of the node that started it:
                    -- a node whose clock is behind the server by more than the orphan threshold would have its new run closed
                    -- by the first scan, before its writer had beaten once. A queued run stays NULL: the job queue owns it.
                    CASE WHEN @status = @status_running THEN {LeaseNow} END, @culture)
            ON CONFLICT (id) DO UPDATE SET
                tenant_id     = EXCLUDED.tenant_id,
                agent_name    = EXCLUDED.agent_name,
                session_id    = EXCLUDED.session_id,
                model_id      = EXCLUDED.model_id,
                model_provider = EXCLUDED.model_provider,
                status        = EXCLUDED.status,
                started_at    = EXCLUDED.started_at,
                completed_at  = NULL,
                error_type    = NULL,
                error_message = NULL,
                error_class   = NULL,
                error_fingerprint = NULL,
                is_streaming  = EXCLUDED.is_streaming,
                parent_run_id = EXCLUDED.parent_run_id,
                root_run_id   = EXCLUDED.root_run_id,
                depth         = EXCLUDED.depth,
                kind          = EXCLUDED.kind,
                workflow_name = EXCLUDED.workflow_name,
                agent_version = EXCLUDED.agent_version,
                experiment_id = EXCLUDED.experiment_id,
                variant       = EXCLUDED.variant,
                replay_of_run_id = EXCLUDED.replay_of_run_id,
                -- COALESCE for the same reason as the attribution below. The
                -- party that opens a continuation writes the row with the link; the
                -- engine that runs it writes it again and does not know the link.
                continued_from_run_id = COALESCE(EXCLUDED.continued_from_run_id, {Schema}.runs.continued_from_run_id),
                -- COALESCE for the same reason: the queued row holds the requested culture, and a later write of the same
                -- run that carries none keeps it.
                culture       = COALESCE(EXCLUDED.culture, {Schema}.runs.culture),
                -- 🚨 COALESCE, not a plain overwrite. This is an UPSERT:
                -- a queued run's placeholder row is written during the HTTP
                -- request, where the user IS known, and rewritten later by the
                -- background worker, where it is NOT (an HTTP-bound
                -- IRunAttributionContext has no request to read). A plain
                -- overwrite would ERASE the attribution the first write got
                -- right. Attribution never legitimately goes from set back to
                -- unset for the same run, so preserving is always correct.
                user_id       = COALESCE(EXCLUDED.user_id, {Schema}.runs.user_id),
                labels        = COALESCE(EXCLUDED.labels, {Schema}.runs.labels),
                -- A queued run is marked when it starts running (the second write); a mark the row already has is kept, so a
                -- second start of a run that stopped beating does not make it look alive.
                heartbeat_at  = COALESCE({Schema}.runs.heartbeat_at, CASE WHEN EXCLUDED.status = @status_running THEN {LeaseNow} END){guard}
            RETURNING user_id, labels, agent_name, session_id, model_id, model_provider, workflow_name, variant, started_at, continued_from_run_id, culture;
            """;
    }

    /// <summary>Creates a new query set.</summary>
    /// <param name="schemaName">The schema name to validate.</param>
    /// <exception cref="TraconException">The schema name is not a valid identifier.</exception>
    public PostgresQueries(string schemaName)
        : base(schemaName)
    {
        InitCatalogAndSessionsQueries();
        InitRunsQueries();
        InitExperimentsAndWorkflowsQueries();
        InitSchedulingAndEvalsQueries();
        InitGovernanceAndScoresQueries();
        InitProviderFilesQueries();
    }

    // 🚨 date_trunc(unit, timestamptz) depends on the SESSION time zone --
    // a non-UTC `TimeZone` setting would silently shift every bucket
    // boundary relative to SQLite/SQL Server/the in-memory store, all of
    // which truncate in UTC unconditionally (measured). The
    // "AT TIME ZONE 'UTC'" round trip forces UTC regardless of the
    // session setting: the first leg reads the instant as UTC wall-clock
    // time (timestamptz -> timestamp, no zone left to apply), date_trunc
    // truncates that wall-clock value, and the second leg re-attaches UTC
    // (timestamp -> timestamptz) so the result stays comparable to every
    // other timestamptz column and parameter.
    private static string TruncateUtc(string bucketUnitParam, string column)
        => $"(date_trunc({bucketUnitParam}, {column} AT TIME ZONE 'UTC') AT TIME ZONE 'UTC')";
}
