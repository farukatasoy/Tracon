namespace Tracon;

// SqliteQueries initializers: Runs.
internal sealed partial class SqliteQueries
{
    private void InitRunsQueries()
    {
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

        // A row that is closed for good is left as it is and the statement affects no row; the store reads the status then to
        // tell a closed row from a missing one.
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
                cost_includes_other_models = @cost_includes_other_models,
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
                      error_fingerprint, continued_from_run_id, cancel_requested_at, culture;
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
            r.cancel_requested_at,
            r.cost_includes_other_models, r.culture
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

    }
}
