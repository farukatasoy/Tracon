namespace Tracon;

// SqlServerQueries initializers: Runs.
internal sealed partial class SqlServerQueries
{
    private void InitRunsQueries()
    {
        // --- Runs ---

        // This is an UPSERT (UPDATE-then-INSERT pattern, the same
        // as UpsertConversation). A queued run is first written as Queued;
        // when the worker actually runs the job it is called a second time
        // with the SAME id, and the row is updated in place (no new row is
        // OPENED).
        //
        // 🚨 XLOCK, not UPDLOCK as in the other upserts. The second write sets
        // started_at, which is the key of the clustered index, so the row moves
        // and the entry of runs_pk (whose row locator is that key) is rewritten.
        // An event append (the check of its foreign key) and a read of the run
        // take the shared lock of runs_pk first and the one of the clustered row
        // second. With UPDLOCK this statement held an update lock on both and
        // made them exclusive in the other order, the clustered row first: the
        // reader that held runs_pk waited for the row, this statement waited for
        // the reader, and the server picked a victim (191 of them in 3 000
        // rounds of one start against six appends and six reads). XLOCK takes
        // the exclusive lock on the runs_pk entry at the seek, before the
        // clustered row is touched, so a reader has either finished or waits for
        // the entry while it holds nothing. Moving the row would be avoided by
        // keying the clustered index on a column no write changes, but the list
        // queries order by started_at and the clustered scan is what serves
        // them: a new key made the first page of a run list read 100 times more
        // pages and needed a second, wide index to come back to 5 times.
        InsertRun = InsertRunText(onlyIfQueued: false);
        PromoteQueuedRun = InsertRunText(onlyIfQueued: true);

        // A group of events travels as one JSON array, opened by OPENJSON. The text columns are read as nvarchar(max)
        // and narrowed by the INSERT, so a value that does not fit its column fails the way a single event does
        // instead of being cut. created_at is an ISO 8601 instant in UTC.
        InsertRunEvents = $"""
            INSERT INTO {Schema}.run_events (run_id, seq, type, text, tool_name, tool_call_id, payload, custom_type, created_at)
            SELECT @run_id, e.seq, e.[type], e.[text], e.tool_name, e.tool_call_id, e.payload, e.custom_type, e.created_at
            FROM OPENJSON(@events) WITH (
                seq          bigint            '$.seq',
                [type]       smallint          '$.type',
                [text]       nvarchar(max)     '$.text',
                tool_name    nvarchar(max)     '$.tool_name',
                tool_call_id nvarchar(max)     '$.tool_call_id',
                payload      nvarchar(max)     '$.payload',
                custom_type  nvarchar(max)     '$.custom_type',
                created_at   datetimeoffset(7) '$.created_at'
            ) AS e
            WHERE EXISTS (
                SELECT 1 FROM {Schema}.runs r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR {TenantPredicate("r.tenant_id")}))
            ORDER BY e.seq;
            """;

        // A row that is closed for good is left as it is and the statement affects no row; the store reads the status then to
        // tell a closed row from a missing one.
        UpdateRunCompletion = $"""
            UPDATE {Schema}.runs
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
                   cost_includes_other_models = @cost_includes_other_models,
                   cost_currency  = @cost_currency,
                   pricing_source = @pricing_source,
                   non_token_cost      = @non_token_cost,
                   non_token_currency  = @non_token_currency,
                   non_token_estimated = @non_token_estimated,
                   non_token_unsummed  = @non_token_unsummed,
                   model_id       = COALESCE(@model_id, model_id),
                   model_provider = COALESCE(@model_provider, model_provider)
             WHERE id = @id AND (@tenant_id IS NULL OR {TenantPredicate("tenant_id")})
               AND NOT {RunClosedForGood()};
            """;

        // Never touches model_provider: recalculation resolves the cost of an
        // EXISTING provider attribution, it does not change it.
        UpdateRunCost = $"""
            UPDATE {Schema}.runs
               SET input_cost     = @input_cost,
                   input_price_per_mtok = @input_price_per_mtok,
                   output_cost    = @output_cost,
                   output_price_per_mtok = @output_price_per_mtok,
                   cached_input_cost = @cached_input_cost,
                   cached_input_price_per_mtok = @cached_input_price_per_mtok,
                   cache_write_cost = @cache_write_cost,
                   cache_write_price_per_mtok = @cache_write_price_per_mtok,
                   cache_write_long_price_per_mtok = @cache_write_long_price_per_mtok,
                   cost_includes_other_models = @cost_includes_other_models,
                   cost_currency  = @cost_currency,
                   pricing_source = @pricing_source
             WHERE id = @id AND (@tenant_id IS NULL OR {TenantPredicate("tenant_id")});
            """;

        // Orphaned run reconciliation. Only affects Running and Queued
        // rows (a run waiting in-process for a workflow slot is Queued
        // and still owned by this process); silently updates zero rows for an id
        // that does not exist or is in a different status.
        //
        // The statement also reads the row's cancellation request back. OUTPUT sits
        // after SET and before WHERE (T-SQL), and the statement is a single UPDATE, not an
        // upsert, so the two-branch OUTPUT trap does not apply.
        TouchRunHeartbeat = $"""
            UPDATE {Schema}.runs
               SET heartbeat_at = {LeaseNow}
            OUTPUT inserted.tenant_id, inserted.cancel_requested_at
             WHERE id = @id AND status IN (@status_running, @status_queued);
            """;

        // TOP (@n) = 0 does NOT raise an error (unlike SQL Server's FETCH
        // NEXT); no extra guard is needed. error_fingerprint is a FIXED
        // string ("orphaned") -- the rationale is the same as in the
        // PostgreSQL version, and so is the Queued rule: a Queued
        // row is claimed only when it has a heartbeat.
        ClaimOrphanedRuns = $"""
            UPDATE r
               SET status            = @status_failed,
                   completed_at      = @now,
                   error_type        = N'orphaned',
                   error_message     = N'The process running this run is not responding; last heartbeat: '
                                        + CONVERT(nvarchar(40), COALESCE(heartbeat_at, started_at), 127) + N'.',
                   error_class       = @error_class,
                   error_fingerprint = @error_fingerprint,
                   event_count       = event_count + 1
            OUTPUT inserted.id, inserted.tenant_id, inserted.agent_name, inserted.session_id, inserted.status,
                   inserted.started_at, inserted.completed_at, inserted.is_streaming, inserted.model_id,
                   inserted.kind, inserted.workflow_name, inserted.agent_version, inserted.experiment_id,
                   inserted.variant, inserted.replay_of_run_id, inserted.parent_run_id, inserted.root_run_id,
                   inserted.depth, inserted.event_count, inserted.error_type, inserted.error_message,
                   inserted.error_class, inserted.error_fingerprint, inserted.continued_from_run_id,
                   inserted.cancel_requested_at, inserted.culture
              FROM {Schema}.runs AS r
             WHERE r.id IN (
                       SELECT TOP (@max) id FROM {Schema}.runs
                        WHERE ((status = @status_running AND COALESCE(heartbeat_at, started_at) < {LeaseInstant("stale_before")})
                            OR (status = @status_queued AND heartbeat_at < {LeaseInstant("stale_before")}))
                     ORDER BY COALESCE(heartbeat_at, started_at) ASC
                   );
            """;

        // The counterpart of PostgreSQL's LEFT JOIN LATERAL ... ON TRUE
        // construct is OUTER APPLY. Tree totals are computed ON READ, not
        // stored.
        var treeJoin = $"""
            OUTER APPLY (
                SELECT CAST(COUNT(*) AS int) AS child_count
                FROM {Schema}.runs AS child
                WHERE child.parent_run_id = r.id
            ) AS children
            OUTER APPLY (
                SELECT CAST({TreeSum("input_tokens", "sub", true)} AS bigint)  AS input_tokens,
                       CAST({TreeSum("output_tokens", "sub", true)} AS bigint) AS output_tokens,
                       CAST({TreeSum("total_tokens", "sub", true)} AS bigint)  AS total_tokens,
                       CAST(COUNT(sub.total_tokens) AS bigint)             AS usage_rows,
                       -- 🚨 NOT COALESCE'd to zero, unlike the three above: a
                       -- descendant tree in which nobody reported cache usage
                       -- must read as "not measured", not "measured zero".
                       CAST({TreeSum("cached_input_tokens", "sub", false)} AS bigint)        AS cached_input_tokens,
                       CAST({TreeSum("reasoning_tokens", "sub", false)} AS bigint)           AS reasoning_tokens,
                       CAST({TreeSum("audio_input_tokens", "sub", false)} AS bigint)         AS audio_input_tokens,
                       CAST({TreeSum("audio_output_tokens", "sub", false)} AS bigint)        AS audio_output_tokens,
                       SUM(sub.input_cost)                                 AS cost_input,
                       SUM(sub.output_cost)                                AS cost_output,
                       SUM(sub.cached_input_cost)                          AS cost_cached_input,
                       -- What the descendants wrote into the prompt cache.
                       -- NOT coalesced, like the cache read above; cache_write_cost is the
                       -- FOURTH addend of the tree total, not a subset of input_cost.
                       CAST({TreeSum("cache_write_input_tokens", "sub", false)} AS bigint)      AS cache_write_input_tokens,
                       CAST({TreeSum("cache_write_long_input_tokens", "sub", false)} AS bigint) AS cache_write_long_input_tokens,
                       SUM(sub.cache_write_cost)                           AS cost_cache_write,
                       {CostCurrencyLabel("sub")}                          AS cost_currency,
                       CAST(COALESCE(SUM(CASE WHEN sub.pricing_source = 2 THEN 1 ELSE 0 END), 0) AS bigint) AS unknown_pricing_rows,
                       CAST(COUNT(sub.pricing_source) AS bigint)           AS pricing_rows,
                       -- What the descendants reported beyond tokens. Their own
                       -- totals, NOT terms of the token cost above, and NOT coalesced:
                       -- non_token_unsummed is NULL when no descendant reported anything.
                       SUM(sub.non_token_cost)                             AS non_token_cost,
                       {ReportedCurrencyLabel("sub")}                      AS non_token_currency,
                       CAST(COALESCE(SUM(CASE WHEN sub.non_token_estimated = 1 THEN 1 ELSE 0 END), 0) AS bigint) AS non_token_estimated_rows,
                       CAST(SUM(sub.non_token_unsummed) AS bigint)         AS non_token_unsummed,
                       -- The descendants' currencies the run's own row does not
                       -- carry; the reader adds the own one and leaves a mixed total out.
                       CAST({DescendantCurrencyCount(PricedCurrency, "sub", "own.cost_currency")} AS bigint)       AS cost_currencies,
                       CAST({DescendantCurrencyCount(ReportedCurrency, "sub", "own.non_token_currency")} AS bigint) AS non_token_currencies
                FROM {Schema}.runs AS sub
                -- 🚨 The own row's currencies come in through this inner APPLY: SQL Server
                -- refuses an aggregate whose expression mixes an outer reference (r.*)
                -- with an inner column (measured: "Multiple columns are specified in an
                -- aggregated expression containing an outer reference").
                CROSS APPLY (SELECT {PricedCurrency("r")} AS cost_currency,
                                    {ReportedCurrency("r")} AS non_token_currency) AS own
                WHERE sub.tenant_id = r.tenant_id
                  AND LOWER(sub.tenant_id COLLATE Latin1_General_BIN2) = LOWER(r.tenant_id COLLATE Latin1_General_BIN2)
                  AND sub.root_run_id = r.id
            ) AS tree
            """;

        // attribution filter, written ONCE and reused by the run list
        // and by every result set of the statistics query.
        //
        // 🚨 The NULL check is written as an explicit guard rather than an
        // ISNULL(..., N'<empty object>') wrapper: OPENJSON over NULL is not
        // worth relying on, and a literal brace cannot appear in a single-'$'
        // raw interpolated string anyway. The `key`/`value` columns are
        // BRACKETED -- both are reserved words in T-SQL, unlike PostgreSQL.
        static string AttributionFilter(string prefix) => $"""
                      AND (@user_id IS NULL OR {prefix}user_id = @user_id)
                      AND (@label_key IS NULL
                           OR ({prefix}labels IS NOT NULL
                               AND EXISTS (
                                   SELECT 1 FROM OPENJSON({prefix}labels) AS kv
                                   WHERE kv.[key] = @label_key
                                     AND (@label_value IS NULL OR kv.[value] = @label_value))))
            """;

        var runListAttributionFilter = AttributionFilter("r.");

        // The run list takes any number of statuses and label filters, so those conditions are written per call at the
        // two markers (SqlDialect.LabelFilterCondition). The statistics queries keep the one-label shape above.
        var runListFilters = $"""
                      AND (@user_id IS NULL OR r.user_id = @user_id)
                      {RunLabelFiltersMarker}
            """;
        var statisticsAttributionFilter = AttributionFilter(string.Empty);

        // 🚨 Column order is IDENTICAL to PostgreSQL: SqlRunStore.ReadRun reads
        // by fixed ordinal position, and the two providers share the same
        // reader.
        const string runColumns = """
            r.id, r.tenant_id, r.agent_name, r.session_id, r.status, r.started_at, r.completed_at, r.is_streaming,
            r.input_tokens, r.output_tokens, r.total_tokens, r.event_count, r.error_type, r.error_message, r.model_id,
            r.parent_run_id, r.root_run_id, r.depth,
            children.child_count,
            tree.input_tokens, tree.output_tokens, tree.total_tokens, tree.usage_rows,
            r.kind, r.workflow_name, r.agent_version, r.experiment_id, r.variant,
            r.input_cost, r.output_cost, r.cost_currency, r.pricing_source,
            tree.cost_input, tree.cost_output, tree.cost_currency, tree.unknown_pricing_rows, tree.pricing_rows,
            r.error_class, r.error_fingerprint,
            r.replay_of_run_id,
            r.user_id, r.labels,
            r.cached_input_tokens, r.reasoning_tokens, r.audio_input_tokens, r.audio_output_tokens,
            r.cached_input_cost,
            tree.cached_input_tokens, tree.reasoning_tokens, tree.audio_input_tokens, tree.audio_output_tokens,
            tree.cost_cached_input,
            r.continued_from_run_id,
            r.model_provider, r.input_price_per_mtok, r.output_price_per_mtok, r.cached_input_price_per_mtok,
            r.non_token_cost, r.non_token_currency, r.non_token_estimated, r.non_token_unsummed,
            tree.non_token_cost, tree.non_token_currency, tree.non_token_estimated_rows, tree.non_token_unsummed,
            tree.cost_currencies, tree.non_token_currencies,
            r.cache_write_input_tokens, r.cache_write_long_input_tokens, r.cache_write_cost,
            r.cache_write_price_per_mtok, r.cache_write_long_price_per_mtok,
            tree.cache_write_input_tokens, tree.cache_write_long_input_tokens, tree.cost_cache_write,
            r.cancel_requested_at,
            r.cost_includes_other_models, r.culture
            """;

        SelectRun = $"""
            SELECT {runColumns}
            FROM {Schema}.runs AS r
            {treeJoin}
            WHERE r.id = @id AND {TenantPredicate("r.tenant_id")};
            """;

        SelectRuns = $"""
            SELECT {runColumns}
            FROM {Schema}.runs AS r
            {treeJoin}
            WHERE {TenantPredicate("r.tenant_id")}
              AND (@agent_name IS NULL OR r.agent_name = @agent_name)
              {RunStatusFilterMarker}
              AND (@kind       IS NULL OR r.kind       = @kind)
              AND (@error_type IS NULL OR r.error_type = @error_type)
              AND (
                    -- Session_id is set only on the ROOT run
                    -- A child run's own session_id is NULL. Direct
                    -- equality would match no child run at all when combined
                    -- with "includeChildren=true" -- a row also matches when
                    -- the ROOT of its own tree belongs to this session.
                    @session_id IS NULL
                 OR r.session_id = @session_id
                 OR EXISTS (
                        SELECT 1 FROM {Schema}.runs AS session_root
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
                    -- When a parent filter is given, the root filter is
                    -- DELIBERATELY ignored.
                    (@parent_run_id IS NOT NULL AND r.parent_run_id = @parent_run_id)
                 OR (@parent_run_id IS NULL AND (@only_root_runs = 0 OR r.parent_run_id IS NULL))
              )
              {TakeGuard}
            ORDER BY r.started_at DESC, r.id DESC
            {Paging}
            """;

        // The newest run of every value of one label key. ROW_NUMBER ranks the runs of one value by start (the larger id
        // wins a tie); the status condition looks at the run ranked first and only then is the page cut. The value is read
        // with OPENJSON and the key is a parameter, so no JSON path is built from it. The label column has no index here:
        // the scan is over the rows the tenant condition leaves.
        SelectLatestRunsByLabel = $"""
            SELECT {runColumns}
            FROM (
                SELECT latest.*
                FROM (
                    SELECT r.*,
                           ROW_NUMBER() OVER (PARTITION BY lv.label_value ORDER BY r.started_at DESC, {TextOrderOf("r.id")} DESC) AS latest_rank
                    FROM {Schema}.runs AS r
                    CROSS APPLY (
                        SELECT TOP (1) {ExactText("kv.[value]")} AS label_value
                        FROM OPENJSON(r.labels) AS kv
                        WHERE {ExactText("kv.[key]")} = @group_key + {TextEnd}
                    ) AS lv
                    WHERE {TenantPredicate("r.tenant_id")}
                      AND r.labels IS NOT NULL
                      AND {LatestRunLabelFilterMarker}
                      AND (@agent_name IS NULL OR r.agent_name = @agent_name)
                      AND (@kind       IS NULL OR r.kind       = @kind)
                      AND (@user_id    IS NULL OR r.user_id    = @user_id)
                      AND (@only_root_runs = 0 OR r.parent_run_id IS NULL)
                      {TakeGuard}
                ) AS latest
                WHERE latest.latest_rank = 1
                  {LatestRunStatusFilterMarker}
                ORDER BY latest.started_at DESC, {TextOrderOf("latest.id")} DESC
                OFFSET @skip ROWS FETCH NEXT (CASE WHEN @take < 1 THEN 1 ELSE @take END) ROWS ONLY
            ) AS r
            {treeJoin}
            ORDER BY r.started_at DESC, {TextOrderOf("r.id")} DESC;
            """;

        // scored_runs/positive_rate: matchedRunScoresFilter repeats
        // the SAME filter (tenant/eval/agent/date) as runs -- it is added as a
        // scalar subquery instead of a separate CTE so the existing totals
        // row can be extended with the smallest possible change.
        var matchedRunScoresFilter = $"""
            {Schema}.run_scores rs
            JOIN {Schema}.runs r2 ON r2.id = rs.run_id
            WHERE {TenantPredicate("rs.tenant_id")}
              AND {TenantPredicate("r2.tenant_id")}
              AND r2.kind <> @kind_eval
              AND (@agent_name IS NULL OR r2.agent_name = @agent_name)
              AND (@started_after IS NULL OR r2.started_at > @started_after)
            {AttributionFilter("r2.")}
            """;

        // Four result sets are retrieved in a single round trip.
        SelectRunStatistics = $"""
            SELECT CAST(COUNT(*) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN status = @status_completed THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN status = @status_failed    THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN status = @status_canceled  THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN status = @status_running   THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN status = @status_awaiting  THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST({TreeSum("input_tokens", null, true)} AS bigint),
                   CAST({TreeSum("output_tokens", null, true)} AS bigint),
                   CAST({TreeSum("total_tokens", null, true)} AS bigint),
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                        THEN NULL ELSE {CostTotal(null)} END,
                   {CostCurrencyLabel(null)},
                   CAST(COALESCE(SUM(CASE WHEN pricing_source = @pricing_source_unknown THEN 1 ELSE 0 END), 0) AS bigint),
                   (SELECT CAST(COUNT(DISTINCT rs.run_id) AS bigint) FROM {matchedRunScoresFilter}),
                   -- 🚨 A null value is excluded from the DENOMINATOR too; see
                   -- the note in PostgresQueries.
                   (SELECT CASE WHEN COALESCE(SUM(CASE WHEN rs.kind = @kind_binary AND rs.value IS NOT NULL THEN 1 ELSE 0 END), 0) = 0 THEN NULL
                                ELSE CAST(COALESCE(SUM(CASE WHEN rs.kind = @kind_binary AND rs.value = 1 THEN 1 ELSE 0 END), 0) AS float)
                                     / SUM(CASE WHEN rs.kind = @kind_binary AND rs.value IS NOT NULL THEN 1 ELSE 0 END)
                           END
                    FROM {matchedRunScoresFilter}),
                   -- Ordinals 14-17, APPENDED so the reader's fixed positions
                   -- above do not move. These four are counted INSIDE the
                   -- input/output totals and are reported beside them.
                   CAST({TreeSum("cached_input_tokens", null, true)} AS bigint),
                   CAST({TreeSum("reasoning_tokens", null, true)} AS bigint),
                   CAST({TreeSum("audio_input_tokens", null, true)} AS bigint),
                   CAST({TreeSum("audio_output_tokens", null, true)} AS bigint),
                   -- Ordinal 18: the currencies the costs above are in.
                   CAST({CostCurrencyCount(null)} AS bigint),
                   -- Ordinals 19-20: the cache writes, counted INSIDE the input total.
                   CAST({TreeSum("cache_write_input_tokens", null, true)} AS bigint),
                   CAST({TreeSum("cache_write_long_input_tokens", null, true)} AS bigint)
            FROM {Schema}.runs
            WHERE {TenantPredicate("tenant_id")}
              AND kind <> @kind_eval
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter};

            SELECT TOP (@max_agents)
                   agent_name,
                   CAST(COUNT(*) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN status = @status_failed THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST({TreeSum("total_tokens", null, true)} AS bigint)
            FROM {Schema}.runs
            WHERE {TenantPredicate("tenant_id")}
              AND kind <> @kind_eval
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY agent_name
            ORDER BY COUNT(*) DESC, agent_name;

            SELECT TOP (@max_agents)
                   model_id,
                   CAST(COUNT(*) AS bigint),
                   CAST({TreeSum("input_tokens", null, true)} AS bigint),
                   CAST({TreeSum("output_tokens", null, true)} AS bigint),
                   CAST({TreeSum("total_tokens", null, true)} AS bigint),
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                        THEN NULL ELSE {CostTotal(null)} END
            FROM {Schema}.runs
            WHERE {TenantPredicate("tenant_id")}
              AND kind <> @kind_eval
              AND model_id IS NOT NULL
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY model_id
            ORDER BY COUNT(*) DESC, model_id;

            SELECT TOP (@max_agents)
                   agent_name,
                   agent_version,
                   CAST(COUNT(*) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN status = @status_failed THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST({TreeSum("total_tokens", null, true)} AS bigint)
            FROM {Schema}.runs
            WHERE {TenantPredicate("tenant_id")}
              AND kind <> @kind_eval
              AND agent_version IS NOT NULL
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY agent_name, agent_version
            ORDER BY agent_name, agent_version DESC;

            -- Fifth result set: error class breakdown. Rows with a
            -- NULL error_class (written before the error class column existed)
            -- fall into the Unknown (0) bucket -- nothing backfills them.
            SELECT CAST(COALESCE(error_class, 0) AS smallint),
                   CAST(COUNT(*) AS bigint)
            FROM {Schema}.runs
            WHERE {TenantPredicate("tenant_id")}
              AND kind <> @kind_eval
              AND status = @status_failed
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY COALESCE(error_class, 0)
            ORDER BY COUNT(*) DESC;

            -- Sixth result set: the top fingerprint clusters per class.
            -- See PostgreSQL 0021_error_classification.sql for the rationale.
            WITH failed AS (
                SELECT CAST(COALESCE(error_class, 0) AS smallint) AS error_class,
                       COALESCE(error_fingerprint, N'') AS error_fingerprint,
                       error_message,
                       id,
                       started_at,
                       CAST(COUNT(*) OVER (
                           PARTITION BY COALESCE(error_class, 0), COALESCE(error_fingerprint, N'')
                       ) AS bigint) AS cluster_count,
                       MAX(started_at) OVER (
                           PARTITION BY COALESCE(error_class, 0), COALESCE(error_fingerprint, N'')
                       ) AS last_seen_at,
                       ROW_NUMBER() OVER (
                           PARTITION BY COALESCE(error_class, 0), COALESCE(error_fingerprint, N'')
                           ORDER BY started_at DESC
                       ) AS sample_rank
                FROM {Schema}.runs
                WHERE {TenantPredicate("tenant_id")}
                  AND kind <> @kind_eval
                  AND status = @status_failed
                  AND (@agent_name IS NULL OR agent_name = @agent_name)
                  AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            ),
            samples AS (
                SELECT error_class, error_fingerprint, cluster_count, last_seen_at,
                       id AS sample_run_id, COALESCE(error_message, N'') AS sample_message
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
            SELECT TOP (@max_agents)
                   user_id,
                   CAST(COUNT(*) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN status = @status_failed THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST({TreeSum("total_tokens", null, true)} AS bigint),
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                        THEN NULL ELSE {CostTotal(null)} END
            FROM {Schema}.runs
            WHERE {TenantPredicate("tenant_id")}
              AND kind <> @kind_eval
              AND user_id IS NOT NULL
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY user_id
            ORDER BY COUNT(*) DESC, user_id;

            -- Eighth result set: breakdown by label. CROSS APPLY OPENJSON is the
            -- counterpart of PostgreSQL's jsonb_each_text, so a run carrying
            -- three labels contributes to THREE rows.
            -- 🚨 These rows therefore do NOT sum to TotalRuns, unlike every other
            -- breakdown: a label set is not a partition of the runs.
            SELECT TOP (@max_agents)
                   kv.[key],
                   kv.[value],
                   CAST(COUNT(*) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN r.status = @status_failed THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST({TreeSum("total_tokens", "r", true)} AS bigint),
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, "r")} = 0
                        THEN NULL ELSE {CostTotal("r")} END
            FROM {Schema}.runs AS r
            CROSS APPLY OPENJSON(r.labels) AS kv
            WHERE {TenantPredicate("r.tenant_id")}
              AND r.kind <> @kind_eval
              AND r.labels IS NOT NULL
              AND (@agent_name IS NULL OR r.agent_name = @agent_name)
              AND (@started_after IS NULL OR r.started_at > @started_after)
            {runListAttributionFilter}
            GROUP BY kv.[key], kv.[value]
            ORDER BY COUNT(*) DESC, kv.[key], kv.[value];
""";

    }
}
