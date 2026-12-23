namespace Tracon;

// SqlServerQueries initializers: ExperimentsAndWorkflows.
internal sealed partial class SqlServerQueries
{
    private void InitExperimentsAndWorkflowsQueries()
    {
        // --- Conversations (chat history) ---

        // UPDATE locks the row, so two transactions writing to the same
        // conversation at the same time wait for their turn on the sequence
        // number.
        UpsertConversation = $"""
            UPDATE {Schema}.conversations WITH (UPDLOCK, SERIALIZABLE)
               SET updated_at = @now
             WHERE id = @id;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.conversations (id, tenant_id, agent_name, created_at, updated_at)
            VALUES (@id, @tenant_id, @agent_name, @now, @now);
            """;

        // --- Conversation branching ---
        // See PostgresQueries for the rationale and the meaning of the columns.

        // --- Run inputs ---
        // 🚨 A second write is ignored; T-SQL has no ON CONFLICT, so the
        // condition is written with NOT EXISTS (MERGE is not used). The lookup
        // holds an update lock on the key range (UPDLOCK, HOLDLOCK): without it
        // two writers of one run both find no row, both insert, and the loser
        // fails with a duplicate key instead of being ignored.
        InsertRunInput = $"""
            INSERT INTO {Schema}.run_inputs (run_id, tenant_id, messages, created_at, parameters)
            SELECT @run_id, @tenant_id, @messages, @created_at, @parameters
            WHERE NOT EXISTS (SELECT 1 FROM {Schema}.run_inputs WITH (UPDLOCK, HOLDLOCK) WHERE run_id = @run_id);
            """;

        InsertRunInjection = $"""
            INSERT INTO {Schema}.run_injections (id, run_id, tenant_id, text, user_id, created_at, delivered_at)
            SELECT @id, @run_id, @tenant_id, @text, @user_id, @created_at, NULL
            WHERE EXISTS (SELECT 1 FROM {Schema}.runs r WHERE r.id = @run_id AND {TenantPredicate("r.tenant_id")})
              AND (SELECT COUNT(*) FROM {Schema}.run_injections i WITH (UPDLOCK, HOLDLOCK)
                   WHERE i.run_id = @run_id AND {TenantPredicate("i.tenant_id")} AND i.delivered_at IS NULL) < @max_pending;
            """;

        ClaimRunInjections = $"""
            UPDATE {Schema}.run_injections
            SET delivered_at = @delivered_at
            OUTPUT inserted.id, inserted.run_id, inserted.tenant_id, inserted.text, inserted.user_id, inserted.created_at, inserted.delivered_at
            WHERE {TenantPredicate("tenant_id")}
              AND delivered_at IS NULL
              AND run_id IN ({RunInjectionIdsMarker});
            """;

        // --- Tool invocations ---

        SelectToolUsage = $"""
            SELECT TOP (@max_tools)
                   t.tool_name,
                   CAST(COUNT(*) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN t.error IS NOT NULL THEN 1 ELSE 0 END), 0) AS bigint),
                   AVG(CAST(t.duration_ms AS float)),
                   MAX(t.created_at)
            FROM {Schema}.tool_invocations t
            JOIN {Schema}.runs r ON r.id = t.run_id
            WHERE {TenantPredicate("r.tenant_id")}
              AND (@started_after IS NULL OR r.started_at > @started_after)
            GROUP BY t.tool_name
            ORDER BY COUNT(*) DESC, t.tool_name;
            """;

        // --- Experiments ---

        const string experimentColumns = """
            id, tenant_id, name, agent_name, variants, status, assignment_key, started_at, ended_at, updated_at,
            canary_policy, rollback_reason
            """;

        SelectExperiments = $"""
            SELECT {experimentColumns}
            FROM {Schema}.experiments
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY name;
            """;

        SelectExperiment = $"""
            SELECT {experimentColumns}
            FROM {Schema}.experiments
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        SelectRunningExperiment = $"""
            SELECT {experimentColumns}
            FROM {Schema}.experiments
            WHERE {TenantPredicate("tenant_id")} AND agent_name = @agent_name AND status = 1;
            """;

        SelectRunningExperimentsWithCanary = $"""
            SELECT {experimentColumns}
            FROM {Schema}.experiments
            WHERE status = 1 AND canary_policy IS NOT NULL;
            """;

        // 🚨 UPDATE affects zero rows for a non-Draft experiment; the INSERT
        // branch runs only when the record does NOT EXIST AT ALL. Otherwise a
        // uniqueness violation would occur. `@@ROWCOUNT` is first captured
        // into a variable: in a compound condition, the counter would be
        // reset if the subquery were evaluated first.
        // canary_policy/rollback_reason are DELIBERATELY ABSENT from the SET
        // list: a Draft edit (SaveAsync) must not erase a rule that
        // SetCanaryPolicyAsync already defined.
        UpsertExperiment = $"""
            DECLARE @updated int;

            UPDATE {Schema}.experiments WITH (UPDLOCK, SERIALIZABLE)
               SET agent_name     = @agent_name,
                   variants       = @variants,
                   assignment_key = @assignment_key,
                   updated_at     = @updated_at
             OUTPUT inserted.id
             WHERE {TenantPredicate("tenant_id")} AND name = @name AND status = 0;

            SET @updated = @@ROWCOUNT;

            IF @updated = 0 AND NOT EXISTS (
                SELECT 1 FROM {Schema}.experiments WITH (UPDLOCK, SERIALIZABLE)
                 WHERE {TenantPredicate("tenant_id")} AND name = @name)
            INSERT INTO {Schema}.experiments (id, tenant_id, name, agent_name, variants, status, assignment_key, updated_at)
            OUTPUT inserted.id
            VALUES (@id, @tenant_id, @name, @agent_name, @variants, 0, @assignment_key, @updated_at);
            """;

        StartExperiment = $"""
            UPDATE {Schema}.experiments
               SET status = 1, started_at = @now, updated_at = @now
             OUTPUT inserted.id
             WHERE {TenantPredicate("tenant_id")} AND name = @name AND status = 0;
            """;

        StopExperiment = $"""
            UPDATE {Schema}.experiments
               SET status = 2, ended_at = @now, updated_at = @now
             OUTPUT inserted.id
             WHERE {TenantPredicate("tenant_id")} AND name = @name AND status = 1;
            """;

        // Runs INDEPENDENTLY of status (Draft or Running) — unlike SaveAsync.
        SetExperimentCanaryPolicy = $"""
            UPDATE {Schema}.experiments
               SET canary_policy = @canary_policy, updated_at = @now
             OUTPUT inserted.id
             WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        AdvanceExperimentCanaryRamp = $"""
            UPDATE {Schema}.experiments
               SET variants = @variants, updated_at = @now
             OUTPUT inserted.id
             WHERE {TenantPredicate("tenant_id")} AND name = @name AND status = 1;
            """;

        RollbackExperimentCanary = $"""
            UPDATE {Schema}.experiments
               SET variants = @variants, status = 2, ended_at = @now, rollback_reason = @rollback_reason, updated_at = @now
             OUTPUT inserted.id
             WHERE {TenantPredicate("tenant_id")} AND name = @name AND status = 1;
            """;

        // EXTRACT(EPOCH FROM (a - b)) * 1000 -> DATEDIFF_BIG(millisecond, b, a).
        // run_avg_scores: FIRST the per-run average, THEN the average of these
        // averages per variant — SAME rationale as PostgreSQL's identical CTE
        // (a direct JOIN would have duplicated the other totals).
        SelectExperimentResults = $"""
            WITH run_avg_scores AS (
                SELECT run_id, AVG(CAST(value AS float)) AS avg_score
                FROM {Schema}.run_scores
                -- RunScore.MessageId is "if EMPTY, the score belongs to the
                -- whole run" -- empty covers both NULL and ''. Matching only
                -- NULL would drop a '' row out of the arm average while the
                -- score summary still counted it as run-level.
                WHERE {TenantPredicate("tenant_id")} AND kind = @score_kind_numeric
                  AND (message_id IS NULL OR message_id = N'')
                GROUP BY run_id
            )
            SELECT r.variant,
                   MAX(r.agent_version),
                   CAST(COUNT(*) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN r.status = @status_completed THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN r.status = @status_failed    THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST(COALESCE(SUM(CASE WHEN r.status = @status_canceled  THEN 1 ELSE 0 END), 0) AS bigint),
                   CAST({TreeSum("input_tokens", "r", true)} AS bigint),
                   CAST({TreeSum("output_tokens", "r", true)} AS bigint),
                   CAST({TreeSum("total_tokens", "r", true)} AS bigint),
                   AVG(CASE WHEN r.completed_at IS NOT NULL
                            THEN CAST(DATEDIFF_BIG(millisecond, r.started_at, r.completed_at) AS float) END),
                   CASE WHEN {CountWhereAnyNotNull(CostAddends, "r")} = 0
                        THEN NULL ELSE {CostTotal("r")} END,
                   {CostCurrencyLabel("r")},
                   AVG(s.avg_score),
                   -- The currencies the arm's cost is in.
                   CAST({CostCurrencyCount("r")} AS bigint)
            FROM {Schema}.runs r
            LEFT JOIN run_avg_scores s ON s.run_id = r.id
            WHERE {TenantPredicate("r.tenant_id")} AND r.experiment_id = @experiment_id AND r.variant IS NOT NULL
            GROUP BY r.variant;
            """;

        // 🚨 The counterpart of generate_series is a recursive CTE.
        // date_trunc(@unit, x) cannot take a parameterized DATEPART; it is
        // written with CASE, and the computation is done on datetime2 and
        // converted back with TODATETIMEOFFSET (values are always written in
        // UTC, so the offset is zero).
        //
        // 🚨 Both ends of DATEDIFF are datetime2. A bare `0` makes the other end an
        // implicit `datetime`, whose range starts in 1753: every instant before it
        // answered error 242 and the endpoint said "the store is down".
        //
        // 🚨 The recursion never adds a bucket to the last one. `bucket + 1 < to` would
        // overflow (error 517) in the last bucket of year 9999, so the step is taken only
        // when `to` lies at least one unit further on, which makes the next bucket at most
        // the bucket that contains `to`. That bucket is dropped by the final `bucket < to`
        // when `to` falls exactly on its boundary.
        //
        // Empty buckets are also returned: otherwise a gap in the chart would
        // look like "zero" instead of "no data".
        // One filter for the buckets and for the series' currency count: a copy
        // that drifted would count the currencies of other runs than the ones it adds.
        var timeSeriesFilter = $"""
                WHERE {TenantPredicate("tenant_id")}
                  AND started_at >= @from_ts AND started_at < @to_ts
                  AND (@agent_name IS NULL OR agent_name = @agent_name)
                  AND (@model_id   IS NULL OR model_id   = @model_id)
                  AND (@kind       IS NULL OR kind       = @kind)
            """;

        // The first instant of the bucket that holds `value`, on datetime2 so that no year of the type's range is
        // left out. `value` is a datetime2 expression.
        static string TruncateToBucket(string value) => $"""
            CASE WHEN @bucket_unit = N'hour'
                 THEN DATEADD(hour, DATEDIFF(hour, {EpochAnchor}, {value}), {EpochAnchor})
                 ELSE DATEADD(day,  DATEDIFF(day,  {EpochAnchor}, {value}), {EpochAnchor})
            END
            """;

        SelectRunTimeSeries = $"""
            WITH buckets AS (
                SELECT {TruncateToBucket("CONVERT(datetime2(7), @from_ts)")} AS bucket
                UNION ALL
                SELECT CASE WHEN @bucket_unit = N'hour'
                            THEN DATEADD(hour, 1, bucket)
                            ELSE DATEADD(day,  1, bucket)
                       END
                FROM buckets
                WHERE CASE WHEN @bucket_unit = N'hour'
                           THEN DATEDIFF(hour, bucket, CONVERT(datetime2(7), @to_ts))
                           ELSE DATEDIFF(day,  bucket, CONVERT(datetime2(7), @to_ts))
                      END >= 1
            ),
            matched AS (
                SELECT {TruncateToBucket("CONVERT(datetime2(7), started_at)")} AS bucket,
                       CAST(COUNT(*) AS bigint) AS runs,
                       CAST(COALESCE(SUM(CASE WHEN status = @status_failed THEN 1 ELSE 0 END), 0) AS bigint) AS failed_runs,
                       CAST({TreeSum("input_tokens", null, true)} AS bigint) AS input_tokens,
                       CAST({TreeSum("output_tokens", null, true)} AS bigint) AS output_tokens,
                       CASE WHEN {CountWhereAnyNotNull(CostAddends, null)} = 0
                            THEN NULL ELSE {CostTotal(null)} END AS cost,
                       AVG(CASE WHEN completed_at IS NOT NULL
                                THEN CAST(DATEDIFF_BIG(millisecond, started_at, completed_at) AS float) END) AS avg_duration_ms
                FROM {Schema}.runs
            {timeSeriesFilter}
                GROUP BY {TruncateToBucket("CONVERT(datetime2(7), started_at)")}
            ),
            -- A point carries no currency, so the WHOLE series is judged as one.
            series AS (
                SELECT CAST({CostCurrencyCount(null)} AS bigint) AS currencies
                FROM {Schema}.runs
            {timeSeriesFilter}
            )
            SELECT TODATETIMEOFFSET(buckets.bucket, 0),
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
            WHERE buckets.bucket < CONVERT(datetime2(7), @to_ts)
              AND @bucket_step >= 0
            ORDER BY buckets.bucket
            OPTION (MAXRECURSION 0);
            """;

        // --- Spans ---

        // LEAST / GREATEST do not exist in SQL Server 2019. In PostgreSQL,
        // these two functions SKIP a NULL argument; the CASE chain builds
        // the same behavior.
        //
        // The header is unique on the (tenant, run) pair, through a filtered unique
        // index. `run_id IS NOT NULL` is spelled out in the WHERE so the optimizer can
        // match the filtered index for a parameterized value and the SERIALIZABLE range
        // lock covers the key that is written, not the table.
        UpsertTrace = $"""
            UPDATE {Schema}.traces WITH (UPDLOCK, SERIALIZABLE)
               SET trace_id   = @trace_id,
                   started_at = CASE WHEN @started_at IS NULL THEN started_at
                                     WHEN started_at IS NULL THEN @started_at
                                     WHEN @started_at < started_at THEN @started_at
                                     ELSE started_at END,
                   ended_at   = CASE WHEN @ended_at IS NULL THEN ended_at
                                     WHEN ended_at IS NULL THEN @ended_at
                                     WHEN @ended_at > ended_at THEN @ended_at
                                     ELSE ended_at END
             OUTPUT inserted.id
             WHERE {TenantPredicate("tenant_id")} AND run_id = @run_id AND run_id IS NOT NULL;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.traces (id, tenant_id, trace_id, run_id, started_at, ended_at)
            OUTPUT inserted.id
            VALUES (@id, @tenant_id, @trace_id, @run_id, @started_at, @ended_at);
            """;

        UpsertSpan = $"""
            UPDATE {Schema}.spans WITH (UPDLOCK, SERIALIZABLE)
               SET ended_at   = @ended_at,
                   attributes = @attributes,
                   status     = @status
             WHERE id = @id;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.spans
                (id, trace_id, parent_span_id, span_id, name, kind, started_at, ended_at, attributes, status)
            VALUES
                (@id, @trace_id, @parent_span_id, @span_id, @name, @kind, @started_at, @ended_at, @attributes, @status);
            """;

        // --- Tool approval rules ---

        // 🚨 New columns are ALWAYS appended at the end: SqlToolApprovalRuleStore.ReadRule
        // reads argument_conditions by fixed ordinal 7 (the PostgreSQL store's
        // ordinal-position lesson applies equally here).
        const string approvalColumns = """
            id, tenant_id, agent_name, tool_name, arguments_hash, created_by, created_at, argument_conditions, source_fingerprint
            """;

        // A second rule is not opened for the same scope; the existing record
        // is returned. UPDATE deliberately replaces a column with itself: the
        // goal is not to write, but to return the existing row via OUTPUT.
        // conditions_hash joined the WHERE match: a data-rule condition
        // set is bound by the same "no unbounded duplicates" rule as arguments_hash.
        // source_fingerprint joined it so a rule for a server that moved to
        // another endpoint is a new rule, never the old one returned in its place.
        InsertToolApprovalRule = $"""
            UPDATE {Schema}.tool_approval_rules WITH (UPDLOCK, SERIALIZABLE)
               SET tool_name = tool_name
             OUTPUT inserted.id, inserted.tenant_id, inserted.agent_name, inserted.tool_name,
                    inserted.arguments_hash, inserted.created_by, inserted.created_at, inserted.argument_conditions,
                    inserted.source_fingerprint
             WHERE {TenantPredicate("tenant_id")}
               AND EXISTS (SELECT agent_name INTERSECT SELECT @agent_name)
               AND tool_name = @tool_name
               AND EXISTS (SELECT arguments_hash INTERSECT SELECT @arguments_hash)
               AND EXISTS (SELECT conditions_hash INTERSECT SELECT @conditions_hash)
               AND EXISTS (SELECT source_fingerprint INTERSECT SELECT @source_fingerprint);

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.tool_approval_rules ({approvalColumns}, conditions_hash)
            OUTPUT inserted.id, inserted.tenant_id, inserted.agent_name, inserted.tool_name,
                   inserted.arguments_hash, inserted.created_by, inserted.created_at, inserted.argument_conditions,
                   inserted.source_fingerprint
            VALUES (@id, @tenant_id, @agent_name, @tool_name, @arguments_hash, @created_by, @created_at, @argument_conditions, @source_fingerprint, @conditions_hash);
            """;

        // --- MCP servers ---

        const string mcpServerOutput = """
            inserted.id, inserted.tenant_id, inserted.name, inserted.description, inserted.endpoint,
            inserted.transport, inserted.headers,
            inserted.enabled, inserted.requires_approval, inserted.created_at, inserted.updated_at,
            inserted.oauth_enabled, inserted.oauth_client_id,
            inserted.oauth_client_secret_configuration_key, inserted.oauth_scopes,
            inserted.oauth_authorization_mode, inserted.header_configuration_keys, inserted.oauth_client_registration,
            inserted.oauth_issuer
            """;

        UpsertMcpServer = $"""
            UPDATE {Schema}.mcp_servers WITH (UPDLOCK, SERIALIZABLE)
               SET description                           = @description,
                   endpoint                              = @endpoint,
                   transport                             = @transport,
                   headers                               = @headers,
                   enabled                               = @enabled,
                   requires_approval                     = @requires_approval,
                   updated_at                            = @now,
                   oauth_enabled                         = @oauth_enabled,
                   oauth_client_id                       = @oauth_client_id,
                   oauth_client_secret_configuration_key = @oauth_client_secret_configuration_key,
                   oauth_scopes                          = @oauth_scopes,
                   oauth_authorization_mode              = @oauth_authorization_mode,
                   header_configuration_keys             = @header_configuration_keys,
                   oauth_client_registration             = @oauth_client_registration,
                   oauth_issuer                          = CASE WHEN @keep_oauth_issuer = 1 THEN oauth_issuer ELSE @oauth_issuer END
             OUTPUT {mcpServerOutput}
             WHERE {TenantPredicate("tenant_id")} AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.mcp_servers ({McpServerColumns})
            OUTPUT {mcpServerOutput}
            VALUES (@id, @tenant_id, @name, @description, @endpoint, @transport,
                    @headers, @enabled, @requires_approval, @now, @now,
                    @oauth_enabled, @oauth_client_id, @oauth_client_secret_configuration_key,
                    @oauth_scopes, @oauth_authorization_mode, @header_configuration_keys, @oauth_client_registration,
                    @oauth_issuer);
            """;

        // --- Tenants ---

        UpsertTenantDescriptor = $"""
            UPDATE {Schema}.tenants WITH (UPDLOCK, SERIALIZABLE)
               SET display_name = @display_name
             OUTPUT inserted.id, inserted.slug, inserted.display_name, inserted.created_at
             WHERE slug = @slug;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.tenants (id, slug, display_name, created_at)
            OUTPUT inserted.id, inserted.slug, inserted.display_name, inserted.created_at
            VALUES (@id, @slug, @display_name, @created_at);
            """;

        // --- Attachments ---

        const string attachmentColumns = """
            id, tenant_id, session_id, run_id, file_name, media_type, byte_size, sha256, created_by, created_at
            """;

        SelectAttachments = $"""
            SELECT {attachmentColumns}
            FROM {Schema}.attachments
            WHERE {TenantPredicate("tenant_id")}
              AND (@session_id IS NULL OR session_id = @session_id)
              {TakeGuard}
            ORDER BY created_at DESC, id DESC
            {Paging}
            """;

        DeleteAttachment = $"""
            DELETE FROM {Schema}.attachments
            OUTPUT deleted.external_uri
            WHERE {TenantPredicate("tenant_id")} AND id = @id;
            """;

        DeleteAttachmentsBySession = $"""
            DELETE FROM {Schema}.attachments
            OUTPUT deleted.external_uri
            WHERE {TenantPredicate("tenant_id")} AND session_id = @session_id;
            """;

        // --- Persistent agent file memory ---

        UpsertAgentFile = $"""
            UPDATE {Schema}.agent_files WITH (UPDLOCK, SERIALIZABLE)
               SET content       = @content,
                   content_bytes = @content_bytes,
                   updated_at    = @now
             WHERE {TenantPredicate("tenant_id")} AND agent_name = @agent_name AND path = @path;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.agent_files (id, tenant_id, agent_name, path, content, created_at, updated_at, content_bytes)
            VALUES (@id, @tenant_id, @agent_name, @path, @content, @now, @now, @content_bytes);
            """;

        // Work Item A: the prefix, depth limit, and glob go down to
        // SQL. SQL Server carries no native regex; the regex_pattern
        // parameter is sent to keep the same call shape as PostgresQueries
        // but is NOT USED here -- the final match is always done client-side
        // with .NET Regex.
        SelectAgentFilesFiltered = $"""
            SELECT path, content
            FROM {Schema}.agent_files
            WHERE {TenantPredicate("tenant_id")} AND agent_name = @agent_name
              AND path LIKE @prefix_like ESCAPE '\'
              AND (@prefix_deep_like IS NULL OR path NOT LIKE @prefix_deep_like ESCAPE '\')
              AND (@name_like IS NULL OR path LIKE @name_like ESCAPE '\')
            ORDER BY path;
            """;

        // --- Workflow'lar ---

        UpsertWorkflow = $"""
            UPDATE {Schema}.workflows WITH (UPDLOCK, SERIALIZABLE)
               SET version    = version + 1,
                   definition = @definition,
                   updated_at = @now
             OUTPUT inserted.version, inserted.updated_at
             WHERE {TenantPredicate("tenant_id")} AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.workflows (id, tenant_id, name, version, definition, created_at, updated_at)
            OUTPUT inserted.version, inserted.updated_at
            VALUES (@id, @tenant_id, @name,
                    (SELECT COALESCE(MAX(version), 0) + 1
                       FROM {Schema}.workflow_definition_versions
                      WHERE {TenantPredicate("tenant_id")} AND name = @name),
                    @definition, @now, @now);
            """;

        // --- Audit trail ---

        SelectAuditLog = $"""
            SELECT id, tenant_id, actor, action, entity, before, after, created_at, prev_hash, hash, key_id
            FROM {Schema}.audit_log
            WHERE {TenantPredicate("tenant_id")}
              AND (@actor          IS NULL OR actor  = @actor)
              AND (@action         IS NULL OR action = @action)
              AND (@entity         IS NULL OR entity = @entity)
              AND (@started_after  IS NULL OR created_at > @started_after)
              AND (@started_before IS NULL OR created_at < @started_before)
              {TakeGuard}
            ORDER BY created_at DESC, id DESC
            OFFSET 0 ROWS FETCH NEXT (CASE WHEN @take < 1 THEN 1 ELSE @take END) ROWS ONLY;
            """;

        // --- Audit hash chain ---

        SelectLastAuditHash = $"""
            SELECT TOP (1) hash, key_id
            FROM {Schema}.audit_log
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY chain_seq DESC;
            """;

        SelectAuditChain = $"""
            SELECT id, tenant_id, actor, action, entity, before, after, created_at, prev_hash, hash, key_id
            FROM {Schema}.audit_log
            WHERE {TenantPredicate("tenant_id")}
              AND hash IS NOT NULL
              AND (@started_after  IS NULL OR created_at >= @started_after)
              AND (@started_before IS NULL OR created_at <= @started_before)
            ORDER BY chain_seq;
            """;

    }
}
