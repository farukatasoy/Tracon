namespace Tracon;

// SqliteQueries initializers: GovernanceAndScores.
internal sealed partial class SqliteQueries
{
    private void InitGovernanceAndScoresQueries()
    {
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
