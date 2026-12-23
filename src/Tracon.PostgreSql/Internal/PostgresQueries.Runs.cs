namespace Tracon;

// PostgresQueries initializers: Runs.
internal sealed partial class PostgresQueries
{
    private void InitRunsQueries()
    {
        // --- Runs ---

        // This is an UPSERT. A queued run is first written as
        // Queued; when the worker actually runs the job it is called a second
        // time with the SAME id and the row is updated in place (no new row
        // is OPENED).
        InsertRun = InsertRunText(onlyIfQueued: false);
        PromoteQueuedRun = InsertRunText(onlyIfQueued: true);

        // A group of events travels as one jsonb array, opened by jsonb_to_recordset with the column types of
        // run_events, so the text-to-timestamptz conversion of created_at is the database's own.
        InsertRunEvents = $"""
            INSERT INTO {Schema}.run_events (run_id, seq, type, text, tool_name, tool_call_id, payload, custom_type, created_at)
            SELECT @run_id, e.seq, e.type, e.text, e.tool_name, e.tool_call_id, e.payload, e.custom_type, e.created_at
            FROM jsonb_to_recordset(@events) AS e(seq bigint, type smallint, text text, tool_name text, tool_call_id text,
                                                  payload text, custom_type text, created_at timestamptz)
            WHERE EXISTS (
                SELECT 1 FROM {Schema}.runs r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR r.tenant_id = @tenant_id))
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
            WHERE id = @id AND (@tenant_id IS NULL OR tenant_id = @tenant_id)
              AND NOT {RunClosedForGood()};
            """;

        // Used only by the maintenance endpoint (POST /api/stats/recalculate-costs);
        // in the normal flow the cost is written once by UpdateRunCompletion. Never
        // touches model_provider: recalculation resolves the cost of an EXISTING
        // provider attribution, it does not change it.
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
            WHERE id = @id AND (@tenant_id IS NULL OR tenant_id = @tenant_id);
            """;

        // Orphaned run reconciliation. Affects only Running and Queued
        // rows (a run waiting in-process for a workflow slot is Queued
        // and still owned by this process); for an id that does not exist or is in
        // another status it silently updates zero rows (a maintenance signal, not
        // a thrown error).
        //
        // The statement also reads the row's cancellation request back (RETURNING),
        // so the owner finds a cancel in the same round trip that writes its heartbeat.
        TouchRunHeartbeat = $"""
            UPDATE {Schema}.runs
            SET heartbeat_at = {LeaseNow}
            WHERE id = @id AND status IN (@status_running, @status_queued)
            RETURNING tenant_id, cancel_requested_at;
            """;

        // In one statement: candidate selection (falls back to started_at when
        // heartbeat_at is absent), closing the row, AND writing the error
        // fields. error_message is derived from the row's OWN heartbeat_at/
        // started_at value; error_fingerprint is a FIXED string ("orphaned")
        // -- NOT a SHA-256 hash, because every orphaned run is the same
        // failure, and this is how behavioral parity with InMemoryRunStore is
        // achieved (ErrorFingerprint is internal in Tracon.Core and cannot
        // be reached from this assembly). A Queued row is claimed only when it
        // has a heartbeat: the job queue owns a Queued row that never
        // sent one (the ownership split), while a Queued row that did is
        // a run waiting in a process for a workflow slot, and that process is gone.
        ClaimOrphanedRuns = $"""
            UPDATE {Schema}.runs
            SET status            = @status_failed,
                completed_at      = @now,
                error_type        = 'orphaned',
                error_message     = 'The process running this run is not responding; last heartbeat: '
                                     || COALESCE(heartbeat_at, started_at)::text || '.',
                error_class       = @error_class,
                error_fingerprint = @error_fingerprint,
                event_count       = event_count + 1
            WHERE id IN (
                SELECT id FROM {Schema}.runs
                WHERE ((status = @status_running AND COALESCE(heartbeat_at, started_at) < {LeaseInstant("stale_before")})
                    OR (status = @status_queued AND heartbeat_at < {LeaseInstant("stale_before")}))
                ORDER BY COALESCE(heartbeat_at, started_at) ASC
                LIMIT @max
            )
            RETURNING id, tenant_id, agent_name, session_id, status, started_at, completed_at, is_streaming,
                      model_id, kind, workflow_name, agent_version, experiment_id, variant, replay_of_run_id,
                      parent_run_id, root_run_id, depth, event_count, error_type, error_message, error_class,
                      error_fingerprint, continued_from_run_id, cancel_requested_at, culture;
            """;

        // Tree totals are computed ON READ, not stored. Storing them would
        // force every ancestor record to be updated on each child run's
        // completion, and the write path would grow more expensive with
        // depth. The LATERAL subquery runs over runs_parent_idx and
        // runs_root_idx; it is evaluated for at most `take` rows per page.
        var treeJoin = $"""
            LEFT JOIN LATERAL (
                SELECT COUNT(*)::int AS child_count
                FROM {Schema}.runs AS child
                WHERE child.parent_run_id = r.id
            ) AS children ON TRUE
            LEFT JOIN LATERAL (
                SELECT {TreeSum("input_tokens", "sub", true)}::bigint  AS input_tokens,
                       {TreeSum("output_tokens", "sub", true)}::bigint AS output_tokens,
                       {TreeSum("total_tokens", "sub", true)}::bigint  AS total_tokens,
                       COUNT(sub.total_tokens)::bigint             AS usage_rows,
                       -- 🚨 NOT COALESCE'd to zero, unlike the three above: a
                       -- descendant tree in which nobody reported cache usage
                       -- must read as "not measured", not "measured zero".
                       {TreeSum("cached_input_tokens", "sub", false)}::bigint        AS cached_input_tokens,
                       {TreeSum("reasoning_tokens", "sub", false)}::bigint           AS reasoning_tokens,
                       {TreeSum("audio_input_tokens", "sub", false)}::bigint         AS audio_input_tokens,
                       {TreeSum("audio_output_tokens", "sub", false)}::bigint        AS audio_output_tokens,
                       SUM(sub.input_cost)                         AS cost_input,
                       SUM(sub.output_cost)                        AS cost_output,
                       SUM(sub.cached_input_cost)                  AS cost_cached_input,
                       -- What the descendants wrote into the prompt cache.
                       -- NOT coalesced, like the cache read above; cache_write_cost is the
                       -- FOURTH addend of the tree total, not a subset of input_cost.
                       {TreeSum("cache_write_input_tokens", "sub", false)}::bigint      AS cache_write_input_tokens,
                       {TreeSum("cache_write_long_input_tokens", "sub", false)}::bigint AS cache_write_long_input_tokens,
                       SUM(sub.cache_write_cost)                   AS cost_cache_write,
                       {CostCurrencyLabel("sub")}                  AS cost_currency,
                       COUNT(*) FILTER (WHERE sub.pricing_source = 2)::bigint AS unknown_pricing_rows,
                       COUNT(sub.pricing_source)::bigint           AS pricing_rows,
                       -- What the descendants reported beyond tokens. Their own
                       -- totals, NOT terms of the token cost above, and NOT coalesced:
                       -- non_token_unsummed is NULL when no descendant reported anything.
                       SUM(sub.non_token_cost)                     AS non_token_cost,
                       {ReportedCurrencyLabel("sub")}              AS non_token_currency,
                       COUNT(*) FILTER (WHERE sub.non_token_estimated)::bigint AS non_token_estimated_rows,
                       SUM(sub.non_token_unsummed)::bigint         AS non_token_unsummed,
                       -- The descendants' currencies the run's own row does not
                       -- carry; the reader adds the own one and leaves a mixed total out.
                       {DescendantCurrencyCount(PricedCurrency, "sub", PricedCurrency("r"))}::bigint   AS cost_currencies,
                       {DescendantCurrencyCount(ReportedCurrency, "sub", ReportedCurrency("r"))}::bigint AS non_token_currencies
                FROM {Schema}.runs AS sub
                WHERE sub.tenant_id = r.tenant_id AND sub.root_run_id = r.id
            ) AS tree ON TRUE
            """;

        // attribution filter, written ONCE and reused by the run list
        // and by every result set of the statistics query. Repeating it by hand
        // in eight places is how the copies drift apart.
        //
        // 🚨 Both shapes are GIN-servable by the jsonb_ops index on `labels`:
        // jsonb_exists is the function form of `?` (the operator itself is
        // avoided so no driver can mistake it for a parameter placeholder), and
        // `@>` is containment. A NULL labels column makes both return NULL, so a
        // run carrying no labels never matches a label filter.
        static string AttributionFilter(string prefix) => $"""
                      AND (@user_id IS NULL OR {prefix}user_id = @user_id)
                      AND (@label_key IS NULL
                           OR (jsonb_exists({prefix}labels, @label_key)
                               AND (@label_value IS NULL
                                    OR {prefix}labels @> jsonb_build_object(@label_key, @label_value))))
            """;

        var runListAttributionFilter = AttributionFilter("r.");

        // The run list takes any number of statuses and label filters, so those conditions are written per call at the
        // two markers (SqlDialect.LabelFilterCondition). The statistics queries keep the one-label shape above.
        var runListFilters = $"""
                      AND (@user_id IS NULL OR r.user_id = @user_id)
                      {RunLabelFiltersMarker}
            """;
        var statisticsAttributionFilter = AttributionFilter(string.Empty);

        // 🚨 New columns are ALWAYS appended at the end, never inserted in
        // between: the reader (PostgresRunStore.ReadRun) reads by fixed
        // ordinal position.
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
            WHERE r.id = @id AND r.tenant_id = @tenant_id;
            """;

        SelectRuns = $"""
            SELECT {runColumns}
            FROM {Schema}.runs AS r
            {treeJoin}
            WHERE r.tenant_id = @tenant_id
              AND (@agent_name IS NULL OR r.agent_name = @agent_name)
              {RunStatusFilterMarker}
              AND (@kind       IS NULL OR r.kind       = @kind)
              AND (@error_type IS NULL OR r.error_type = @error_type)
              AND (
                    -- Session_id is set only on the ROOT run
                    -- A child run's own session_id is NULL. Direct
                    -- equality combined with "includeChildren=true" would
                    -- match no child run at all -- a row also matches when
                    -- its own tree's ROOT belongs to this session.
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
                    -- DELIBERATELY ignored: the two are logically contradictory,
                    -- and silently returning an empty list is a behavior
                    -- that is hard to debug.
                    (@parent_run_id IS NOT NULL AND r.parent_run_id = @parent_run_id)
                 OR (@parent_run_id IS NULL AND (NOT @only_root_runs OR r.parent_run_id IS NULL))
              )
            ORDER BY r.started_at DESC, r.id DESC
            OFFSET @skip LIMIT @take;
            """;

        // The newest run of every value of one label key. The inner DISTINCT ON keeps the run with the newest start
        // for each value (the larger id wins a tie); the status condition looks at that run and only then is the page cut.
        // The label condition is the index-served operator form (see SqlDialect.LabelFilterCondition) and narrows the rows
        // before the sort; the grouping expression is a plain extraction on its own parameter.
        SelectLatestRunsByLabel = $"""
            SELECT {runColumns}
            FROM (
                SELECT latest.*
                FROM (
                    SELECT DISTINCT ON (r.labels ->> @group_key) r.*
                    FROM {Schema}.runs AS r
                    WHERE r.tenant_id = @tenant_id
                      AND {LatestRunLabelFilterMarker}
                      AND (@agent_name IS NULL OR r.agent_name = @agent_name)
                      AND (@kind       IS NULL OR r.kind       = @kind)
                      AND (@user_id    IS NULL OR r.user_id    = @user_id)
                      AND (NOT @only_root_runs OR r.parent_run_id IS NULL)
                    ORDER BY r.labels ->> @group_key, r.started_at DESC, r.id DESC
                ) AS latest
                WHERE TRUE
                  {LatestRunStatusFilterMarker}
                ORDER BY latest.started_at DESC, latest.id DESC
                OFFSET @skip LIMIT @take
            ) AS r
            {treeJoin}
            ORDER BY r.started_at DESC, r.id DESC;
            """;

        // Two result sets come back in a single round trip: first the overall
        // summary, then the per-agent breakdown. Status values are not
        // embedded as bare numbers; they arrive as parameters from the
        // RunStatus enum, so the link between the enum and the SQL stays
        // explicit.
        // kind <> @kind_eval: eval case runs are synthetic test calls, not
        // real traffic; they are excluded so they do not pollute the summary
        // scored_runs/positive_rate: matched_run_scores repeats the
        // SAME filter as runs (tenant/eval/agent/date) -- it is added as a
        // scalar subquery instead of moving it into a separate CTE so the
        // existing total row is extended with the smallest possible change.
        var matchedRunScoresFilter = $"""
            {Schema}.run_scores rs
            JOIN {Schema}.runs r2 ON r2.id = rs.run_id
            WHERE rs.tenant_id = @tenant_id
              AND r2.tenant_id = @tenant_id
              AND r2.kind <> @kind_eval
              AND (@agent_name IS NULL OR r2.agent_name = @agent_name)
              AND (@started_after IS NULL OR r2.started_at > @started_after)
            {AttributionFilter("r2.")}
            """;

        SelectRunStatistics = $"""
            SELECT COUNT(*)::bigint,
                   COUNT(*) FILTER (WHERE status = @status_completed)::bigint,
                   COUNT(*) FILTER (WHERE status = @status_failed)::bigint,
                   COUNT(*) FILTER (WHERE status = @status_canceled)::bigint,
                   COUNT(*) FILTER (WHERE status = @status_running)::bigint,
                   COUNT(*) FILTER (WHERE status = @status_awaiting)::bigint,
                   {TreeSum("input_tokens", null, true)}::bigint,
                   {TreeSum("output_tokens", null, true)}::bigint,
                   {TreeSum("total_tokens", null, true)}::bigint,
                   -- 🚨 cached_input_cost is a THIRD ADDEND, not a subset of
                   -- input_cost: the resolver already subtracted the cached
                   -- tokens out of input_cost. Omitting it under-reports every
                   -- run that hit the prompt cache.
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                        THEN NULL ELSE {CostTotal(null)} END,
                   {CostCurrencyLabel(null)},
                   COUNT(*) FILTER (WHERE pricing_source = @pricing_source_unknown)::bigint,
                   (SELECT COUNT(DISTINCT rs.run_id) FROM {matchedRunScoresFilter})::bigint,
                   -- 🚨 `rs.value IS NOT NULL` is in the DENOMINATOR too, not
                   -- only implied by the numerator: a null value records that
                   -- NO MEASUREMENT was made, not a negative one. Counting it
                   -- below the line would report a run scored only positively
                   -- as half positive.
                   (SELECT CASE WHEN COUNT(*) FILTER (WHERE rs.kind = @kind_binary AND rs.value IS NOT NULL) = 0 THEN NULL
                                ELSE (COUNT(*) FILTER (WHERE rs.kind = @kind_binary AND rs.value = 1))::float8
                                     / COUNT(*) FILTER (WHERE rs.kind = @kind_binary AND rs.value IS NOT NULL)
                           END
                    FROM {matchedRunScoresFilter}),
                   -- Ordinals 14-17, APPENDED so the reader's fixed positions
                   -- above do not move. These four are counted INSIDE the
                   -- input/output totals and are reported beside them.
                   {TreeSum("cached_input_tokens", null, true)}::bigint,
                   {TreeSum("reasoning_tokens", null, true)}::bigint,
                   {TreeSum("audio_input_tokens", null, true)}::bigint,
                   {TreeSum("audio_output_tokens", null, true)}::bigint,
                   -- Ordinal 18: the currencies the costs above are in.
                   {CostCurrencyCount(null)}::bigint,
                   -- Ordinals 19-20: the cache writes, counted INSIDE the input total.
                   {TreeSum("cache_write_input_tokens", null, true)}::bigint,
                   {TreeSum("cache_write_long_input_tokens", null, true)}::bigint
            FROM {Schema}.runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter};

            SELECT agent_name,
                   COUNT(*)::bigint,
                   COUNT(*) FILTER (WHERE status = @status_failed)::bigint,
                   {TreeSum("total_tokens", null, true)}::bigint
            FROM {Schema}.runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY agent_name
            ORDER BY COUNT(*) DESC, agent_name
            LIMIT @max_agents;

            SELECT model_id,
                   COUNT(*)::bigint,
                   {TreeSum("input_tokens", null, true)}::bigint,
                   {TreeSum("output_tokens", null, true)}::bigint,
                   {TreeSum("total_tokens", null, true)}::bigint,
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                        THEN NULL ELSE {CostTotal(null)} END
            FROM {Schema}.runs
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
                   COUNT(*)::bigint,
                   COUNT(*) FILTER (WHERE status = @status_failed)::bigint,
                   {TreeSum("total_tokens", null, true)}::bigint
            FROM {Schema}.runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND agent_version IS NOT NULL
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY agent_name, agent_version
            ORDER BY agent_name, agent_version DESC
            LIMIT @max_agents;

            -- Fifth result set: error class breakdown. Rows where
            -- error_class is NULL (written before the error class column
            -- existed) fall into the Unknown (0) bucket -- nothing
            -- backfills them.
            SELECT COALESCE(error_class, 0)::smallint,
                   COUNT(*)::bigint
            FROM {Schema}.runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND status = @status_failed
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY COALESCE(error_class, 0)
            ORDER BY COUNT(*) DESC;

            -- Sixth result set: the most frequent fingerprint clusters per
            -- class. Two window-function passes: `failed` tags each row with
            -- its cluster's count/last-seen time and marks the newest row to
            -- sample (sample_rank); `ranked` orders the clusters by count
            -- within each class.
            WITH failed AS (
                SELECT COALESCE(error_class, 0)::smallint AS error_class,
                       COALESCE(error_fingerprint, '') AS error_fingerprint,
                       error_message,
                       id,
                       started_at,
                       COUNT(*) OVER (
                           PARTITION BY COALESCE(error_class, 0), COALESCE(error_fingerprint, '')
                       )::bigint AS cluster_count,
                       MAX(started_at) OVER (
                           PARTITION BY COALESCE(error_class, 0), COALESCE(error_fingerprint, '')
                       ) AS last_seen_at,
                       ROW_NUMBER() OVER (
                           PARTITION BY COALESCE(error_class, 0), COALESCE(error_fingerprint, '')
                           ORDER BY started_at DESC
                       ) AS sample_rank
                FROM {Schema}.runs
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
            -- runs with an unknown model do -- otherwise the two figures would
            -- disagree. APPENDED after the existing sets so their positions in
            -- SqlRunStore hold.
            SELECT user_id,
                   COUNT(*)::bigint,
                   COUNT(*) FILTER (WHERE status = @status_failed)::bigint,
                   {TreeSum("total_tokens", null, true)}::bigint,
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                        THEN NULL ELSE {CostTotal(null)} END
            FROM {Schema}.runs
            WHERE tenant_id = @tenant_id
              AND kind <> @kind_eval
              AND user_id IS NOT NULL
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@started_after IS NULL OR started_at > @started_after)
            {statisticsAttributionFilter}
            GROUP BY user_id
            ORDER BY COUNT(*) DESC, user_id
            LIMIT @max_agents;

            -- Eighth result set: breakdown by label. jsonb_each_text expands the
            -- map, so a run carrying three labels contributes to THREE rows.
            -- 🚨 These rows therefore do NOT sum to TotalRuns, unlike every other
            -- breakdown: a label set is not a partition of the runs.
            SELECT kv.key,
                   kv.value,
                   COUNT(*)::bigint,
                   COUNT(*) FILTER (WHERE r.status = @status_failed)::bigint,
                   {TreeSum("total_tokens", "r", true)}::bigint,
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, "r")} = 0
                        THEN NULL ELSE {CostTotal("r")} END
            FROM {Schema}.runs AS r
            CROSS JOIN LATERAL jsonb_each_text(r.labels) AS kv(key, value)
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

    }
}
