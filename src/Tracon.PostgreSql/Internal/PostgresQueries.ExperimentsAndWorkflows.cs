namespace Tracon;

// PostgresQueries initializers: ExperimentsAndWorkflows.
internal sealed partial class PostgresQueries
{
    private void InitExperimentsAndWorkflowsQueries()
    {
        // --- Conversations (chat history) ---

        // ON CONFLICT DO UPDATE locks the conversation row, so two
        // transactions writing to the same conversation concurrently wait in
        // turn for the sequence number. The metadata column is not written;
        // the schema default is an empty jsonb object.
        UpsertConversation = $"""
            INSERT INTO {Schema}.conversations (id, tenant_id, agent_name, created_at, updated_at)
            VALUES (@id, @tenant_id, @agent_name, @now, @now)
            ON CONFLICT (id) DO UPDATE
                SET updated_at = EXCLUDED.updated_at;
            """;

        // --- Conversation branching ---

        // --- Run inputs ---

        // 🚨 The `messages` column is `json`, NOT `jsonb`: ChatMessage
        // contents are polymorphic and the `$type` discriminator must be the
        // FIRST property of the object. A second write is ignored: a
        // queued run starts twice with the same id, and its input
        // must not change.
        InsertRunInput = $"""
            INSERT INTO {Schema}.run_inputs (run_id, tenant_id, messages, created_at, parameters)
            VALUES (@run_id, @tenant_id, @messages, @created_at, @parameters)
            ON CONFLICT (run_id) DO NOTHING;
            """;

        InsertRunInjection = $"""
            WITH locked AS (
                SELECT 1 FROM {Schema}.runs r
                WHERE r.id = @run_id AND {TenantPredicate("r.tenant_id")}
                FOR UPDATE
            )
            INSERT INTO {Schema}.run_injections (id, run_id, tenant_id, text, user_id, created_at, delivered_at)
            SELECT @id, @run_id, @tenant_id, @text, @user_id, @created_at, NULL
            FROM locked
            WHERE (SELECT COUNT(*) FROM {Schema}.run_injections i
                   WHERE i.run_id = @run_id AND {TenantPredicate("i.tenant_id")} AND i.delivered_at IS NULL) < @max_pending;
            """;

        ClaimRunInjections = $"""
            UPDATE {Schema}.run_injections
            SET delivered_at = @delivered_at
            WHERE {TenantPredicate("tenant_id")}
              AND delivered_at IS NULL
              AND run_id IN ({RunInjectionIdsMarker})
            RETURNING id, run_id, tenant_id, text, user_id, created_at, delivered_at;
            """;

        // --- Tool invocations ---

        // Average duration is computed only over calls that carry a
        // duration: AVG already skips NULL values, so the denominator is correct.
        SelectToolUsage = $"""
            SELECT t.tool_name,
                   COUNT(*)::bigint,
                   COUNT(*) FILTER (WHERE t.error IS NOT NULL)::bigint,
                   AVG(t.duration_ms)::double precision,
                   MAX(t.created_at)
            FROM {Schema}.tool_invocations t
            JOIN {Schema}.runs r ON r.id = t.run_id
            WHERE r.tenant_id = @tenant_id
              AND (@started_after IS NULL OR r.started_at > @started_after)
            GROUP BY t.tool_name
            ORDER BY COUNT(*) DESC, t.tool_name
            LIMIT @max_tools;
            """;

        // --- Experiments ---

        SelectExperiments = $"""
            SELECT id, tenant_id, name, agent_name, variants, status, assignment_key, started_at, ended_at, updated_at,
                   canary_policy, rollback_reason
            FROM {Schema}.experiments
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        SelectExperiment = $"""
            SELECT id, tenant_id, name, agent_name, variants, status, assignment_key, started_at, ended_at, updated_at,
                   canary_policy, rollback_reason
            FROM {Schema}.experiments
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        SelectRunningExperiment = $"""
            SELECT id, tenant_id, name, agent_name, variants, status, assignment_key, started_at, ended_at, updated_at,
                   canary_policy, rollback_reason
            FROM {Schema}.experiments
            WHERE tenant_id = @tenant_id AND agent_name = @agent_name AND status = 1;
            """;

        SelectRunningExperimentsWithCanary = $"""
            SELECT id, tenant_id, name, agent_name, variants, status, assignment_key, started_at, ended_at, updated_at,
                   canary_policy, rollback_reason
            FROM {Schema}.experiments
            WHERE status = 1 AND canary_policy IS NOT NULL;
            """;

        // An attempt to update a non-Draft experiment returns 0 rows; the
        // caller distinguishes this beforehand with GetAsync and raises a
        // meaningful error. canary_policy/rollback_reason are DELIBERATELY
        // absent from the SET list: a Draft edit (SaveAsync) must not erase a
        // rule already defined by SetCanaryPolicyAsync.
        UpsertExperiment = $"""
            INSERT INTO {Schema}.experiments (id, tenant_id, name, agent_name, variants, status, assignment_key, updated_at)
            VALUES (@id, @tenant_id, @name, @agent_name, @variants, 0, @assignment_key, @updated_at)
            ON CONFLICT (tenant_id, name) DO UPDATE SET
                agent_name     = EXCLUDED.agent_name,
                variants       = EXCLUDED.variants,
                assignment_key = EXCLUDED.assignment_key,
                updated_at     = EXCLUDED.updated_at
            WHERE {Schema}.experiments.status = 0
            RETURNING id;
            """;

        StartExperiment = $"""
            UPDATE {Schema}.experiments
            SET status = 1, started_at = @now, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name AND status = 0
            RETURNING id;
            """;

        StopExperiment = $"""
            UPDATE {Schema}.experiments
            SET status = 2, ended_at = @now, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name AND status = 1
            RETURNING id;
            """;

        // Runs INDEPENDENTLY of status (Draft or Running) — unlike SaveAsync.
        SetExperimentCanaryPolicy = $"""
            UPDATE {Schema}.experiments
            SET canary_policy = @canary_policy, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name
            RETURNING id;
            """;

        AdvanceExperimentCanaryRamp = $"""
            UPDATE {Schema}.experiments
            SET variants = @variants, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name AND status = 1
            RETURNING id;
            """;

        RollbackExperimentCanary = $"""
            UPDATE {Schema}.experiments
            SET variants = @variants, status = 2, ended_at = @now, rollback_reason = @rollback_reason, updated_at = @now
            WHERE tenant_id = @tenant_id AND name = @name AND status = 1
            RETURNING id;
            """;

        // run_avg_scores: FIRST the per-run average (independent of the
        // number of authors/judges), THEN the average of these averages per
        // variant. Joining run_scores directly (a run can have more than one
        // score row) would also DUPLICATE every other total in the GROUP BY
        // variant (tokens, cost, counts) — so it is first reduced to the
        // run level in a SEPARATE CTE.
        SelectExperimentResults = $"""
            WITH run_avg_scores AS (
                SELECT run_id, AVG(value) AS avg_score
                FROM {Schema}.run_scores
                -- RunScore.MessageId is "if EMPTY, the score belongs to the
                -- whole run" -- empty covers both NULL and ''. Matching only
                -- NULL would drop a '' row out of the arm average while the
                -- score summary still counted it as run-level.
                WHERE tenant_id = @tenant_id AND kind = @score_kind_numeric
                  AND (message_id IS NULL OR message_id = '')
                GROUP BY run_id
            )
            SELECT r.variant,
                   MAX(r.agent_version)::int,
                   COUNT(*)::bigint,
                   COUNT(*) FILTER (WHERE r.status = @status_completed)::bigint,
                   COUNT(*) FILTER (WHERE r.status = @status_failed)::bigint,
                   COUNT(*) FILTER (WHERE r.status = @status_canceled)::bigint,
                   {TreeSum("input_tokens", "r", true)}::bigint,
                   {TreeSum("output_tokens", "r", true)}::bigint,
                   {TreeSum("total_tokens", "r", true)}::bigint,
                   AVG(EXTRACT(EPOCH FROM (r.completed_at - r.started_at)) * 1000) FILTER (WHERE r.completed_at IS NOT NULL),
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, "r")} = 0
                        THEN NULL ELSE {CostTotal("r")} END,
                   {CostCurrencyLabel("r")},
                   AVG(s.avg_score),
                   -- The currencies the arm's cost is in.
                   {CostCurrencyCount("r")}::bigint
            FROM {Schema}.runs r
            LEFT JOIN run_avg_scores s ON s.run_id = r.id
            WHERE r.tenant_id = @tenant_id AND r.experiment_id = @experiment_id AND r.variant IS NOT NULL
            GROUP BY r.variant;
            """;

        // 🚨 Npgsql sends the first and the last instant of DateTimeOffset as -infinity and infinity, and a
        // generate_series that starts or stops at an infinity never ends: the statement ran until the command
        // timeout and the endpoint answered "the store is down". The two ends of the series are held inside the
        // range of a date, the range the other stores have; the WHERE below still compares with the parameter itself.
        static string FiniteStart(string parameter) => $"GREATEST({parameter}, TIMESTAMPTZ '0001-01-01 00:00:00+00')";
        static string FiniteEnd(string parameter) => $"LEAST({parameter}, TIMESTAMPTZ '9999-12-31 23:59:59.999999+00')";

        // Empty buckets are also returned (generate_series + LEFT JOIN):
        // otherwise a gap in the chart would look like "zero" instead of "no
        // data". Eval/Workflow runs are DELIBERATELY NOT excluded — unlike
        // SelectRunStatistics; they are filtered
        // if @kind is given.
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
            WITH buckets AS (
                -- The upper bound is inclusive (Truncate(to_ts) included), then
                -- filtered by bucket < to_ts: if to_ts lands exactly on a bucket
                -- boundary, that bucket (which can never contain a row where
                -- `started_at < to_ts`) is dropped. The same rule, exactly, as
                -- the `cursor < To` loop in InMemoryRunStore.
                SELECT bucket
                FROM generate_series(
                    {TruncateUtc("@bucket_unit", FiniteStart("@from_ts"))},
                    {TruncateUtc("@bucket_unit", FiniteEnd("@to_ts"))},
                    @bucket_step) AS bucket
                WHERE bucket < @to_ts
            ),
            matched AS (
                SELECT {TruncateUtc("@bucket_unit", "started_at")} AS bucket,
                       COUNT(*)::bigint AS runs,
                       COUNT(*) FILTER (WHERE status = @status_failed)::bigint AS failed_runs,
                       {TreeSum("input_tokens", null, true)}::bigint AS input_tokens,
                       {TreeSum("output_tokens", null, true)}::bigint AS output_tokens,
                       CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                            THEN NULL ELSE {CostTotal(null)} END AS cost,
                       AVG(EXTRACT(EPOCH FROM (completed_at - started_at)) * 1000)
                           FILTER (WHERE completed_at IS NOT NULL) AS avg_duration_ms
                FROM {Schema}.runs
            {timeSeriesFilter}
                GROUP BY {TruncateUtc("@bucket_unit", "started_at")}
            ),
            -- A point carries no currency, so the WHOLE series is judged as one.
            series AS (
                SELECT {CostCurrencyCount(null)}::bigint AS currencies
                FROM {Schema}.runs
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
            ORDER BY buckets.bucket;
            """;

        // --- Spans ---

        // A trace header is unique on the (tenant, run) pair; a second write for the
        // same run updates the header and keeps the W3C id of that write. The W3C id
        // is the caller's to choose, so several runs can carry the same one.
        UpsertTrace = $"""
            INSERT INTO {Schema}.traces (id, tenant_id, trace_id, run_id, started_at, ended_at)
            VALUES (@id, @tenant_id, @trace_id, @run_id, @started_at, @ended_at)
            ON CONFLICT (tenant_id, run_id) DO UPDATE
                SET trace_id   = EXCLUDED.trace_id,
                    started_at = LEAST({Schema}.traces.started_at, EXCLUDED.started_at),
                    ended_at   = GREATEST({Schema}.traces.ended_at, EXCLUDED.ended_at)
            RETURNING id;
            """;

        // The span id is derived from W3C ids, so writing the same span twice
        // conflicts and updates the row; no duplicate record is created.
        UpsertSpan = $"""
            INSERT INTO {Schema}.spans
                (id, trace_id, parent_span_id, span_id, name, kind, started_at, ended_at, attributes, status)
            VALUES
                (@id, @trace_id, @parent_span_id, @span_id, @name, @kind, @started_at, @ended_at, @attributes, @status)
            ON CONFLICT (id) DO UPDATE
                SET ended_at   = EXCLUDED.ended_at,
                    attributes = EXCLUDED.attributes,
                    status     = EXCLUDED.status;
            """;

        // --- Tool approval rules ---

        // A second rule for the same scope is not opened; the existing
        // record is returned. The constraint is a COALESCE'd expression
        // index because NULLs are not considered equal to each other in
        // PostgreSQL, and a plain UNIQUE constraint would not prevent the duplicate.
        // conditions_hash joined the key so a data-rule condition set
        // is bound by the same "no unbounded duplicates" rule as arguments_hash.
        // source_fingerprint joined it too: a rule for the same tool of a
        // server that moved to another endpoint is a NEW rule, never the old one
        // returned in its place.
        InsertToolApprovalRule = $"""
            INSERT INTO {Schema}.tool_approval_rules
                (id, tenant_id, agent_name, tool_name, arguments_hash, argument_conditions, conditions_hash, source_fingerprint, created_by, created_at)
            VALUES (@id, @tenant_id, @agent_name, @tool_name, @arguments_hash, @argument_conditions, @conditions_hash, @source_fingerprint, @created_by, @created_at)
            ON CONFLICT (tenant_id, COALESCE(agent_name, ''), tool_name, COALESCE(arguments_hash, ''), COALESCE(conditions_hash, ''), COALESCE(source_fingerprint, ''))
                DO UPDATE SET tool_name = {Schema}.tool_approval_rules.tool_name
            RETURNING id, tenant_id, agent_name, tool_name, arguments_hash, created_by, created_at, argument_conditions, source_fingerprint;
            """;

        // --- MCP servers ---

        UpsertMcpServer = $"""
            INSERT INTO {Schema}.mcp_servers
                (id, tenant_id, name, description, endpoint, transport,
                 headers, enabled, requires_approval, created_at, updated_at,
                 oauth_enabled, oauth_client_id, oauth_client_secret_configuration_key, oauth_scopes, oauth_authorization_mode,
                 header_configuration_keys, oauth_client_registration, oauth_issuer)
            VALUES
                (@id, @tenant_id, @name, @description, @endpoint, @transport,
                 @headers, @enabled, @requires_approval, @now, @now,
                 @oauth_enabled, @oauth_client_id, @oauth_client_secret_configuration_key, @oauth_scopes, @oauth_authorization_mode,
                 @header_configuration_keys, @oauth_client_registration, @oauth_issuer)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET description                          = EXCLUDED.description,
                    endpoint                             = EXCLUDED.endpoint,
                    transport                             = EXCLUDED.transport,
                    headers                                = EXCLUDED.headers,
                    enabled                                = EXCLUDED.enabled,
                    requires_approval                      = EXCLUDED.requires_approval,
                    updated_at                              = EXCLUDED.updated_at,
                    oauth_enabled                           = EXCLUDED.oauth_enabled,
                    oauth_client_id                         = EXCLUDED.oauth_client_id,
                    oauth_client_secret_configuration_key   = EXCLUDED.oauth_client_secret_configuration_key,
                    oauth_scopes                            = EXCLUDED.oauth_scopes,
                    oauth_authorization_mode                = EXCLUDED.oauth_authorization_mode,
                    header_configuration_keys               = EXCLUDED.header_configuration_keys,
                    oauth_client_registration               = EXCLUDED.oauth_client_registration,
                    oauth_issuer                            = CASE WHEN @keep_oauth_issuer THEN {Schema}.mcp_servers.oauth_issuer ELSE EXCLUDED.oauth_issuer END
            RETURNING {McpServerColumns};
            """;

        // --- Tenants ---

        UpsertTenantDescriptor = $"""
            INSERT INTO {Schema}.tenants (id, slug, display_name, created_at)
            VALUES (@id, @slug, @display_name, @created_at)
            ON CONFLICT (slug) DO UPDATE
                SET display_name = EXCLUDED.display_name
            RETURNING id, slug, display_name, created_at;
            """;

        // --- Attachments ---

        SelectAttachments = $"""
            SELECT id, tenant_id, session_id, run_id, file_name, media_type, byte_size, sha256, created_by, created_at
            FROM {Schema}.attachments
            WHERE tenant_id = @tenant_id
              AND (@session_id IS NULL OR session_id = @session_id)
            ORDER BY created_at DESC, id DESC
            OFFSET @skip LIMIT @take;
            """;

        DeleteAttachment = $"""
            DELETE FROM {Schema}.attachments
            WHERE tenant_id = @tenant_id AND id = @id
            RETURNING external_uri;
            """;

        DeleteAttachmentsBySession = $"""
            DELETE FROM {Schema}.attachments
            WHERE tenant_id = @tenant_id AND session_id = @session_id
            RETURNING external_uri;
            """;

        // --- Persistent agent file memory ---

        UpsertAgentFile = $"""
            INSERT INTO {Schema}.agent_files (id, tenant_id, agent_name, path, content, created_at, updated_at, content_bytes)
            VALUES (@id, @tenant_id, @agent_name, @path, @content, @now, @now, @content_bytes)
            ON CONFLICT (tenant_id, agent_name, path) DO UPDATE
                SET content       = EXCLUDED.content,
                    content_bytes = EXCLUDED.content_bytes,
                    updated_at    = EXCLUDED.updated_at;
            """;

        // Work Item A: the prefix, depth limit, and glob go down to
        // SQL; PostgreSQL also pushes the regex down as a pre-filter with the
        // `~` operator (the final match is always done client-side with .NET
        // Regex, unchanged).
        SelectAgentFilesFiltered = $"""
            SELECT path, content
            FROM {Schema}.agent_files
            WHERE tenant_id = @tenant_id AND agent_name = @agent_name
              AND path LIKE @prefix_like ESCAPE '\'
              AND (@prefix_deep_like IS NULL OR path NOT LIKE @prefix_deep_like ESCAPE '\')
              AND (@name_like IS NULL OR path LIKE @name_like ESCAPE '\')
              AND (@regex_pattern IS NULL OR content ~ @regex_pattern)
            ORDER BY path;
            """;

        // --- Workflows ---

        // A name with no current row (new, or deleted and saved again) continues from the
        // highest version in the history, so a number is never given to a second content.
        UpsertWorkflow = $"""
            INSERT INTO {Schema}.workflows (id, tenant_id, name, version, definition, created_at, updated_at)
            VALUES (@id, @tenant_id, @name,
                    (SELECT COALESCE(MAX(version), 0) + 1
                       FROM {Schema}.workflow_definition_versions
                      WHERE tenant_id = @tenant_id AND name = @name),
                    @definition, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET version    = {Schema}.workflows.version + 1,
                    definition = EXCLUDED.definition,
                    updated_at = EXCLUDED.updated_at
            RETURNING version, updated_at;
            """;

        // --- Audit log ---

        SelectAuditLog = $"""
            SELECT id, tenant_id, actor, action, entity, before, after, created_at, prev_hash, hash, key_id
            FROM {Schema}.audit_log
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

        SelectLastAuditHash = $"""
            SELECT hash, key_id
            FROM {Schema}.audit_log
            WHERE tenant_id = @tenant_id
            ORDER BY chain_seq DESC
            LIMIT 1;
            """;

        SelectAuditChain = $"""
            SELECT id, tenant_id, actor, action, entity, before, after, created_at, prev_hash, hash, key_id
            FROM {Schema}.audit_log
            WHERE tenant_id = @tenant_id
              AND hash IS NOT NULL
              AND (@started_after  IS NULL OR created_at >= @started_after)
              AND (@started_before IS NULL OR created_at <= @started_before)
            ORDER BY chain_seq;
            """;

    }
}
