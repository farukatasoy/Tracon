namespace Tracon;

// SqliteQueries initializers: ExperimentsAndWorkflows.
internal sealed partial class SqliteQueries
{
    private void InitExperimentsAndWorkflowsQueries()
    {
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

        InsertRunInjection = $"""
            INSERT INTO {Schema}run_injections (id, run_id, tenant_id, text, user_id, created_at, delivered_at)
            SELECT @id, @run_id, @tenant_id, @text, @user_id, @created_at, NULL
            WHERE EXISTS (SELECT 1 FROM {Schema}runs r WHERE r.id = @run_id AND {TenantPredicate("r.tenant_id")})
              AND (SELECT COUNT(*) FROM {Schema}run_injections i
                   WHERE i.run_id = @run_id AND {TenantPredicate("i.tenant_id")} AND i.delivered_at IS NULL) < @max_pending;
            """;

        ClaimRunInjections = $"""
            UPDATE {Schema}run_injections
            SET delivered_at = @delivered_at
            WHERE {TenantPredicate("tenant_id")}
              AND delivered_at IS NULL
              AND run_id IN ({RunInjectionIdsMarker})
            RETURNING id, run_id, tenant_id, text, user_id, created_at, delivered_at;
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
                 @header_configuration_keys, @oauth_client_registration, @oauth_issuer)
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
                    header_configuration_keys               = excluded.header_configuration_keys,
                    oauth_client_registration               = excluded.oauth_client_registration,
                    oauth_issuer                            = CASE WHEN @keep_oauth_issuer = 1 THEN {Schema}mcp_servers.oauth_issuer ELSE excluded.oauth_issuer END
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
            INSERT INTO {Schema}agent_files (id, tenant_id, agent_name, path, content, created_at, updated_at, content_bytes)
            VALUES (@id, @tenant_id, @agent_name, @path, @content, @now, @now, @content_bytes)
            ON CONFLICT (tenant_id, agent_name, path) DO UPDATE
                SET content       = excluded.content,
                    content_bytes = excluded.content_bytes,
                    updated_at    = excluded.updated_at;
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

    }
}
