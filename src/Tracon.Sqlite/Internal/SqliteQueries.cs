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
internal sealed class SqliteQueries : SqlQueriesBase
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
        // A row never changes hands: an id another tenant's run holds is left as it is, and the statement returns no row.
        var guard = onlyIfQueued
            ? "\nWHERE tenant_id = excluded.tenant_id AND status = @status_queued"
            : "\nWHERE tenant_id = excluded.tenant_id";

        return $"""
            INSERT INTO {Schema}runs (id, tenant_id, agent_name, session_id, model_id, model_provider, status, started_at, is_streaming, event_count,
                                       parent_run_id, root_run_id, depth, kind, workflow_name, agent_version, experiment_id, variant,
                                       replay_of_run_id, user_id, labels, continued_from_run_id)
            VALUES (@id, @tenant_id, @agent_name, @session_id, @model_id, @model_provider, @status, @started_at, @is_streaming, 0,
                    @parent_run_id, @root_run_id, @depth, @kind, @workflow_name, @agent_version, @experiment_id, @variant,
                    @replay_of_run_id, @user_id, @labels, @continued_from_run_id)
            ON CONFLICT (id) DO UPDATE SET
                tenant_id     = excluded.tenant_id,
                agent_name    = excluded.agent_name,
                session_id    = excluded.session_id,
                model_id      = excluded.model_id,
                model_provider = excluded.model_provider,
                status        = excluded.status,
                started_at    = excluded.started_at,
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
            RETURNING user_id, labels, agent_name, session_id, model_id, model_provider, workflow_name, variant, started_at, continued_from_run_id;
            """;
    }

    /// <summary>Creates a new query set.</summary>
    /// <param name="tablePrefix">The table prefix to validate.</param>
    /// <exception cref="TraconException">The prefix is not a valid identifier.</exception>
    public SqliteQueries(string tablePrefix)
        : base(tablePrefix)
    {
        // SQLite has no schema-creation concept; MigrationRunner still calls
        // this step, so a harmless no-op is given.
        CreateSchema = "SELECT 1;";

        // set_name: each migration SET numbers its own files from
        // 0001, so id alone is no longer unique — the primary key is
        // (set_name, id). A fresh database gets this shape directly; an
        // existing one (created) is upgraded by
        // SqliteDialect.UpgradeMigrationsTableAsync — NOT a numbered migration
        // file. SQLite cannot ALTER a primary key in place,
        // so that override rebuilds the table in code.
        CreateMigrationsTable = $"""
            CREATE TABLE IF NOT EXISTS {Schema}__migrations (
                set_name   TEXT    NOT NULL DEFAULT 'core',
                id         INTEGER NOT NULL,
                name       TEXT    NOT NULL,
                checksum   TEXT    NOT NULL,
                applied_at TEXT    NOT NULL,
                PRIMARY KEY (set_name, id)
            );
            """;

        UpsertTenant = $"""
            INSERT INTO {Schema}tenants (id, slug, display_name, created_at)
            VALUES (@id, @slug, @display_name, @created_at)
            ON CONFLICT (slug) DO NOTHING;
            """;

        // --- Agent definitions ---

        // The next number is one more than the larger of the counter and the agent row's own version: a
        // process of the older release (rolling upgrade) writes the row without touching the counter, and a
        // number taken from the counter alone would then collide with its history entry for good.
        UpsertAgentDefinitionVersionCounter = $"""
            INSERT INTO {Schema}agent_definition_version_counters (tenant_id, name, last_version, updated_at)
            VALUES (@tenant_id, @name,
                    COALESCE((SELECT version FROM {Schema}agent_definitions
                               WHERE tenant_id = @tenant_id AND name = @name), 0) + 1,
                    @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET last_version = MAX(
                        {Schema}agent_definition_version_counters.last_version,
                        COALESCE((SELECT version FROM {Schema}agent_definitions
                                   WHERE tenant_id = @tenant_id AND name = @name), 0)) + 1,
                    updated_at   = excluded.updated_at
            RETURNING last_version;
            """;

        UpsertAgentDefinition = $"""
            INSERT INTO {Schema}agent_definitions (id, tenant_id, name, version, definition, created_at, updated_at)
            VALUES (@id, @tenant_id, @name, @version, @definition, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET version    = excluded.version,
                    definition = excluded.definition,
                    updated_at = excluded.updated_at
            RETURNING id, version;
            """;

        // --- Skills ---

        const string skillColumns = """
            id, tenant_id, name, description, instructions, compatibility, license,
            allowed_tools, metadata, enabled, version, created_at, updated_at
            """;

        SelectAgentSkills = $"""
            SELECT {skillColumns}
            FROM {Schema}agent_skills
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        SelectAgentSkill = $"""
            SELECT {skillColumns}
            FROM {Schema}agent_skills
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        UpsertAgentSkill = $"""
            INSERT INTO {Schema}agent_skills ({skillColumns})
            VALUES
                (@id, @tenant_id, @name, @description, @instructions, @compatibility, @license,
                 @allowed_tools, @metadata, @enabled, 1, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET description   = excluded.description,
                    instructions  = excluded.instructions,
                    compatibility = excluded.compatibility,
                    license       = excluded.license,
                    allowed_tools = excluded.allowed_tools,
                    metadata      = excluded.metadata,
                    enabled       = excluded.enabled,
                    version       = {Schema}agent_skills.version + 1,
                    updated_at    = excluded.updated_at
            RETURNING {skillColumns};
            """;

        // --- Skill scripts ---

        // --- Script execution grants ---

        const string grantColumns = """
            id, tenant_id, skill_name, script_name, granted_by, granted_at, expires_at, revoked_at, content_hash
            """;

        SelectSkillScriptGrants = $"""
            SELECT {grantColumns}
            FROM {Schema}skill_script_grants
            WHERE tenant_id = @tenant_id
            ORDER BY skill_name, COALESCE(script_name, '');
            """;

        SelectActiveSkillScriptGrant = $"""
            SELECT {grantColumns}
            FROM {Schema}skill_script_grants
            WHERE tenant_id = @tenant_id
              AND skill_name = @skill_name
              AND (script_name IS NULL OR script_name = @script_name)
              AND revoked_at IS NULL
              AND (expires_at IS NULL OR expires_at > @instant)
            ORDER BY (script_name IS NULL)
            LIMIT 1;
            """;

        // 🚨 The update branch writes content_hash too: granting the same key again
        // must pin the content of THIS grant, not keep the previous one's hash.
        UpsertSkillScriptGrant = $"""
            INSERT INTO {Schema}skill_script_grants
                (id, tenant_id, skill_name, script_name, granted_by, granted_at, expires_at, revoked_at, content_hash)
            VALUES
                (@id, @tenant_id, @skill_name, @script_name, @granted_by, @granted_at, @expires_at, NULL, @content_hash)
            ON CONFLICT (tenant_id, skill_name, COALESCE(script_name, '')) DO UPDATE
                SET granted_by = excluded.granted_by,
                    granted_at = excluded.granted_at,
                    expires_at = excluded.expires_at,
                    revoked_at = NULL,
                    content_hash = excluded.content_hash
            RETURNING {grantColumns};
            """;

        RevokeSkillScriptGrant = $"""
            UPDATE {Schema}skill_script_grants
            SET revoked_at = @revoked_at
            WHERE tenant_id = @tenant_id
              AND skill_name = @skill_name
              AND COALESCE(script_name, '') = COALESCE(@script_name, '')
              AND revoked_at IS NULL;
            """;

        // --- Sessions ---

        // See PostgresQueries: `version` advances, it is never taken from
        // the incoming row.
        // See PostgresQueries: owner_id is COALESCEd, never taken straight
        // from the incoming row.
        UpsertSession = $"""
            INSERT INTO {Schema}sessions (id, tenant_id, agent_name, state, state_schema_version, created_at, updated_at, version, state_maf_version, owner_id)
            VALUES (@id, @tenant_id, @agent_name, @state, @state_schema_version, @created_at, @updated_at, 1, @state_maf_version, @owner_id)
            ON CONFLICT (tenant_id, id) DO UPDATE
                SET agent_name           = excluded.agent_name,
                    state                = excluded.state,
                    state_schema_version = excluded.state_schema_version,
                    state_maf_version    = excluded.state_maf_version,
                    updated_at           = excluded.updated_at,
                    owner_id             = COALESCE(owner_id, excluded.owner_id),
                    version              = version + 1;
            """;

        // See PostgresQueries: the owner predicate is in the WHERE clause,
        // ahead of LIMIT/OFFSET, so paging runs over the narrowed set.
        SelectSessions = $"""
            SELECT id, agent_name, state, state_schema_version, created_at, updated_at, tenant_id, version, state_maf_version, owner_id
            FROM {Schema}sessions
            WHERE tenant_id = @tenant_id
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@owner_id IS NULL OR owner_id = @owner_id)
            ORDER BY updated_at DESC, id DESC
            LIMIT @take OFFSET @skip;
            """;

        // --- Runs ---

        // This is an UPSERT. A queued run is first written as
        // Queued; when the worker actually runs the job, it is called a
        // second time with the SAME id and the row is updated in place (no
        // new row is OPENED).
        InsertRun = InsertRunText(onlyIfQueued: false);
        PromoteQueuedRun = InsertRunText(onlyIfQueued: true);

        // A group of events travels as one JSON array. json_each opens it in the order it was written (key is the
        // 0-based index); json_extract returns a JSON string as text, a number as an integer and null as NULL, which are
        // the column types. created_at is already in the stored text form (see SqliteDialect.AddTimestamp).
        InsertRunEvents = $"""
            INSERT INTO {Schema}run_events (run_id, seq, type, text, tool_name, tool_call_id, payload, custom_type, created_at)
            SELECT @run_id,
                   json_extract(e.value, '$.seq'),
                   json_extract(e.value, '$.type'),
                   json_extract(e.value, '$.text'),
                   json_extract(e.value, '$.tool_name'),
                   json_extract(e.value, '$.tool_call_id'),
                   json_extract(e.value, '$.payload'),
                   json_extract(e.value, '$.custom_type'),
                   json_extract(e.value, '$.created_at')
            FROM json_each(@events) AS e
            WHERE EXISTS (
                SELECT 1 FROM {Schema}runs r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR r.tenant_id = @tenant_id))
            ORDER BY e.key;
            """;

        UpdateRunCompletion = $"""
            UPDATE {Schema}runs
            SET status         = @status,
                completed_at   = @completed_at,
                event_count    = @event_count,
                input_tokens   = @input_tokens,
                output_tokens  = @output_tokens,
                total_tokens   = @total_tokens,
                cached_input_tokens = @cached_input_tokens,
                reasoning_tokens    = @reasoning_tokens,
                audio_input_tokens  = @audio_input_tokens,
                audio_output_tokens = @audio_output_tokens,
                cache_write_input_tokens      = @cache_write_input_tokens,
                cache_write_long_input_tokens = @cache_write_long_input_tokens,
                error_type     = @error_type,
                error_message  = @error_message,
                error_class    = @error_class,
                error_fingerprint = @error_fingerprint,
                input_cost     = @input_cost,
                input_price_per_mtok = @input_price_per_mtok,
                output_cost    = @output_cost,
                output_price_per_mtok = @output_price_per_mtok,
                cached_input_cost = @cached_input_cost,
                cached_input_price_per_mtok = @cached_input_price_per_mtok,
                cache_write_cost = @cache_write_cost,
                cache_write_price_per_mtok = @cache_write_price_per_mtok,
                cache_write_long_price_per_mtok = @cache_write_long_price_per_mtok,
                cost_currency  = @cost_currency,
                pricing_source = @pricing_source,
                non_token_cost      = @non_token_cost,
                non_token_currency  = @non_token_currency,
                non_token_estimated = @non_token_estimated,
                non_token_unsummed  = @non_token_unsummed,
                model_id       = COALESCE(@model_id, model_id),
                model_provider = COALESCE(@model_provider, model_provider)
            WHERE id = @id AND (@tenant_id IS NULL OR tenant_id = @tenant_id);
            """;

        // Never touches model_provider: recalculation resolves the cost of an
        // EXISTING provider attribution, it does not change it.
        UpdateRunCost = $"""
            UPDATE {Schema}runs
            SET input_cost     = @input_cost,
                input_price_per_mtok = @input_price_per_mtok,
                output_cost    = @output_cost,
                output_price_per_mtok = @output_price_per_mtok,
                cached_input_cost = @cached_input_cost,
                cached_input_price_per_mtok = @cached_input_price_per_mtok,
                cache_write_cost = @cache_write_cost,
                cache_write_price_per_mtok = @cache_write_price_per_mtok,
                cache_write_long_price_per_mtok = @cache_write_long_price_per_mtok,
                cost_currency  = @cost_currency,
                pricing_source = @pricing_source
            WHERE id = @id AND (@tenant_id IS NULL OR tenant_id = @tenant_id);
            """;

        // Orphaned run reconciliation. Affects only Running and Queued
        // rows (a run waiting in-process for a workflow slot is Queued
        // and still owned by this process); for a nonexistent id or one in a
        // different status it silently updates zero rows.
        //
        // The statement also reads the row's cancellation request back (RETURNING),
        // so the owner finds a cancel in the same round trip that writes its heartbeat.
        TouchRunHeartbeat = $"""
            UPDATE {Schema}runs
            SET heartbeat_at = {LeaseNow}
            WHERE id = @id AND status IN (@status_running, @status_queued)
            RETURNING tenant_id, cancel_requested_at;
            """;

        // heartbeat_at/started_at are already ISO 8601 TEXT (the adjacent
        // rule: timestamps are written by hand), so they can be concatenated
        // directly with `||` -- no need for the `::text` cast used in
        // PostgreSQL. error_fingerprint is a CONSTANT string ("orphaned") --
        // the rationale is the same as in the PostgreSQL version, and so is the
        // Queued rule: a Queued row is claimed only when it has a
        // heartbeat.
        ClaimOrphanedRuns = $"""
            UPDATE {Schema}runs
            SET status            = @status_failed,
                completed_at      = @now,
                error_type        = 'orphaned',
                error_message     = 'The process running the run is not responding; last heartbeat: '
                                     || COALESCE(heartbeat_at, started_at) || '.',
                error_class       = @error_class,
                error_fingerprint = @error_fingerprint,
                event_count       = event_count + 1
            WHERE id IN (
                SELECT id FROM {Schema}runs
                WHERE ((status = @status_running AND ((heartbeat_at IS NOT NULL AND heartbeat_at < @stale_before)
                                                       OR (heartbeat_at IS NULL AND started_at < @stale_before_start)))
                    OR (status = @status_queued AND heartbeat_at < @stale_before))
                ORDER BY COALESCE(heartbeat_at, started_at) ASC
                LIMIT @max
            )
            RETURNING id, tenant_id, agent_name, session_id, status, started_at, completed_at, is_streaming,
                      model_id, kind, workflow_name, agent_version, experiment_id, variant, replay_of_run_id,
                      parent_run_id, root_run_id, depth, event_count, error_type, error_message, error_class,
                      error_fingerprint, continued_from_run_id, cancel_requested_at;
            """;

        // attribution filter, written ONCE and reused by the run list
        // and by every result set of the statistics query.
        //
        // 🚨 The NULL check is an explicit guard, not a COALESCE to an empty
        // object: json_each over NULL is not worth relying on, and a literal
        // brace cannot appear in a single-'$' raw interpolated string anyway.
        // json_each is a BUILT-IN table-valued function and therefore carries no
        // schema prefix -- unlike every real table here.
        static string AttributionFilter(string prefix) => $"""
                      AND (@user_id IS NULL OR {prefix}user_id = @user_id)
                      AND (@label_key IS NULL
                           OR ({prefix}labels IS NOT NULL
                               AND EXISTS (
                                   SELECT 1 FROM json_each({prefix}labels) AS kv
                                   WHERE kv.key = @label_key
                                     AND (@label_value IS NULL OR kv.value = @label_value))))
            """;

        var runListAttributionFilter = AttributionFilter("r.");

        // The run list takes any number of statuses and label filters, so those conditions are written per call at the
        // two markers (SqlDialect.LabelFilterCondition). The statistics queries keep the one-label shape above.
        var runListFilters = $"""
                      AND (@user_id IS NULL OR r.user_id = @user_id)
                      {RunLabelFiltersMarker}
            """;
        var statisticsAttributionFilter = AttributionFilter(string.Empty);

        // 🚨 SQLite has no LATERAL JOIN. Tree aggregates are computed with
        // correlated scalar subqueries in the SELECT list; each does a
        // separate scan, but the read path is cheaper than updating a
        // stored total on every child-run completion.
        var runColumns = $"""
            r.id, r.tenant_id, r.agent_name, r.session_id, r.status, r.started_at, r.completed_at, r.is_streaming,
            r.input_tokens, r.output_tokens, r.total_tokens, r.event_count, r.error_type, r.error_message, r.model_id,
            r.parent_run_id, r.root_run_id, r.depth,
            (SELECT COUNT(*) FROM {Schema}runs child WHERE child.parent_run_id = r.id),
            (SELECT {TreeSum("input_tokens", "sub", true)}  FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {TreeSum("output_tokens", "sub", true)} FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {TreeSum("total_tokens", "sub", true)}  FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT COUNT(sub.total_tokens)              FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            r.kind, r.workflow_name, r.agent_version, r.experiment_id, r.variant,
            r.input_cost, r.output_cost, r.cost_currency, r.pricing_source,
            (SELECT {ExactSum("sub.input_cost")}  FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {ExactSum("sub.output_cost")} FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {CostCurrencyLabel("sub")} FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT COUNT(*) FILTER (WHERE sub.pricing_source = 2) FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT COUNT(sub.pricing_source) FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            r.error_class, r.error_fingerprint,
            r.replay_of_run_id,
            r.user_id, r.labels,
            r.cached_input_tokens, r.reasoning_tokens, r.audio_input_tokens, r.audio_output_tokens,
            r.cached_input_cost,
            -- 🚨 NOT COALESCE'd to zero, unlike the token totals above: a
            -- descendant tree in which nobody reported cache usage must read as
            -- "not measured", not "measured zero".
            (SELECT {TreeSum("cached_input_tokens", "sub", false)} FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {TreeSum("reasoning_tokens", "sub", false)}    FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {TreeSum("audio_input_tokens", "sub", false)}  FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {TreeSum("audio_output_tokens", "sub", false)} FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {ExactSum("sub.cached_input_cost")}   FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            r.continued_from_run_id,
            r.model_provider, r.input_price_per_mtok, r.output_price_per_mtok, r.cached_input_price_per_mtok,
            -- What the run reported beyond tokens, then what its descendants did.
            -- Their own totals, NOT terms of the token cost, and NOT coalesced:
            -- non_token_unsummed is NULL when nobody reported anything.
            r.non_token_cost, r.non_token_currency, r.non_token_estimated, r.non_token_unsummed,
            (SELECT {ExactSum("sub.non_token_cost")}     FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {ReportedCurrencyLabel("sub")} FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT COUNT(*) FILTER (WHERE sub.non_token_estimated = 1) FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT SUM(sub.non_token_unsummed) FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            -- The descendants' currencies the run's own row does not carry; the
            -- reader adds the own one and leaves a mixed total out.
            (SELECT {DescendantCurrencyCount(PricedCurrency, "sub", PricedCurrency("r"))}   FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {DescendantCurrencyCount(ReportedCurrency, "sub", ReportedCurrency("r"))} FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            -- What the run wrote into the prompt cache, then what its
            -- descendants did. NOT coalesced, like the cache read; cache_write_cost is the
            -- FOURTH addend of the tree total, not a subset of input_cost.
            r.cache_write_input_tokens, r.cache_write_long_input_tokens, r.cache_write_cost,
            r.cache_write_price_per_mtok, r.cache_write_long_price_per_mtok,
            (SELECT {TreeSum("cache_write_input_tokens", "sub", false)}      FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {TreeSum("cache_write_long_input_tokens", "sub", false)} FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            (SELECT {ExactSum("sub.cache_write_cost")} FROM {Schema}runs sub WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id),
            r.cancel_requested_at
            """;

        SelectRun = $"""
            SELECT {runColumns}
            FROM {Schema}runs AS r
            WHERE r.id = @id AND r.tenant_id = @tenant_id;
            """;

        // 🚨 The page is cut BEFORE the correlated subqueries of the column list run. Written the plain way
        // (LIMIT/OFFSET at the end of one SELECT), SQLite runs every subquery for the rows OFFSET skips too, about 20 µs
        // for each skipped row: skipping 5 000 rows cost about 100 ms, and a scan of the whole table (the cost
        // recalculation) was quadratic. The inner SELECT filters, orders and cuts; the outer one reads only the rows
        // of the page, and sorts them again because a derived table promises no order.
        SelectRuns = $"""
            SELECT {runColumns}
            FROM (
            SELECT r.*
            FROM {Schema}runs AS r
            WHERE r.tenant_id = @tenant_id
              AND (@agent_name IS NULL OR r.agent_name = @agent_name)
              {RunStatusFilterMarker}
              AND (@kind       IS NULL OR r.kind       = @kind)
              AND (@error_type IS NULL OR r.error_type = @error_type)
              AND (
                    -- Session_id is set only on the ROOT run
                    -- A child run's own session_id is NULL. Direct
                    -- equality combined with "includeChildren=true" would
                    -- match no child run -- it also matches if the ROOT of
                    -- the record's own tree belongs to this session.
                    @session_id IS NULL
                 OR r.session_id = @session_id
                 OR EXISTS (
                        SELECT 1 FROM {Schema}runs AS session_root
                        WHERE session_root.tenant_id = r.tenant_id
                          AND session_root.id = COALESCE(r.root_run_id, r.id)
                          AND session_root.session_id = @session_id
                    )
              )
              AND (@started_after IS NULL OR r.started_at > @started_after)
            {runListFilters}
              AND (@root_run_id IS NULL OR r.root_run_id = @root_run_id OR r.id = @root_run_id)
              AND (@continued_from_run_id IS NULL OR r.continued_from_run_id = @continued_from_run_id)
              AND (
                    (@parent_run_id IS NOT NULL AND r.parent_run_id = @parent_run_id)
                 OR (@parent_run_id IS NULL AND (@only_root_runs = 0 OR r.parent_run_id IS NULL))
              )
            ORDER BY r.started_at DESC, r.id DESC
            LIMIT @take OFFSET @skip
            ) AS r
            ORDER BY r.started_at DESC, r.id DESC;
            """;

        // The newest run of every value of one label key. ROW_NUMBER ranks the runs of one value by start (the larger id
        // wins a tie; window functions need SQLite 3.25). The value is read with json_each and the key is a parameter, so
        // no JSON path is built from it. The status condition looks at the run ranked first and only then is the page cut,
        // before the correlated subqueries of the column list run (see SelectRuns).
        SelectLatestRunsByLabel = $"""
            SELECT {runColumns}
            FROM (
                SELECT latest.*
                FROM (
                    SELECT cand.*,
                           ROW_NUMBER() OVER (PARTITION BY cand.label_value ORDER BY cand.started_at DESC, cand.id DESC) AS latest_rank
                    FROM (
                        SELECT r.*,
                               (SELECT kv.value FROM json_each(r.labels) AS kv WHERE kv.key = @group_key) AS label_value
                        FROM {Schema}runs AS r
                        WHERE r.tenant_id = @tenant_id
                          AND r.labels IS NOT NULL
                          AND {LatestRunLabelFilterMarker}
                          AND (@agent_name IS NULL OR r.agent_name = @agent_name)
                          AND (@kind       IS NULL OR r.kind       = @kind)
                          AND (@user_id    IS NULL OR r.user_id    = @user_id)
                          AND (@only_root_runs = 0 OR r.parent_run_id IS NULL)
                    ) AS cand
                    WHERE cand.label_value IS NOT NULL
                ) AS latest
                WHERE latest.latest_rank = 1
                  {LatestRunStatusFilterMarker}
                ORDER BY latest.started_at DESC, latest.id DESC
                LIMIT @take OFFSET @skip
            ) AS r
            ORDER BY r.started_at DESC, r.id DESC;
            """;

        // scored_runs/positive_rate: matchedRunScoresFilter repeats
        // the SAME filter as runs (tenant/eval/agent/date) -- it is added as a
        // scalar subquery instead of a separate CTE so that the existing
        // totals row can be extended with the smallest possible change.
        var matchedRunScoresFilter = $"""
            {Schema}run_scores rs
            JOIN {Schema}runs r2 ON r2.id = rs.run_id
            WHERE rs.tenant_id = @tenant_id
              AND r2.tenant_id = @tenant_id
              AND r2.kind <> @kind_eval
              AND (@agent_name IS NULL OR r2.agent_name = @agent_name)
              AND (@started_after IS NULL OR r2.started_at > @started_after)
            {AttributionFilter("r2.")}
            """;

        SelectRunStatistics = $"""
            SELECT COUNT(*),
                   COUNT(*) FILTER (WHERE status = @status_completed),
                   COUNT(*) FILTER (WHERE status = @status_failed),
                   COUNT(*) FILTER (WHERE status = @status_canceled),
                   COUNT(*) FILTER (WHERE status = @status_running),
                   COUNT(*) FILTER (WHERE status = @status_awaiting),
                   {TreeSum("input_tokens", null, true)},
                   {TreeSum("output_tokens", null, true)},
                   {TreeSum("total_tokens", null, true)},
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                        THEN NULL ELSE {CostTotal(null)} END,
                   {CostCurrencyLabel(null)},
                   COUNT(*) FILTER (WHERE pricing_source = @pricing_source_unknown),
                   (SELECT COUNT(DISTINCT rs.run_id) FROM {matchedRunScoresFilter}),
                   -- 🚨 A null value is excluded from the DENOMINATOR too; see
                   -- the note in PostgresQueries.
                   (SELECT CASE WHEN COUNT(*) FILTER (WHERE rs.kind = @kind_binary AND rs.value IS NOT NULL) = 0 THEN NULL
                                ELSE CAST(COUNT(*) FILTER (WHERE rs.kind = @kind_binary AND rs.value = 1) AS REAL)
                                     / COUNT(*) FILTER (WHERE rs.kind = @kind_binary AND rs.value IS NOT NULL)
                           END
                    FROM {matchedRunScoresFilter}),
                   -- Ordinals 14-17, APPENDED so the reader's fixed positions
                   -- above do not move. These four are counted INSIDE the
                   -- input/output totals and are reported beside them.
                   {TreeSum("cached_input_tokens", null, true)},
                   {TreeSum("reasoning_tokens", null, true)},
                   {TreeSum("audio_input_tokens", null, true)},
                   {TreeSum("audio_output_tokens", null, true)},
                   -- Ordinal 18: the currencies the costs above are in.
                   {CostCurrencyCount(null)},
                   -- Ordinals 19-20: the cache writes, counted INSIDE the input total.
                   {TreeSum("cache_write_input_tokens", null, true)},
                   {TreeSum("cache_write_long_input_tokens", null, true)}
            FROM {Schema}runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter};

            SELECT agent_name,
                   COUNT(*),
                   COUNT(*) FILTER (WHERE status = @status_failed),
                   {TreeSum("total_tokens", null, true)}
            FROM {Schema}runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY agent_name
            ORDER BY COUNT(*) DESC, agent_name
            LIMIT @max_agents;

            SELECT model_id,
                   COUNT(*),
                   {TreeSum("input_tokens", null, true)},
                   {TreeSum("output_tokens", null, true)},
                   {TreeSum("total_tokens", null, true)},
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                        THEN NULL ELSE {CostTotal(null)} END
            FROM {Schema}runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND model_id IS NOT NULL
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY model_id
            ORDER BY COUNT(*) DESC, model_id
            LIMIT @max_agents;

            SELECT agent_name,
                   agent_version,
                   COUNT(*),
                   COUNT(*) FILTER (WHERE status = @status_failed),
                   {TreeSum("total_tokens", null, true)}
            FROM {Schema}runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND agent_version IS NOT NULL
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY agent_name, agent_version
            ORDER BY agent_name, agent_version DESC
            LIMIT @max_agents;

            -- Fifth result set: error class breakdown. Rows with
            -- error_class NULL (written before error classification was
            -- added) fall into the Unknown (0) bucket -- nothing
            -- backfills them.
            SELECT COALESCE(error_class, 0),
                   COUNT(*)
            FROM {Schema}runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND status = @status_failed
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY COALESCE(error_class, 0)
            ORDER BY COUNT(*) DESC;

            -- Sixth result set: the top three fingerprint clusters per class.
            -- See PostgreSQL 0021_error_classification.sql for the rationale.
            WITH failed AS (
                SELECT COALESCE(error_class, 0) AS error_class,
                       COALESCE(error_fingerprint, '') AS error_fingerprint,
                       error_message,
                       id,
                       started_at,
                       COUNT(*) OVER (
                           PARTITION BY COALESCE(error_class, 0), COALESCE(error_fingerprint, '')
                       ) AS cluster_count,
                       MAX(started_at) OVER (
                           PARTITION BY COALESCE(error_class, 0), COALESCE(error_fingerprint, '')
                       ) AS last_seen_at,
                       ROW_NUMBER() OVER (
                           PARTITION BY COALESCE(error_class, 0), COALESCE(error_fingerprint, '')
                           ORDER BY started_at DESC
                       ) AS sample_rank
                FROM {Schema}runs
                WHERE tenant_id = @tenant_id
                  AND kind <> @kind_eval
                  AND status = @status_failed
                  AND (@agent_name IS NULL OR agent_name = @agent_name)
                  AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            ),
            samples AS (
                SELECT error_class, error_fingerprint, cluster_count, last_seen_at,
                       id AS sample_run_id, COALESCE(error_message, '') AS sample_message
                FROM failed
                WHERE sample_rank = 1
            ),
            ranked AS (
                SELECT *,
                       ROW_NUMBER() OVER (PARTITION BY error_class ORDER BY cluster_count DESC, last_seen_at DESC) AS cluster_rank
                FROM samples
            )
            SELECT error_class, error_fingerprint, cluster_count, sample_message, sample_run_id, last_seen_at
            FROM ranked
            WHERE cluster_rank <= @top_clusters
            ORDER BY error_class, cluster_count DESC;
            
            -- Seventh result set: breakdown by user. Runs carrying no
            -- user stay OUT of this list but remain in the totals, exactly as
            -- runs with an unknown model do. APPENDED after the existing sets so
            -- their positions in SqlRunStore hold.
            SELECT user_id,
                   COUNT(*),
                   COUNT(*) FILTER (WHERE status = @status_failed),
                   {TreeSum("total_tokens", null, true)},
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                        THEN NULL ELSE {CostTotal(null)} END
            FROM {Schema}runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND user_id IS NOT NULL
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY user_id
            ORDER BY COUNT(*) DESC, user_id
            LIMIT @max_agents;

            -- Eighth result set: breakdown by label. json_each is the
            -- counterpart of PostgreSQL's jsonb_each_text, so a run carrying
            -- three labels contributes to THREE rows.
            -- 🚨 These rows therefore do NOT sum to TotalRuns, unlike every other
            -- breakdown: a label set is not a partition of the runs.
            SELECT kv.key,
                   kv.value,
                   COUNT(*),
                   COUNT(*) FILTER (WHERE r.status = @status_failed),
                   {TreeSum("total_tokens", "r", true)},
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, "r")} = 0
                        THEN NULL ELSE {CostTotal("r")} END
            FROM {Schema}runs AS r, json_each(r.labels) AS kv
            WHERE r.tenant_id = @tenant_id
              AND r.kind <> @kind_eval
              AND r.labels IS NOT NULL
              AND (@agent_name IS NULL OR r.agent_name = @agent_name)
              AND (@started_after IS NULL OR r.started_at > @started_after)
            {runListAttributionFilter}
            GROUP BY kv.key, kv.value
            ORDER BY COUNT(*) DESC, kv.key, kv.value
            LIMIT @max_agents;
""";

        // --- Conversations (chat history) ---

        UpsertConversation = $"""
            INSERT INTO {Schema}conversations (id, tenant_id, agent_name, created_at, updated_at)
            VALUES (@id, @tenant_id, @agent_name, @now, @now)
            ON CONFLICT (id) DO UPDATE
                SET updated_at = excluded.updated_at;
            """;

        // --- Conversation branching ---
        // See PostgresQueries for the rationale and column meanings.
        // 🚨 Table names carry a PREFIX: {Schema} is not a schema, it
        // is a prefix.

        // --- Run inputs ---

        InsertRunInput = $"""
            INSERT INTO {Schema}run_inputs (run_id, tenant_id, messages, created_at, parameters)
            VALUES (@run_id, @tenant_id, @messages, @created_at, @parameters)
            ON CONFLICT (run_id) DO NOTHING;
            """;

        // --- Tool invocations ---

        SelectToolUsage = $"""
            SELECT t.tool_name,
                   COUNT(*),
                   COUNT(*) FILTER (WHERE t.error IS NOT NULL),
                   AVG(t.duration_ms),
                   MAX(t.created_at)
            FROM {Schema}tool_invocations t
            JOIN {Schema}runs r ON r.id = t.run_id
            WHERE r.tenant_id = @tenant_id
              AND (@started_after IS NULL OR r.started_at > @started_after)
            GROUP BY t.tool_name
            ORDER BY COUNT(*) DESC, t.tool_name
            LIMIT @max_tools;
            """;

        // --- Experiments ---

        const string experimentColumns = """
            id, tenant_id, name, agent_name, variants, status, assignment_key, started_at, ended_at, updated_at,
            canary_policy, rollback_reason
            """;

        SelectExperiments = $"""
            SELECT {experimentColumns}
            FROM {Schema}experiments
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        SelectExperiment = $"""
            SELECT {experimentColumns}
            FROM {Schema}experiments
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        SelectRunningExperiment = $"""
            SELECT {experimentColumns}
            FROM {Schema}experiments
            WHERE tenant_id = @tenant_id AND agent_name = @agent_name AND status = 1;
            """;

        SelectRunningExperimentsWithCanary = $"""
            SELECT {experimentColumns}
            FROM {Schema}experiments
            WHERE status = 1 AND canary_policy IS NOT NULL;
            """;

        // canary_policy/rollback_reason are DELIBERATELY NOT in the SET list:
        // a Draft edit (SaveAsync) must not erase a rule already defined by
        // SetCanaryPolicyAsync.
        UpsertExperiment = $"""
            INSERT INTO {Schema}experiments (id, tenant_id, name, agent_name, variants, status, assignment_key, updated_at)
            VALUES (@id, @tenant_id, @name, @agent_name, @variants, 0, @assignment_key, @updated_at)
            ON CONFLICT (tenant_id, name) DO UPDATE SET
                agent_name     = excluded.agent_name,
                variants       = excluded.variants,
                assignment_key = excluded.assignment_key,
                updated_at     = excluded.updated_at
            WHERE {Schema}experiments.status = 0
            RETURNING id;
            """;

        StartExperiment = $"""
            UPDATE {Schema}experiments
            SET status = 1, started_at = @now, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name AND status = 0
            RETURNING id;
            """;

        StopExperiment = $"""
            UPDATE {Schema}experiments
            SET status = 2, ended_at = @now, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name AND status = 1
            RETURNING id;
            """;

        // Runs INDEPENDENTLY of status (Draft or Running) -- unlike SaveAsync.
        SetExperimentCanaryPolicy = $"""
            UPDATE {Schema}experiments
            SET canary_policy = @canary_policy, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name
            RETURNING id;
            """;

        AdvanceExperimentCanaryRamp = $"""
            UPDATE {Schema}experiments
            SET variants = @variants, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name AND status = 1
            RETURNING id;
            """;

        RollbackExperimentCanary = $"""
            UPDATE {Schema}experiments
            SET variants = @variants, status = 2, ended_at = @now, rollback_reason = @rollback_reason, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name AND status = 1
            RETURNING id;
            """;

        // run_avg_scores: FIRST the average per run, THEN the average of those
        // averages per variant -- the SAME rationale as PostgreSQL's identical
        // CTE.
        SelectExperimentResults = $"""
            WITH run_avg_scores AS (
                SELECT run_id, AVG(value) AS avg_score
                FROM {Schema}run_scores
                -- RunScore.MessageId is "if EMPTY, the score belongs to the
                -- whole run" -- empty covers both NULL and ''. Matching only
                -- NULL would drop a '' row out of the arm average while the
                -- score summary still counted it as run-level.
                WHERE tenant_id = @tenant_id AND kind = @score_kind_numeric
                  AND (message_id IS NULL OR message_id = '')
                GROUP BY run_id
            )
            SELECT r.variant,
                   MAX(r.agent_version),
                   COUNT(*),
                   COUNT(*) FILTER (WHERE r.status = @status_completed),
                   COUNT(*) FILTER (WHERE r.status = @status_failed),
                   COUNT(*) FILTER (WHERE r.status = @status_canceled),
                   {TreeSum("input_tokens", "r", true)},
                   {TreeSum("output_tokens", "r", true)},
                   {TreeSum("total_tokens", "r", true)},
                   AVG(CASE WHEN r.completed_at IS NOT NULL
                            THEN (julianday(r.completed_at) - julianday(r.started_at)) * 86400000.0 END),
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, "r")} = 0
                        THEN NULL ELSE {CostTotal("r")} END,
                   {CostCurrencyLabel("r")},
                   AVG(s.avg_score),
                   -- The currencies the arm's cost is in.
                   {CostCurrencyCount("r")}
            FROM {Schema}runs r
            LEFT JOIN run_avg_scores s ON s.run_id = r.id
            WHERE r.tenant_id = @tenant_id AND r.experiment_id = @experiment_id AND r.variant IS NOT NULL
            GROUP BY r.variant;
            """;

        // 🚨 There is no generate_series; a recursive CTE is used instead.
        // Since timestamps are already yyyy-MM-ddTHH:mm:ss.fffffffZ text,
        // strftime/datetime work directly (SqliteDialect.AddTimestamp). Empty
        // buckets are also returned: otherwise a gap in the chart would look
        // like "zero" instead of "no data".
        // The recursion stops on the TEXT of the next bucket, the same comparison the final WHERE makes.
        // Reading @to_ts through datetime() instead rounds its fraction to a millisecond, and the last
        // instant of the year 9999 (…59.9999999) rounds past the end of the range the date functions
        // hold: SQLite 3.44 answers NULL for it, the comparison never holds, and the series stops after
        // its first bucket. A next bucket past 9999 is NULL as well and ends the walk the same way.
        // One filter for the buckets and for the series' currency count: a copy
        // that drifted would count the currencies of other runs than the ones it adds.
        var timeSeriesFilter = """
                WHERE tenant_id = @tenant_id
                  AND started_at >= @from_ts AND started_at < @to_ts
                  AND (@agent_name IS NULL OR agent_name = @agent_name)
                  AND (@model_id   IS NULL OR model_id   = @model_id)
                  AND (@kind       IS NULL OR kind       = @kind)
            """;

        SelectRunTimeSeries = $"""
            WITH RECURSIVE buckets(bucket) AS (
                SELECT CASE WHEN @bucket_unit = 'hour'
                            THEN strftime('%Y-%m-%dT%H:00:00.0000000Z', @from_ts)
                            ELSE strftime('%Y-%m-%dT00:00:00.0000000Z', @from_ts)
                       END
                UNION ALL
                SELECT CASE WHEN @bucket_unit = 'hour'
                            THEN strftime('%Y-%m-%dT%H:00:00.0000000Z', datetime(bucket, '+1 hour'))
                            ELSE strftime('%Y-%m-%dT00:00:00.0000000Z', datetime(bucket, '+1 day'))
                       END
                FROM buckets
                WHERE (CASE WHEN @bucket_unit = 'hour'
                            THEN strftime('%Y-%m-%dT%H:00:00.0000000Z', datetime(bucket, '+1 hour'))
                            ELSE strftime('%Y-%m-%dT00:00:00.0000000Z', datetime(bucket, '+1 day'))
                       END) < @to_ts
            ),
            matched AS (
                SELECT (CASE WHEN @bucket_unit = 'hour'
                             THEN strftime('%Y-%m-%dT%H:00:00.0000000Z', started_at)
                             ELSE strftime('%Y-%m-%dT00:00:00.0000000Z', started_at)
                        END) AS bucket,
                       COUNT(*) AS runs,
                       COUNT(*) FILTER (WHERE status = @status_failed) AS failed_runs,
                       {TreeSum("input_tokens", null, true)} AS input_tokens,
                       {TreeSum("output_tokens", null, true)} AS output_tokens,
                       CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                            THEN NULL ELSE {CostTotal(null)} END AS cost,
                       AVG(CASE WHEN completed_at IS NOT NULL
                                THEN (julianday(completed_at) - julianday(started_at)) * 86400000.0 END) AS avg_duration_ms
                FROM {Schema}runs
            {timeSeriesFilter}
                GROUP BY bucket
            ),
            -- A point carries no currency, so the WHOLE series is judged as one.
            series AS (
                SELECT {CostCurrencyCount(null)} AS currencies
                FROM {Schema}runs
            {timeSeriesFilter}
            )
            SELECT buckets.bucket,
                   COALESCE(matched.runs, 0),
                   COALESCE(matched.failed_runs, 0),
                   COALESCE(matched.input_tokens, 0),
                   COALESCE(matched.output_tokens, 0),
                   matched.cost,
                   matched.avg_duration_ms,
                   series.currencies
            FROM buckets
            CROSS JOIN series
            LEFT JOIN matched ON matched.bucket = buckets.bucket
            WHERE buckets.bucket < @to_ts
              AND @bucket_step >= 0
            ORDER BY buckets.bucket;
            """;

        // --- Spans ---

        // 🚨 SQLite's multi-argument min()/max() returns NULL if any argument
        // is NULL (the opposite of PostgreSQL's GREATEST/LEAST); this is why
        // the same CASE chain as SQL Server is used.
        //
        // The header is unique on the (tenant, run) pair; a second write for the run keeps
        // the W3C id of that write, because the W3C id is the caller's to choose and
        // several runs can carry the same one.
        UpsertTrace = $"""
            INSERT INTO {Schema}traces (id, tenant_id, trace_id, run_id, started_at, ended_at)
            VALUES (@id, @tenant_id, @trace_id, @run_id, @started_at, @ended_at)
            ON CONFLICT (tenant_id, run_id) DO UPDATE
                SET trace_id   = excluded.trace_id,
                    started_at = CASE WHEN excluded.started_at IS NULL THEN {Schema}traces.started_at
                                      WHEN {Schema}traces.started_at IS NULL THEN excluded.started_at
                                      WHEN excluded.started_at < {Schema}traces.started_at THEN excluded.started_at
                                      ELSE {Schema}traces.started_at END,
                    ended_at   = CASE WHEN excluded.ended_at IS NULL THEN {Schema}traces.ended_at
                                      WHEN {Schema}traces.ended_at IS NULL THEN excluded.ended_at
                                      WHEN excluded.ended_at > {Schema}traces.ended_at THEN excluded.ended_at
                                      ELSE {Schema}traces.ended_at END
            RETURNING id;
            """;

        UpsertSpan = $"""
            INSERT INTO {Schema}spans
                (id, trace_id, parent_span_id, span_id, name, kind, started_at, ended_at, attributes, status)
            VALUES
                (@id, @trace_id, @parent_span_id, @span_id, @name, @kind, @started_at, @ended_at, @attributes, @status)
            ON CONFLICT (id) DO UPDATE
                SET ended_at   = excluded.ended_at,
                    attributes = excluded.attributes,
                    status     = excluded.status;
            """;

        // --- Tool approval rules ---

        // 🚨 New columns are ALWAYS appended at the end: SqlToolApprovalRuleStore.ReadRule
        // reads argument_conditions by fixed ordinal 7.
        const string approvalColumns = """
            id, tenant_id, agent_name, tool_name, arguments_hash, created_by, created_at, argument_conditions, source_fingerprint
            """;

        // A second rule for the same scope is not opened; the existing record
        // is returned. The constraint is an expression index with COALESCE:
        // like PostgreSQL, SQLite does NOT count NULLs as equal to each
        // other. conditions_hash joined the key so a data-rule
        // condition set is bound by the same rule as arguments_hash, and
        // source_fingerprint joined it so a rule for a server that
        // moved to another endpoint is a new rule.
        InsertToolApprovalRule = $"""
            INSERT INTO {Schema}tool_approval_rules ({approvalColumns}, conditions_hash)
            VALUES (@id, @tenant_id, @agent_name, @tool_name, @arguments_hash, @created_by, @created_at, @argument_conditions, @source_fingerprint, @conditions_hash)
            ON CONFLICT (tenant_id, COALESCE(agent_name, ''), tool_name, COALESCE(arguments_hash, ''), COALESCE(conditions_hash, ''), COALESCE(source_fingerprint, ''))
                DO UPDATE SET tool_name = {Schema}tool_approval_rules.tool_name
            RETURNING {approvalColumns};
            """;

        // --- MCP servers ---

        UpsertMcpServer = $"""
            INSERT INTO {Schema}mcp_servers ({McpServerColumns})
            VALUES
                (@id, @tenant_id, @name, @description, @endpoint, @transport,
                 @headers, @enabled, @requires_approval, @now, @now,
                 @oauth_enabled, @oauth_client_id, @oauth_client_secret_configuration_key, @oauth_scopes, @oauth_authorization_mode,
                 @header_configuration_keys)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET description                          = excluded.description,
                    endpoint                              = excluded.endpoint,
                    transport                              = excluded.transport,
                    headers                                = excluded.headers,
                    enabled                                = excluded.enabled,
                    requires_approval                      = excluded.requires_approval,
                    updated_at                              = excluded.updated_at,
                    oauth_enabled                           = excluded.oauth_enabled,
                    oauth_client_id                         = excluded.oauth_client_id,
                    oauth_client_secret_configuration_key   = excluded.oauth_client_secret_configuration_key,
                    oauth_scopes                            = excluded.oauth_scopes,
                    oauth_authorization_mode                = excluded.oauth_authorization_mode,
                    header_configuration_keys               = excluded.header_configuration_keys
            RETURNING {McpServerColumns};
            """;

        // --- Tenants ---

        UpsertTenantDescriptor = $"""
            INSERT INTO {Schema}tenants (id, slug, display_name, created_at)
            VALUES (@id, @slug, @display_name, @created_at)
            ON CONFLICT (slug) DO UPDATE
                SET display_name = excluded.display_name
            RETURNING id, slug, display_name, created_at;
            """;

        // --- Attachments ---

        const string attachmentColumns = """
            id, tenant_id, session_id, run_id, file_name, media_type, byte_size, sha256, created_by, created_at
            """;

        SelectAttachments = $"""
            SELECT {attachmentColumns}
            FROM {Schema}attachments
            WHERE tenant_id = @tenant_id
              AND (@session_id IS NULL OR session_id = @session_id)
            ORDER BY created_at DESC, id DESC
            LIMIT @take OFFSET @skip;
            """;

        DeleteAttachment = $"""
            DELETE FROM {Schema}attachments
            WHERE tenant_id = @tenant_id AND id = @id
            RETURNING external_uri;
            """;

        DeleteAttachmentsBySession = $"""
            DELETE FROM {Schema}attachments
            WHERE tenant_id = @tenant_id AND session_id = @session_id
            RETURNING external_uri;
            """;

        // --- Persistent agent file memory ---

        UpsertAgentFile = $"""
            INSERT INTO {Schema}agent_files (id, tenant_id, agent_name, path, content, created_at, updated_at)
            VALUES (@id, @tenant_id, @agent_name, @path, @content, @now, @now)
            ON CONFLICT (tenant_id, agent_name, path) DO UPDATE
                SET content    = excluded.content,
                    updated_at = excluded.updated_at;
            """;

        // Work Item A: the prefix, depth limit, and glob go down to
        // SQL. SQLite carries no native regex; the regex_pattern parameter is
        // sent to keep the same call shape as PostgresQueries but is NOT USED
        // here -- the final match is always done client-side with .NET Regex.
        // LIKE is case-sensitive (the `case_sensitive_like` pragma opened by
        // SqliteDataSource); otherwise it would diverge from the other two
        // providers' (Ordinal) behavior.
        SelectAgentFilesFiltered = $"""
            SELECT path, content
            FROM {Schema}agent_files
            WHERE tenant_id = @tenant_id AND agent_name = @agent_name
              AND path LIKE @prefix_like ESCAPE '\'
              AND (@prefix_deep_like IS NULL OR path NOT LIKE @prefix_deep_like ESCAPE '\')
              AND (@name_like IS NULL OR path LIKE @name_like ESCAPE '\')
            ORDER BY path;
            """;

        // The session workspace is measured by the bytes the text takes (UTF-8).
        SelectAgentFileTreeUsage = $"""
            SELECT COUNT(*), COALESCE(SUM(length(CAST(content AS BLOB))), 0)
            FROM {Schema}agent_files
            WHERE tenant_id = @tenant_id AND path LIKE @prefix_like ESCAPE '\';
            """;

        // --- Workflows ---

        // A name with no current row (new, or deleted and saved again) continues from the
        // highest version in the history, so a number is never given to a second content.
        UpsertWorkflow = $"""
            INSERT INTO {Schema}workflows (id, tenant_id, name, version, definition, created_at, updated_at)
            VALUES (@id, @tenant_id, @name,
                    (SELECT COALESCE(MAX(version), 0) + 1
                       FROM {Schema}workflow_definition_versions
                      WHERE tenant_id = @tenant_id AND name = @name),
                    @definition, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET version    = {Schema}workflows.version + 1,
                    definition = excluded.definition,
                    updated_at = excluded.updated_at
            RETURNING version, updated_at;
            """;

        // --- Audit log ---

        SelectAuditLog = $"""
            SELECT id, tenant_id, actor, action, entity, before, after, created_at, prev_hash, hash, key_id
            FROM {Schema}audit_log
            WHERE tenant_id = @tenant_id
              AND (@actor      IS NULL OR actor  = @actor)
              AND (@action     IS NULL OR action = @action)
              AND (@entity     IS NULL OR entity = @entity)
              AND (@started_after  IS NULL OR created_at > @started_after)
              AND (@started_before IS NULL OR created_at < @started_before)
            ORDER BY created_at DESC, id DESC
            LIMIT @take;
            """;

        // --- Audit hash chain ---

        // 🚨 Ordered by `rowid`, NOT `(created_at, id)` — see PostgreSQL
        // 0031_audit_chain.sql for why timestamp/uuid ordering is wrong here.
        // SQLite's `audit_log` keeps its implicit rowid (the primary key is
        // `id TEXT`, not `INTEGER PRIMARY KEY`, so it does not alias rowid and
        // the table is not `WITHOUT ROWID`); rowid already assigns strictly
        // increasing values in insertion order with no schema change needed.
        SelectLastAuditHash = $"""
            SELECT hash, key_id
            FROM {Schema}audit_log
            WHERE tenant_id = @tenant_id
            ORDER BY rowid DESC
            LIMIT 1;
            """;

        SelectAuditChain = $"""
            SELECT id, tenant_id, actor, action, entity, before, after, created_at, prev_hash, hash, key_id
            FROM {Schema}audit_log
            WHERE tenant_id = @tenant_id
              AND hash IS NOT NULL
              AND (@started_after  IS NULL OR created_at >= @started_after)
              AND (@started_before IS NULL OR created_at <= @started_before)
            ORDER BY rowid;
            """;

        // --- Scheduling and job queue ---

        UpsertJobSchedule = $"""
            INSERT INTO {Schema}job_schedules ({ScheduleColumns})
            VALUES (@id, @tenant_id, @name, @handler_key, @target_name, @cron, @time_zone, @payload, @enabled,
                    @next_run_at, @last_run_at, @created_by, @created_at, @updated_at, @lane)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET handler_key = excluded.handler_key,
                    target_name = excluded.target_name,
                    cron        = excluded.cron,
                    time_zone   = excluded.time_zone,
                    payload     = excluded.payload,
                    enabled     = excluded.enabled,
                    next_run_at = excluded.next_run_at,
                    last_run_at = excluded.last_run_at,
                    updated_at  = excluded.updated_at,
                    lane        = excluded.lane
            RETURNING {ScheduleColumns};
            """;

        SelectDueJobSchedules = $"""
            SELECT {ScheduleColumns}
            FROM {Schema}job_schedules
            WHERE enabled = 1 AND cron IS NOT NULL AND next_run_at IS NOT NULL AND next_run_at <= @as_of;
            """;

        // --- Inbound triggers ---

        UpsertInboundTrigger = $"""
            INSERT INTO {Schema}inbound_triggers ({InboundTriggerColumns})
            VALUES (@id, @tenant_id, @name, @target_kind, @target_name, @signing_secret_configuration_name,
                    @payload_mode, @payload_path, @enabled, @created_at, @updated_at)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET target_kind                        = excluded.target_kind,
                    target_name                         = excluded.target_name,
                    signing_secret_configuration_name   = excluded.signing_secret_configuration_name,
                    payload_mode                        = excluded.payload_mode,
                    payload_path                         = excluded.payload_path,
                    enabled                              = excluded.enabled,
                    updated_at                           = excluded.updated_at
            RETURNING {InboundTriggerColumns};
            """;

        // Ids are generated on the C# side; the two JSON arrays are opened
        // with json_each and matched on key (0-based index).
        InsertJobItems = $"""
            INSERT INTO {Schema}job_items (id, job_id, seq, input, status)
            SELECT ids.value, @job_id, ids.key, inputs.value, 0
            FROM json_each(@ids) AS ids
            JOIN json_each(@inputs) AS inputs ON inputs.key = ids.key;
            """;

        // 🚨 FOR UPDATE SKIP LOCKED IS NOT NEEDED: SQLite is a single writer,
        // a second worker's write can never nest inside another anyway.
        LeaseJob = $"""
            UPDATE {Schema}jobs
               SET status = 1, lease_owner = @owner, lease_until = @lease_until, attempt = attempt + 1,
                   started_at = COALESCE(started_at, @now)
             WHERE id = (
                   SELECT id FROM {Schema}jobs
                    WHERE ((status = 0 AND scheduled_for <= @now)
                       OR (status IN (1, 2) AND lease_until < @lease_now))
                      AND (@lanes IS NULL OR EXISTS (SELECT 1 FROM json_each(@lanes) WHERE value = lane))
                    ORDER BY scheduled_for
                    LIMIT 1)
            RETURNING {JobColumns};
            """;

        // The same statement with per-tenant ceilings; the rule, and the single uncorrelated subquery that finds the
        // (tenant, key) pairs at a ceiling, are the PostgreSQL text's. @cap_rows is one JSON array, a row of
        // {"k": handler key, "g": ceiling number, "m": ceiling size} for each handler key. SQLite is a single writer, so
        // the count and the lease cannot interleave with another worker's: a ceiling holds exactly here.
        LeaseJobWithTenantCaps = $"""
            UPDATE {Schema}jobs
               SET status = 1, lease_owner = @owner, lease_until = @lease_until, attempt = attempt + 1,
                   started_at = COALESCE(started_at, @now)
             WHERE id = (
                   SELECT j.id FROM {Schema}jobs AS j
                    WHERE ((j.status = 0 AND j.scheduled_for <= @now)
                       OR (j.status IN (1, 2) AND j.lease_until < @lease_now))
                      AND (@lanes IS NULL OR EXISTS (SELECT 1 FROM json_each(@lanes) WHERE value = j.lane))
                      AND NOT (EXISTS (SELECT 1 FROM json_each(@cap_rows) WHERE json_extract(value, '$.k') = j.handler_key)
                           AND (j.tenant_id, j.handler_key) IN (
                                SELECT counted.tenant_id, json_extract(member.value, '$.k')
                                  FROM (SELECT held.tenant_id,
                                               json_extract(own.value, '$.g') AS grp,
                                               json_extract(own.value, '$.m') AS max_leased
                                          FROM {Schema}jobs AS held
                                          JOIN json_each(@cap_rows) AS own
                                            ON json_extract(own.value, '$.k') = held.handler_key
                                         WHERE held.status IN (1, 2)
                                           AND held.lease_until >= @lease_now
                                         GROUP BY held.tenant_id, grp, max_leased
                                        HAVING COUNT(*) >= max_leased) AS counted
                                  JOIN json_each(@cap_rows) AS member
                                    ON json_extract(member.value, '$.g') = counted.grp))
                    ORDER BY j.scheduled_for
                    LIMIT 1)
            RETURNING {JobColumns};
            """;

        SelectJobs = $"""
            SELECT {JobColumns}
            FROM {Schema}jobs
            WHERE (@tenant_id   IS NULL OR tenant_id   = @tenant_id)
              AND (@handler_key IS NULL OR handler_key = @handler_key)
              AND (@status      IS NULL OR status      = @status)
              AND (@schedule_id IS NULL OR schedule_id = @schedule_id)
              AND (@lane        IS NULL OR lane         = @lane)
            ORDER BY created_at DESC, id DESC
            LIMIT @take OFFSET @skip;
            """;

        // 🚨 A data-modifying CTE does not exist in SQLite (same limit as SQL
        // Server). Two separate statements run in a single round trip (one
        // CommandText, one ExecuteNonQuery); the second statement reads the
        // row count affected by the first with changes(). It is idempotent:
        // if the item was already reported (status <> 0), the first UPDATE
        // affects no rows and changes() returns zero.
        ReportJobItem = $"""
            UPDATE {Schema}job_items
               SET status = @status, run_id = @run_id, error = @error
             WHERE job_id = @job_id AND seq = @seq AND status = 0;

            UPDATE {Schema}jobs
               SET done_items   = done_items   + (CASE WHEN @status = 1 THEN changes() ELSE 0 END),
                   failed_items = failed_items + (CASE WHEN @status = 2 THEN changes() ELSE 0 END)
             WHERE id = @job_id;
            """;

        // --- Evaluation (eval) ---

        UpsertEvalSuite = $"""
            INSERT INTO {Schema}eval_suites
                (id, tenant_id, name, description, agent_name, checks, created_at, updated_at)
            VALUES
                (@id, @tenant_id, @name, @description, @agent_name, @checks, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET description = excluded.description,
                    agent_name  = excluded.agent_name,
                    checks      = excluded.checks,
                    updated_at  = excluded.updated_at
            RETURNING {SuiteColumns};
            """;

        // Same rationale as PostgreSQL's InsertEvalCaseWithComputedSeq
        // SQLite 3.35+
        // supports RETURNING (already used in the other eval queries).
        InsertEvalCaseWithComputedSeq = $"""
            INSERT INTO {Schema}eval_cases
                (id, suite_id, seq, query, expected_output, expected_tool_calls, context,
                 source_run_id, source_kind, promoted_at, parameters)
            VALUES
                (@id, @suite_id,
                 COALESCE((SELECT MAX(seq) FROM {Schema}eval_cases WHERE suite_id = @suite_id), -1) + 1,
                 @query, @expected_output, @expected_tool_calls, @context,
                 @source_run_id, @source_kind, @promoted_at, @parameters)
            RETURNING {EvalCaseColumns};
            """;

        InsertEvalRun = $"""
            INSERT INTO {Schema}eval_runs
                (id, tenant_id, suite_id, job_id, status, total, passed, failed, started_at)
            VALUES (@id, @tenant_id, @suite_id, @job_id, 0, @total, 0, 0, @started_at)
            RETURNING {EvalRunColumns};
            """;

        SelectEvalRuns = $"""
            SELECT {EvalRunColumns}
            FROM {Schema}eval_runs
            WHERE (@tenant_id IS NULL OR tenant_id = @tenant_id)
              AND (@suite_id  IS NULL OR suite_id  = @suite_id)
            ORDER BY started_at DESC, id DESC
            LIMIT @take OFFSET @skip;
            """;

        // --- Quota ---

        // 🚨 The conflict target is the expression COALESCE(agent_name, ''):
        // like PostgreSQL, SQLite does NOT count NULLs as equal to each other;
        // a plain (tenant_id, agent_name, period) target would allow the same
        // rule with agent_name NULL to be added an unlimited number of times.
        UpsertQuota = $"""
            INSERT INTO {Schema}quotas ({QuotaColumns})
            VALUES
                (@id, @tenant_id, @agent_name, @period, @max_runs, @max_tokens, @max_cost, @enabled,
                 @created_at, @updated_at)
            ON CONFLICT (tenant_id, COALESCE(agent_name, ''), period) DO UPDATE
               SET max_runs   = excluded.max_runs,
                   max_tokens = excluded.max_tokens,
                   max_cost   = excluded.max_cost,
                   enabled    = excluded.enabled,
                   updated_at = excluded.updated_at
            RETURNING {QuotaColumns};
            """;

        SelectQuotas = $"""
            SELECT {QuotaColumns}
            FROM {Schema}quotas
            WHERE tenant_id = @tenant_id
            ORDER BY COALESCE(agent_name, ''), period;
            """;

        // Consumption is incremented ATOMICALLY. The cost is added with the connection's decimal function: `cost + excluded.cost`
        // makes SQLite read both TEXT amounts as doubles, and `0.1 + 0.2` stayed in the column as 0.30000000000000004.
        AddQuotaUsage = $"""
            INSERT INTO {Schema}quota_usage
                (tenant_id, agent_name, period, period_start, runs, tokens, cost, updated_at)
            VALUES
                (@tenant_id, @agent_name, @period, @period_start, @runs, @tokens, @cost, @updated_at)
            ON CONFLICT (tenant_id, agent_name, period, period_start) DO UPDATE
               SET runs       = {Schema}quota_usage.runs   + excluded.runs,
                   tokens     = {Schema}quota_usage.tokens + excluded.tokens,
                   cost       = {SqliteDecimalFunctions.AddName}({Schema}quota_usage.cost, excluded.cost),
                   updated_at = excluded.updated_at;
            """;

        // For the ',key1,key2,' delimiter rationale see PostgreSQL's
        // TryClaimQuotaThresholdNotification.
        TryClaimQuotaThresholdNotification = $"""
            UPDATE {Schema}quota_usage
               SET notified_thresholds = COALESCE(notified_thresholds, ',') || @key || ','
             WHERE tenant_id = @tenant_id AND agent_name = @agent_name
               AND period = @period AND period_start = @period_start
               AND (notified_thresholds IS NULL OR notified_thresholds NOT LIKE '%,' || @key || ',%');
            """;

        // --- Webhook ---

        UpsertWebhookSubscription = $"""
            INSERT INTO {Schema}webhook_subscriptions ({WebhookSubscriptionColumns})
            VALUES
                (@id, @tenant_id, @name, @url, @events, @secret_configuration_key, @headers, @enabled,
                 @consecutive_failures, @created_at, @updated_at, @header_configuration_keys)
            ON CONFLICT (tenant_id, name) DO UPDATE
               SET url                       = excluded.url,
                   events                    = excluded.events,
                   secret_configuration_key  = excluded.secret_configuration_key,
                   headers                   = excluded.headers,
                   enabled                   = excluded.enabled,
                   consecutive_failures      = excluded.consecutive_failures,
                   updated_at                = excluded.updated_at,
                   header_configuration_keys = excluded.header_configuration_keys
            RETURNING {WebhookSubscriptionColumns};
            """;

        // 🚨 events is a JSON array; the counterpart of PostgreSQL's
        // = ANY(events) expression is an EXACT match over json_each.
        SelectWebhookSubscriptionsForEvent = $"""
            SELECT {WebhookSubscriptionColumns}
            FROM {Schema}webhook_subscriptions
            WHERE tenant_id = @tenant_id
              AND enabled = 1
              AND EXISTS (SELECT 1 FROM json_each(events) WHERE value = @event_type)
            ORDER BY name;
            """;

        // The consecutive-failure counter and auto-disable, and the answer to "did this call switch the
        // subscription off". RETURNING sees only the row AFTER an update and cannot read another table
        // (measured: UPDATE ... FROM ... RETURNING p.x is "no such column", and a CTE or sub-select in
        // RETURNING reads the new row), so the state before the update is told by WHICH statement finds the
        // row: the first one takes a row that is already off (it can never answer true), the second one takes a
        // row that is on and answers whether its own update switched it off. The order matters: the second
        // statement may switch the row off, and the first must not count that row again. The text is two
        // statements, so it runs in one transaction (SqlWebhookStore); both are writes, so the first takes
        // the write lock and no reader is upgraded into SQLITE_BUSY.
        UpdateWebhookSubscriptionOutcome = $"""
            UPDATE {Schema}webhook_subscriptions
               SET consecutive_failures = CASE WHEN @succeeded = 1 THEN 0 ELSE consecutive_failures + 1 END,
                   updated_at = @updated_at
             WHERE id = @id AND enabled = 0;

            UPDATE {Schema}webhook_subscriptions
               SET consecutive_failures = CASE WHEN @succeeded = 1 THEN 0 ELSE consecutive_failures + 1 END,
                   enabled = CASE
                       WHEN @succeeded = 1 THEN enabled
                       WHEN @threshold > 0 AND consecutive_failures + 1 >= @threshold THEN 0
                       ELSE enabled
                   END,
                   updated_at = @updated_at
             WHERE id = @id AND enabled = 1
            RETURNING (NOT enabled) AND (@succeeded = 0);
            """;

        SelectWebhookDeliveries = $"""
            SELECT {WebhookDeliveryColumns}
            FROM {Schema}webhook_deliveries
            WHERE tenant_id = @tenant_id
              AND (@subscription_id IS NULL OR subscription_id = @subscription_id)
              AND (@status          IS NULL OR status          = @status)
            ORDER BY created_at DESC, id DESC
            LIMIT @take OFFSET @skip;
            """;

        // --- Tenant-scoped API keys ---

        InsertApiKey = $"""
            INSERT INTO {Schema}api_keys ({ApiKeyColumns})
            VALUES (@id, @tenant_id, @name, @key_hash, @key_prefix, @scopes, @expires_at, @revoked_at,
                    @last_used_at, @created_at);
            """;

        // Setup health check (ExternalSurfaceGuard): the tenant
        // filter is DELIBERATELY absent. scopes is a JSON array.
        HasApiKeyWithScope = $"""
            SELECT EXISTS (
                SELECT 1 FROM {Schema}api_keys
                WHERE revoked_at IS NULL
                  AND (expires_at IS NULL OR expires_at > @now)
                  AND EXISTS (SELECT 1 FROM json_each(scopes) WHERE value = @scope)
            );
            """;

        // Upsert is identical to PostgreSQL: a single-statement
        // INSERT ... ON CONFLICT ... RETURNING; SQL Server's two-branch
        // pattern is absent here.
        UpsertRetentionPolicy = $"""
            INSERT INTO {Schema}retention_policies
                ({RetentionPolicyColumns})
            VALUES
                (@id, @tenant_id, @target, @max_age_days, @max_rows, @archive, @enabled, @created_at, @updated_at)
            ON CONFLICT (tenant_id, target) DO UPDATE
               SET max_age_days = excluded.max_age_days,
                   max_rows     = excluded.max_rows,
                   archive      = excluded.archive,
                   enabled      = excluded.enabled,
                   updated_at   = excluded.updated_at
            RETURNING {RetentionPolicyColumns};
            """;

        SelectRetentionRuns = $"""
            SELECT {RetentionRunColumns}
            FROM {Schema}retention_runs
            WHERE tenant_id = @tenant_id
              AND (@target IS NULL OR target = @target)
            ORDER BY started_at DESC, id DESC
            LIMIT @take OFFSET @skip;
            """;
        const string voiceSessionColumns =
            "id, tenant_id, session_id, agent_name, started_at, ended_at, turns, input_seconds, output_chars, end_reason, created_by, "
            + "provider, model, live_seconds, duration_cost, character_cost, currency, failed_turns";

        UpsertVoiceSession = $"""
            INSERT INTO {Schema}voice_sessions
                ({voiceSessionColumns})
            VALUES
                (@id, @tenant_id, @session_id, @agent_name, @started_at, @ended_at, @turns, @input_seconds, @output_chars, @end_reason, @created_by,
                 @provider, @model, @live_seconds, @duration_cost, @character_cost, @currency, @failed_turns)
            ON CONFLICT (id) DO UPDATE
               SET ended_at       = excluded.ended_at,
                   turns          = excluded.turns,
                   input_seconds  = excluded.input_seconds,
                   output_chars   = excluded.output_chars,
                   end_reason     = excluded.end_reason,
                   provider       = excluded.provider,
                   model          = excluded.model,
                   live_seconds   = excluded.live_seconds,
                   duration_cost  = excluded.duration_cost,
                   character_cost = excluded.character_cost,
                   currency       = excluded.currency,
                   failed_turns   = excluded.failed_turns;
            """;

        SelectVoiceSessions = $"""
            SELECT {voiceSessionColumns}
            FROM {Schema}voice_sessions
            WHERE tenant_id = @tenant_id
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@session_id IS NULL OR session_id = @session_id)
            ORDER BY started_at DESC, id DESC
            LIMIT @take OFFSET @skip;
            """;

        // -------------------------------------------------------------------
        // Run/message score
        // -------------------------------------------------------------------

        // Upsert is identical to PostgreSQL: message_id is equalized
        // with COALESCE(…, ''), author is DELIBERATELY NOT COALESCED --
        // SQLite also does not count NULLs as equal to each other, so when
        // author is empty (an identity-less setup) each call opens a new row.
        UpsertRunScore = $"""
            INSERT INTO {Schema}run_scores
                ({RunScoreColumns})
            VALUES
                (@id, @tenant_id, @run_id, @message_id, @kind, @value, @comment, @source, @author, @created_at, @name, @text_value, @evaluator_version)
            ON CONFLICT (tenant_id, run_id, COALESCE(message_id, ''), author, name) DO UPDATE
               SET kind              = excluded.kind,
                   value             = excluded.value,
                   text_value        = excluded.text_value,
                   comment           = excluded.comment,
                   source            = excluded.source,
                   created_at        = excluded.created_at,
                   evaluator_version = excluded.evaluator_version
            RETURNING {RunScoreColumns};
            """;

        // -------------------------------------------------------------------
        // Score summary (a query, not a counter)
        // -------------------------------------------------------------------

        // Shared by every breakdown AND the series query below. `prefix` is
        // the table alias with its trailing dot ("s." for the joined ByAgent
        // query), or "" for the single-table ones.
        static string ScoreFilter(string prefix) => $"""
              AND (@from_ts IS NULL OR {prefix}created_at >= @from_ts)
              AND (@to_ts IS NULL OR {prefix}created_at < @to_ts)
              AND (@score_name IS NULL OR {prefix}name = @score_name)
              AND (@source IS NULL OR {prefix}source = @source)
              AND (@author IS NULL OR {prefix}author = @author)
              AND (@target = 0
                   OR (@target = 1 AND ({prefix}message_id IS NULL OR {prefix}message_id = ''))
                   OR (@target = 2 AND {prefix}message_id IS NOT NULL AND {prefix}message_id <> ''))
            """;

        // The ByAgent query joins `runs` directly, so its agent filter is a
        // plain column comparison; the other four have no such join and reach
        // the agent name through a subquery instead.
        var scoreAgentFilterViaSubquery = $"""
              AND (@agent_name IS NULL OR run_id IN (SELECT id FROM {Schema}runs WHERE tenant_id = @tenant_id AND agent_name = @agent_name))
            """;

        SelectRunScoreSummary = $"""
            SELECT name,
                   kind,
                   COUNT(*),
                   COUNT(*) - COUNT(value),
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}run_scores
            WHERE tenant_id = @tenant_id
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY name, kind
            ORDER BY COUNT(*) DESC, name
            LIMIT @max_rows;

            -- Second result set: this breakdown's category counts. Fetched
            -- UNBOUNDED (no LIMIT here) and capped per name in code, because
            -- the cap is PER GROUP, not over the whole result set.
            SELECT name,
                   text_value,
                   COUNT(*)
            FROM {Schema}run_scores
            WHERE tenant_id = @tenant_id
              AND kind = @kind_categorical
              AND text_value IS NOT NULL
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY name, text_value
            ORDER BY name, COUNT(*) DESC;

            -- Third result set: breakdown by author. Scores with no author
            -- (an identity-less setup) are excluded.
            SELECT author,
                   kind,
                   COUNT(*),
                   COUNT(*) - COUNT(value),
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}run_scores
            WHERE tenant_id = @tenant_id
              AND author IS NOT NULL AND author <> ''
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY author, kind
            ORDER BY COUNT(*) DESC, author
            LIMIT @max_rows;

            -- Fourth result set: breakdown by source.
            SELECT source,
                   kind,
                   COUNT(*),
                   COUNT(*) - COUNT(value),
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}run_scores
            WHERE tenant_id = @tenant_id
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY source, kind
            ORDER BY COUNT(*) DESC, source
            LIMIT @max_rows;

            -- Fifth result set: breakdown by the agent that produced the
            -- scored run (a score itself carries no agent name).
            SELECT r.agent_name,
                   s.kind,
                   COUNT(*),
                   COUNT(*) - COUNT(s.value),
                   AVG(s.value),
                   MIN(s.value),
                   MAX(s.value)
            FROM {Schema}run_scores AS s
            JOIN {Schema}runs AS r ON r.tenant_id = s.tenant_id AND r.id = s.run_id
            WHERE s.tenant_id = @tenant_id
            {ScoreFilter("s.")}
              AND (@agent_name IS NULL OR r.agent_name = @agent_name)
            GROUP BY r.agent_name, s.kind
            ORDER BY COUNT(*) DESC, r.agent_name
            LIMIT @max_rows;
            """;

        // strftime('%w', x) returns the weekday (0 = Sunday .. 6 = Saturday);
        // (%w + 6) % 7 maps it to "days since Monday", matching
        // RunScoreBucketing.Truncate without a locale-dependent setting.
        static string BucketExpr(string prefix) => $"""
            (CASE @bucket_unit
                 WHEN 'hour' THEN strftime('%Y-%m-%dT%H:00:00.0000000Z', {prefix}created_at)
                 WHEN 'day'  THEN strftime('%Y-%m-%dT00:00:00.0000000Z', {prefix}created_at)
                 ELSE strftime('%Y-%m-%dT00:00:00.0000000Z',
                               date({prefix}created_at, '-' || ((CAST(strftime('%w', {prefix}created_at) AS INTEGER) + 6) % 7) || ' days'))
             END)
            """;

        // A single result set, run only when RunScoreQuery.Bucket is given
        // (154: no cost when it is not). Buckets with no
        // matching score are NOT produced -- a sparse series, unlike
        // SelectRunTimeSeries.
        SelectRunScoreSeries = $"""
            SELECT {BucketExpr(string.Empty)} AS bucket,
                   name,
                   kind,
                   COUNT(*),
                   COUNT(*) - COUNT(value),
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}run_scores
            WHERE tenant_id = @tenant_id
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY bucket, name, kind
            ORDER BY bucket, name;
            """;

        // Upsert is identical to PostgreSQL.
        AcquireSingletonLease = $"""
            INSERT INTO {Schema}singleton_leases (name, owner_id, expires_at, updated_at)
            VALUES (@name, @owner_id, {LeaseInstant("lease_until")}, {LeaseNow})
            ON CONFLICT (name) DO UPDATE SET
                owner_id   = excluded.owner_id,
                expires_at = excluded.expires_at,
                updated_at = excluded.updated_at
            WHERE {Schema}singleton_leases.owner_id = excluded.owner_id
               OR {Schema}singleton_leases.expires_at < @lease_now
            RETURNING name;
            """;

        // Rate-limit window counter. Same upsert as PostgreSQL. The
        // timestamp is the fixed-width UTC text AddTimestamp writes, so comparing and MAX()
        // order by time; scalar MAX(a, b) is the two-argument form.
        IncrementRateLimitCounter = $"""
            INSERT INTO {Schema}rate_limit_counters (partition_key, window_start, permit_count)
            VALUES (@partition_key, @window_start, 1)
            ON CONFLICT (partition_key) DO UPDATE SET
                permit_count = CASE
                    WHEN excluded.window_start > {Schema}rate_limit_counters.window_start THEN 1
                    ELSE {Schema}rate_limit_counters.permit_count + 1
                END,
                window_start = MAX({Schema}rate_limit_counters.window_start, excluded.window_start)
            RETURNING window_start, permit_count;
            """;

        // Removes the counters whose window is over; see IRateLimitCounterStore.RemoveEndedWindowsAsync. The timestamp is
        // the fixed-width UTC text AddTimestamp writes, so the comparison orders by time.
        RemoveEndedRateLimitCounters = $"""
            DELETE FROM {Schema}rate_limit_counters
             WHERE window_start < @ended_before;
            """;

        // Plain INSERT: a uniqueness violation is caught by
        // SqlDialect.IsUniqueViolation, the caller reads the existing record
        // with SelectIdempotencyKey.
        // 🚨 `key` is a RESERVED word; it is double-quoted as "key".
        InsertIdempotencyKey = $"""
            INSERT INTO {Schema}idempotency_keys (tenant_id, "key", fingerprint, state, created_at)
            VALUES (@tenant_id, @key, @fingerprint, 0, @created_at);
            """;

        SelectIdempotencyKey = $"""
            SELECT state, fingerprint, status_code, content_type, body, run_id, headers, created_at
              FROM {Schema}idempotency_keys
             WHERE tenant_id = @tenant_id AND "key" = @key;
            """;

        CompleteIdempotencyKey = $"""
            UPDATE {Schema}idempotency_keys
               SET state = 2, status_code = @status_code, content_type = @content_type,
                   body = @body, run_id = @run_id, headers = @headers, completed_at = @completed_at
             WHERE tenant_id = @tenant_id AND "key" = @key AND (@reserved_at IS NULL OR (state = 0 AND created_at = @reserved_at));
            """;

        DeleteIdempotencyKey = $"""
            DELETE FROM {Schema}idempotency_keys
             WHERE tenant_id = @tenant_id AND "key" = @key AND (@reserved_at IS NULL OR (state = 0 AND created_at = @reserved_at));
            """;

        TakeOverIdempotencyKey = $"""
            UPDATE {Schema}idempotency_keys
               SET fingerprint = @fingerprint, created_at = @created_at
             WHERE tenant_id = @tenant_id AND "key" = @key AND state = 0 AND created_at <= @cutoff;
            """;

        // The SAME pattern as ClaimOrphanedRuns: closed rows are read via
        // RETURNING. There is NO tenant filter -- this is a maintenance
        // operation.
        ExpirePendingApprovals = $"""
            UPDATE {Schema}pending_approvals
               SET status = @status_expired
             WHERE id IN (
                 SELECT id FROM {Schema}pending_approvals
                 WHERE status = @status_pending AND expires_at < @older_than
                 ORDER BY expires_at ASC
                 LIMIT @max
             )
             RETURNING id, tenant_id, run_id, session_id, request_id, tool_name, arguments, status,
                       decided_by, decided_at, expires_at, created_at, presentation;
            """;

        // The workflow request inbox (see PostgreSQL for the pattern). SQLite
        // accepts a row value in IN (3.15) and RETURNING (3.35).
        SelectWorkflowRequests = BuildSelectWorkflowRequests("LIMIT @take OFFSET @skip;");

        SelectStrandedWorkflowRequests = BuildSelectStrandedWorkflowRequests("", "LIMIT @max;");

        ExpireWorkflowRequests = $"""
            UPDATE {Schema}workflow_requests AS w
               SET status = @status_closed, closed_at = @now
             WHERE (w.run_id, w.request_id) IN (
                       SELECT run_id, request_id FROM {Schema}workflow_requests
                        WHERE status = @status_open AND expires_at IS NOT NULL AND expires_at <= @now
                        ORDER BY expires_at ASC
                        LIMIT @max
                   )
               AND w.status = @status_open
            RETURNING {WorkflowRequestColumns};
            """;

        // -------------------------------------------------------------------
        // Tenant provider bindings (BYOK) and egress policy
        // -------------------------------------------------------------------

        UpsertTenantProviderBinding = $"""
            INSERT INTO {Schema}tenant_provider_bindings
                ({TenantProviderBindingColumns})
            VALUES
                (@tenant_id, @provider_name, @api_key_configuration_name, @endpoint, @updated_at)
            ON CONFLICT (tenant_id, provider_name) DO UPDATE
                SET api_key_configuration_name = excluded.api_key_configuration_name,
                    endpoint = excluded.endpoint,
                    updated_at = excluded.updated_at;
            """;

        UpsertTenantEgressPolicy = $"""
            INSERT INTO {Schema}tenant_egress_policies
                (tenant_id, allowed_providers, updated_at)
            VALUES
                (@tenant_id, @allowed_providers, @updated_at)
            ON CONFLICT (tenant_id) DO UPDATE
                SET allowed_providers = excluded.allowed_providers,
                    updated_at = excluded.updated_at;
            """;

        UpsertTenantToolPolicy = $"""
            INSERT INTO {Schema}tenant_tool_policies
                (tenant_id, allowed_tools, granted_permissions, updated_at)
            VALUES
                (@tenant_id, @allowed_tools, @granted_permissions, @updated_at)
            ON CONFLICT (tenant_id) DO UPDATE
                SET allowed_tools = excluded.allowed_tools,
                    granted_permissions = excluded.granted_permissions,
                    updated_at = excluded.updated_at;
            """;

    }
}
