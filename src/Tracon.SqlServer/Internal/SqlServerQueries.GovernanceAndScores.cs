namespace Tracon;

// SqlServerQueries initializers: GovernanceAndScores.
internal sealed partial class SqlServerQueries
{
    private void InitGovernanceAndScoresQueries()
    {
        // --- Tenant-scoped API keys ---

        InsertApiKey = $"""
            INSERT INTO {Schema}.api_keys ({ApiKeyColumns})
            VALUES (@id, @tenant_id, @name, @key_hash, @key_prefix, @scopes, @expires_at, @revoked_at,
                    @last_used_at, @created_at);
            """;

        // Setup health check (ExternalSurfaceGuard): the tenant
        // filter is DELIBERATELY absent. scopes is a JSON array.
        HasApiKeyWithScope = $"""
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM {Schema}.api_keys
                WHERE revoked_at IS NULL
                  AND (expires_at IS NULL OR expires_at > @now)
                  AND EXISTS (SELECT 1 FROM OPENJSON(scopes) WHERE value = @scope)
            ) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END;
            """;

        const string retentionPolicyOutput = """
            inserted.id, inserted.tenant_id, inserted.target, inserted.max_age_days, inserted.max_rows,
            inserted.archive, inserted.enabled, inserted.created_at, inserted.updated_at
            """;

        // Two-branch upsert pattern: when UPDATE affects 0 rows, the
        // real row is in the SECOND result set; DbHelpers.ReadSingleAsync
        // steps into it with NextResultAsync.
        UpsertRetentionPolicy = $"""
            UPDATE {Schema}.retention_policies WITH (UPDLOCK, SERIALIZABLE)
               SET max_age_days = @max_age_days,
                   max_rows     = @max_rows,
                   archive      = @archive,
                   enabled      = @enabled,
                   updated_at   = @updated_at
             OUTPUT {retentionPolicyOutput}
             WHERE {TenantPredicate("tenant_id")}
               AND target    = @target;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.retention_policies
                ({RetentionPolicyColumns})
             OUTPUT {retentionPolicyOutput}
            VALUES
                (@id, @tenant_id, @target, @max_age_days, @max_rows, @archive, @enabled, @created_at, @updated_at);
            """;

        SelectRetentionRuns = $"""
            SELECT {RetentionRunColumns}
            FROM {Schema}.retention_runs
            WHERE {TenantPredicate("tenant_id")}
              AND (@target IS NULL OR target = @target)
              {TakeGuard}
            ORDER BY started_at DESC, id DESC
            {Paging}
            """;
        const string voiceSessionColumns =
            "id, tenant_id, session_id, agent_name, started_at, ended_at, turns, input_seconds, output_chars, end_reason, created_by, "
            + "provider, model, live_seconds, duration_cost, character_cost, currency, failed_turns";

        // 🚨 MERGE IS NOT USED: first a locked UPDATE, then INSERT if no row exists.
        UpsertVoiceSession = $"""
            UPDATE {Schema}.voice_sessions WITH (UPDLOCK, SERIALIZABLE)
               SET ended_at       = @ended_at,
                   turns          = @turns,
                   input_seconds  = @input_seconds,
                   output_chars   = @output_chars,
                   end_reason     = @end_reason,
                   provider       = @provider,
                   model          = @model,
                   live_seconds   = @live_seconds,
                   duration_cost  = @duration_cost,
                   character_cost = @character_cost,
                   currency       = @currency,
                   failed_turns   = @failed_turns
             WHERE id = @id;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.voice_sessions
                ({voiceSessionColumns})
            VALUES
                (@id, @tenant_id, @session_id, @agent_name, @started_at, @ended_at, @turns, @input_seconds, @output_chars, @end_reason, @created_by,
                 @provider, @model, @live_seconds, @duration_cost, @character_cost, @currency, @failed_turns);
            """;

        SelectVoiceSessions = $"""
            SELECT {voiceSessionColumns}
            FROM {Schema}.voice_sessions
            WHERE {TenantPredicate("tenant_id")}
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@session_id IS NULL OR session_id = @session_id)
              {TakeGuard}
            ORDER BY started_at DESC, id DESC
            {Paging}
            """;

        // -------------------------------------------------------------------
        // Run/message score
        // -------------------------------------------------------------------

        const string runScoreOutput =
            "inserted.id, inserted.tenant_id, inserted.run_id, inserted.message_id, inserted.kind, " +
            "inserted.value, inserted.comment, inserted.source, inserted.author, inserted.created_at, " +
            "inserted.name, inserted.text_value, inserted.evaluator_version";

        // 🚨 MERGE IS NOT USED: first a locked UPDATE, then INSERT if
        // no row exists.
        //
        // 🚨 NULL uniqueness works in REVERSE here: the
        // `author = @author` comparison ALWAYS returns UNKNOWN when @author
        // is NULL (an identity-less setup) -- no row matches and the flow
        // falls through to INSERT. This is DELIBERATE: the uniqueness index
        // is filtered with `WHERE author IS NOT NULL` for the same reason
        // (migration 0005).
        //
        // 🚨 message_key, NOT ISNULL(message_id, N''), closes a defect.
        // Wrapping the COLUMN in
        // ISNULL made the predicate non-sargable, so WITH (UPDLOCK,
        // SERIALIZABLE) could not range-lock `run_scores_target_author_name_idx`
        // and two concurrent upserts of the same target both inserted.
        // `message_key` (migration 0037) is a PERSISTED computed column that
        // carries the SAME normalization as a plain, indexed value -- the
        // predicate wraps only the PARAMETER, which does not affect sargability.
        UpsertRunScore = $"""
            UPDATE {Schema}.run_scores WITH (UPDLOCK, SERIALIZABLE)
               SET kind              = @kind,
                   value             = @value,
                   text_value        = @text_value,
                   comment           = @comment,
                   source            = @source,
                   created_at        = @created_at,
                   evaluator_version = @evaluator_version
             OUTPUT {runScoreOutput}
             WHERE {TenantPredicate("tenant_id")}
               AND run_id = @run_id
               AND message_key = ISNULL(@message_id, N'')
               AND author = @author
               AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.run_scores ({RunScoreColumns})
            OUTPUT {runScoreOutput}
            VALUES (@id, @tenant_id, @run_id, @message_id, @kind, @value, @comment, @source, @author, @created_at, @name, @text_value, @evaluator_version);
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
                   OR (@target = 1 AND ({prefix}message_id IS NULL OR {prefix}message_id = N''))
                   OR (@target = 2 AND {prefix}message_id IS NOT NULL AND {prefix}message_id <> N''))
            """;

        // The ByAgent query joins `runs` directly, so its agent filter is a
        // plain column comparison; the other four have no such join and reach
        // the agent name through a subquery instead.
        var scoreAgentFilterViaSubquery = $"""
              AND (@agent_name IS NULL OR run_id IN (SELECT id FROM {Schema}.runs WHERE {TenantPredicate("tenant_id")} AND agent_name = @agent_name))
            """;

        SelectRunScoreSummary = $"""
            SELECT TOP (@max_rows)
                   name,
                   kind,
                   CAST(COUNT(*) AS bigint),
                   CAST(COUNT(*) - COUNT(value) AS bigint),
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}.run_scores
            WHERE {TenantPredicate("tenant_id")}
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY name, kind
            ORDER BY COUNT(*) DESC, name;

            -- Second result set: this breakdown's category counts. Fetched
            -- UNBOUNDED (no TOP here) and capped per name in code, because the
            -- cap is PER GROUP, not over the whole result set.
            SELECT name,
                   text_value,
                   CAST(COUNT(*) AS bigint)
            FROM {Schema}.run_scores
            WHERE {TenantPredicate("tenant_id")}
              AND kind = @kind_categorical
              AND text_value IS NOT NULL
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY name, text_value
            ORDER BY name, COUNT(*) DESC;

            -- Third result set: breakdown by author. Scores with no author
            -- (an identity-less setup) are excluded.
            SELECT TOP (@max_rows)
                   author,
                   kind,
                   CAST(COUNT(*) AS bigint),
                   CAST(COUNT(*) - COUNT(value) AS bigint),
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}.run_scores
            WHERE {TenantPredicate("tenant_id")}
              AND author IS NOT NULL AND author <> N''
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY author, kind
            ORDER BY COUNT(*) DESC, author;

            -- Fourth result set: breakdown by source.
            SELECT TOP (@max_rows)
                   source,
                   kind,
                   CAST(COUNT(*) AS bigint),
                   CAST(COUNT(*) - COUNT(value) AS bigint),
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}.run_scores
            WHERE {TenantPredicate("tenant_id")}
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY source, kind
            ORDER BY COUNT(*) DESC, source;

            -- Fifth result set: breakdown by the agent that produced the
            -- scored run (a score itself carries no agent name).
            SELECT TOP (@max_rows)
                   r.agent_name,
                   s.kind,
                   CAST(COUNT(*) AS bigint),
                   CAST(COUNT(*) - COUNT(s.value) AS bigint),
                   AVG(s.value),
                   MIN(s.value),
                   MAX(s.value)
            FROM {Schema}.run_scores AS s
            JOIN {Schema}.runs AS r ON r.tenant_id = s.tenant_id AND r.id = s.run_id
            WHERE {TenantPredicate("s.tenant_id")}
            {ScoreFilter("s.")}
              AND (@agent_name IS NULL OR r.agent_name = @agent_name)
            GROUP BY r.agent_name, s.kind
            ORDER BY COUNT(*) DESC, r.agent_name;
            """;

        // 1900-01-01 was a Monday, so DATEDIFF(day, anchor, x) modulo 7 gives the number
        // of days since the preceding Monday directly (ISO 8601), without a
        // locale-dependent DATEFIRST/DATEPART(weekday, ...) computation --
        // matching RunScoreBucketing.Truncate. The remainder of a negative number is
        // negative in T-SQL, so a day before the anchor is brought back into 0..6
        // first; without that, every day before 1900 truncated to the FOLLOWING Monday.
        // Both ends of DATEDIFF are datetime2: a bare `0` is a `datetime`, which stops at 1753.
        static string BucketExpr(string prefix) => $"""
            CASE @bucket_unit
                WHEN N'hour' THEN DATEADD(hour, DATEDIFF(hour, {EpochAnchor}, CONVERT(datetime2(7), {prefix}created_at)), {EpochAnchor})
                WHEN N'day'  THEN DATEADD(day,  DATEDIFF(day,  {EpochAnchor}, CONVERT(datetime2(7), {prefix}created_at)), {EpochAnchor})
                ELSE DATEADD(day,
                             DATEDIFF(day, {EpochAnchor}, CONVERT(datetime2(7), {prefix}created_at))
                                 - (DATEDIFF(day, {EpochAnchor}, CONVERT(datetime2(7), {prefix}created_at)) % 7 + 7) % 7,
                             {EpochAnchor})
            END
            """;

        // A single result set, run only when RunScoreQuery.Bucket is given
        // (154: no cost when it is not). Buckets with no
        // matching score are NOT produced -- a sparse series, unlike
        // SelectRunTimeSeries.
        SelectRunScoreSeries = $"""
            SELECT TODATETIMEOFFSET({BucketExpr(string.Empty)}, 0),
                   name,
                   kind,
                   CAST(COUNT(*) AS bigint),
                   CAST(COUNT(*) - COUNT(value) AS bigint),
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}.run_scores
            WHERE {TenantPredicate("tenant_id")}
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY {BucketExpr(string.Empty)}, name, kind
            ORDER BY 1, name;
            """;

        // MERGE is not used. Two-branch pattern: first UPDATE (if we
        // are the owner or the lease expired), then INSERT only if the row is
        // absent. Both branches return the same single column (name) the
        // same way; DbHelpers.ExecuteScalarAsync falls through to the second
        // result set by itself against the multi-result-set trap.
        AcquireSingletonLease = $"""
            DECLARE @updated int;

            UPDATE {Schema}.singleton_leases WITH (UPDLOCK, SERIALIZABLE)
               SET owner_id = @owner_id, expires_at = {LeaseInstant("lease_until")}, updated_at = {LeaseNow}
             OUTPUT inserted.name
             WHERE name = @name AND (owner_id = @owner_id OR expires_at < {LeaseNow});

            SET @updated = @@ROWCOUNT;

            IF @updated = 0 AND NOT EXISTS (
                SELECT 1 FROM {Schema}.singleton_leases WITH (UPDLOCK, SERIALIZABLE)
                 WHERE name = @name)
            INSERT INTO {Schema}.singleton_leases (name, owner_id, expires_at, updated_at)
            OUTPUT inserted.name
            VALUES (@name, @owner_id, {LeaseInstant("lease_until")}, {LeaseNow});
            """;

        // Rate-limit window counter. MERGE is not used: the two-branch
        // pattern of AcquireSingletonLease, inside the transaction ExecuteUpsertAsync opens.
        // Every column reference on the right of SET reads the row as it was BEFORE the
        // update, so the two CASE expressions see the same stored window. A later window
        // restarts the count; an earlier one is counted in the stored window and does not
        // move it back. Both branches return the same two columns; DbHelpers.ReadSingleAsync
        // falls through to the second result set when the UPDATE touched no row.
        IncrementRateLimitCounter = $"""
            DECLARE @updated int;

            UPDATE {Schema}.rate_limit_counters WITH (UPDLOCK, SERIALIZABLE)
               SET permit_count = CASE WHEN @window_start > window_start THEN 1 ELSE permit_count + 1 END,
                   window_start = CASE WHEN @window_start > window_start THEN @window_start ELSE window_start END
            OUTPUT inserted.window_start, inserted.permit_count
             WHERE partition_key = @partition_key;

            SET @updated = @@ROWCOUNT;

            IF @updated = 0 AND NOT EXISTS (
                SELECT 1 FROM {Schema}.rate_limit_counters WITH (UPDLOCK, SERIALIZABLE)
                 WHERE partition_key = @partition_key)
            INSERT INTO {Schema}.rate_limit_counters (partition_key, window_start, permit_count)
            OUTPUT inserted.window_start, inserted.permit_count
            VALUES (@partition_key, @window_start, 1);
            """;

        // Removes the counters whose window is over; see IRateLimitCounterStore.RemoveEndedWindowsAsync. One statement, so a
        // deadlock victim is sent again whole (SqlDialect.RetriesStatementDeadlocks) and removes the same rows.
        RemoveEndedRateLimitCounters = $"""
            DELETE FROM {Schema}.rate_limit_counters
             WHERE window_start < @ended_before;
            """;

        // Plain INSERT: a uniqueness violation is caught with
        // SqlDialect.IsUniqueViolation, the caller reads the existing row with
        // SelectIdempotencyKey.
        // 🚨 `key` is a RESERVED word; it is bracket-quoted as [key].
        InsertIdempotencyKey = $"""
            INSERT INTO {Schema}.idempotency_keys (tenant_id, [key], fingerprint, state, created_at)
            VALUES (@tenant_id, @key, @fingerprint, 0, @created_at);
            """;

        SelectIdempotencyKey = $"""
            SELECT state, fingerprint, status_code, content_type, body, run_id, headers, created_at
              FROM {Schema}.idempotency_keys
             WHERE {TenantPredicate("tenant_id")} AND [key] = @key;
            """;

        CompleteIdempotencyKey = $"""
            UPDATE {Schema}.idempotency_keys
               SET state = 2, status_code = @status_code, content_type = @content_type,
                   body = @body, run_id = @run_id, headers = @headers, completed_at = @completed_at
             WHERE {TenantPredicate("tenant_id")} AND [key] = @key AND (@reserved_at IS NULL OR (state = 0 AND created_at = @reserved_at));
            """;

        DeleteIdempotencyKey = $"""
            DELETE FROM {Schema}.idempotency_keys
             WHERE {TenantPredicate("tenant_id")} AND [key] = @key AND (@reserved_at IS NULL OR (state = 0 AND created_at = @reserved_at));
            """;

        TakeOverIdempotencyKey = $"""
            UPDATE {Schema}.idempotency_keys
               SET fingerprint = @fingerprint, created_at = @created_at
             WHERE {TenantPredicate("tenant_id")} AND [key] = @key AND state = 0 AND created_at <= @cutoff;
            """;

        // The SAME pattern as ClaimOrphanedRuns: closed rows are read via
        // OUTPUT. There is NO tenant filter -- this is a maintenance
        // operation.
        ExpirePendingApprovals = $"""
            UPDATE a
               SET status = @status_expired
            OUTPUT inserted.id, inserted.tenant_id, inserted.run_id, inserted.session_id,
                   inserted.request_id, inserted.tool_name, inserted.arguments, inserted.status,
                   inserted.decided_by, inserted.decided_at, inserted.expires_at, inserted.created_at,
                   inserted.presentation
              FROM {Schema}.pending_approvals AS a
             WHERE a.id IN (
                       SELECT TOP (@max) id FROM {Schema}.pending_approvals
                        WHERE status = @status_pending AND expires_at < @older_than
                     ORDER BY expires_at ASC
                   );
            """;

        // The workflow request inbox (see PostgreSQL for the pattern). SQL Server has
        // no row-value IN, so the candidates are a CTE joined back on the key. take >= 1 is
        // guaranteed by the store, which cuts it to 1..200.
        SelectWorkflowRequests = BuildSelectWorkflowRequests("OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;");

        SelectStrandedWorkflowRequests = BuildSelectStrandedWorkflowRequests("TOP (@max) ", ";");

        ExpireWorkflowRequests = $"""
            WITH due AS (
                SELECT TOP (@max) run_id, request_id FROM {Schema}.workflow_requests
                 WHERE status = @status_open AND expires_at IS NOT NULL AND expires_at <= @now
                 ORDER BY expires_at ASC
            )
            UPDATE w
               SET status = @status_closed, closed_at = @now
            OUTPUT inserted.run_id, inserted.request_id, inserted.tenant_id, inserted.session_id,
                   inserted.workflow_name, inserted.port_id, inserted.event_seq, inserted.requested_at,
                   inserted.expires_at, inserted.status, inserted.answered_at,
                   inserted.last_response_run_id, inserted.closed_at
              FROM {Schema}.workflow_requests AS w
              JOIN due ON due.run_id = w.run_id AND due.request_id = w.request_id
             WHERE w.status = @status_open;
            """;

        // -------------------------------------------------------------------
        // Tenant provider bindings (BYOK) and egress policy
        // -------------------------------------------------------------------

        // Two-branch upsert (no MERGE). Neither branch needs OUTPUT --
        // UpsertAsync returns no value -- so the "OUTPUT lands
        // in the second result set" pitfall does not apply here.
        UpsertTenantProviderBinding = $"""
            UPDATE {Schema}.tenant_provider_bindings WITH (UPDLOCK, SERIALIZABLE)
               SET api_key_configuration_name = @api_key_configuration_name,
                   endpoint = @endpoint,
                   updated_at = @updated_at
             WHERE {TenantPredicate("tenant_id")} AND provider_name = @provider_name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.tenant_provider_bindings ({TenantProviderBindingColumns})
            VALUES (@tenant_id, @provider_name, @api_key_configuration_name, @endpoint, @updated_at);
            """;

        UpsertTenantEgressPolicy = $"""
            UPDATE {Schema}.tenant_egress_policies WITH (UPDLOCK, SERIALIZABLE)
               SET allowed_providers = @allowed_providers,
                   updated_at = @updated_at
             WHERE {TenantPredicate("tenant_id")};

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.tenant_egress_policies (tenant_id, allowed_providers, updated_at)
            VALUES (@tenant_id, @allowed_providers, @updated_at);
            """;

        UpsertTenantToolPolicy = $"""
            UPDATE {Schema}.tenant_tool_policies WITH (UPDLOCK, SERIALIZABLE)
               SET allowed_tools = @allowed_tools,
                   granted_permissions = @granted_permissions,
                   updated_at = @updated_at
             WHERE {TenantPredicate("tenant_id")};

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.tenant_tool_policies (tenant_id, allowed_tools, granted_permissions, updated_at)
            VALUES (@tenant_id, @allowed_tools, @granted_permissions, @updated_at);
            """;

    }
}
