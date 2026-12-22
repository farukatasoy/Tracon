namespace Tracon;

// PostgresQueries initializers: GovernanceAndScores.
internal sealed partial class PostgresQueries
{
    private void InitGovernanceAndScoresQueries()
    {
        // --- Evaluation / eval ---

        UpsertEvalSuite = $"""
            INSERT INTO {Schema}.eval_suites
                (id, tenant_id, name, description, agent_name, checks, created_at, updated_at)
            VALUES
                (@id, @tenant_id, @name, @description, @agent_name, @checks, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET description = EXCLUDED.description,
                    agent_name  = EXCLUDED.agent_name,
                    checks      = EXCLUDED.checks,
                    updated_at  = EXCLUDED.updated_at
            RETURNING {SuiteColumns};
            """;

        // 🚨 `seq` is generated atomically here BY THE STORE (a MAX+1
        // subquery); the caller does not compute it
        // Two concurrent
        // promotions can compute the same seq; in that case the
        // eval_cases_suite_seq_uq violation is caught by
        // SqlDialect.IsUniqueViolation and SqlEvalStore retries. A
        // source_run_id conflict (the same run promoted twice) hits the same
        // catch but is interpreted differently: SqlEvalStore reads the
        // existing case with SelectEvalCaseBySourceRun and returns it.
        InsertEvalCaseWithComputedSeq = $"""
            INSERT INTO {Schema}.eval_cases
                (id, suite_id, seq, query, expected_output, expected_tool_calls, context,
                 source_run_id, source_kind, promoted_at, parameters, follow_up_turns)
            VALUES
                (@id, @suite_id,
                 COALESCE((SELECT MAX(seq) FROM {Schema}.eval_cases WHERE suite_id = @suite_id), -1) + 1,
                 @query, @expected_output, @expected_tool_calls, @context,
                 @source_run_id, @source_kind, @promoted_at, @parameters, @follow_up_turns)
            RETURNING {EvalCaseColumns};
            """;

        InsertEvalRun = $"""
            INSERT INTO {Schema}.eval_runs
                (id, tenant_id, suite_id, job_id, status, total, passed, failed, started_at)
            VALUES (@id, @tenant_id, @suite_id, @job_id, 0, @total, 0, 0, @started_at)
            RETURNING {EvalRunColumns};
            """;

        SelectEvalRuns = $"""
            SELECT {EvalRunColumns}
            FROM {Schema}.eval_runs
            WHERE (@tenant_id IS NULL OR tenant_id = @tenant_id)
              AND (@suite_id  IS NULL OR suite_id  = @suite_id)
            ORDER BY started_at DESC, id DESC
            OFFSET @skip LIMIT @take;
            """;

        // -------------------------------------------------------------------
        // Quota
        // -------------------------------------------------------------------

        // 🚨 The conflict target is the expression COALESCE(agent_name, ''),
        // not the column list: PostgreSQL does not count NULLs as equal to
        // each other, and a plain (tenant_id, agent_name, period) target
        // would allow the same rule with agent_name NULL to be added an
        // unlimited number of times. The unique index is also built with the
        // same expression (migration 0012).
        UpsertQuota = $"""
            INSERT INTO {Schema}.quotas
                ({QuotaColumns})
            VALUES
                (@id, @tenant_id, @agent_name, @period, @max_runs, @max_tokens, @max_cost, @enabled,
                 @created_at, @updated_at)
            ON CONFLICT (tenant_id, COALESCE(agent_name, ''), period) DO UPDATE
               SET max_runs   = EXCLUDED.max_runs,
                   max_tokens = EXCLUDED.max_tokens,
                   max_cost   = EXCLUDED.max_cost,
                   enabled    = EXCLUDED.enabled,
                   updated_at = EXCLUDED.updated_at
            RETURNING {QuotaColumns};
            """;

        SelectQuotas = $"""
            SELECT {QuotaColumns}
            FROM {Schema}.quotas
            WHERE tenant_id = @tenant_id
            ORDER BY COALESCE(agent_name, ''), period;
            """;

        // Consumption is incremented ATOMICALLY. Concurrent runs increment
        // the same row and no increment is lost; with a read-modify-write
        // sequence instead, one of two runs finishing at the same time would
        // be silently swallowed.
        AddQuotaUsage = $"""
            INSERT INTO {Schema}.quota_usage
                (tenant_id, agent_name, period, period_start, runs, tokens, cost, updated_at)
            VALUES
                (@tenant_id, @agent_name, @period, @period_start, @runs, @tokens, @cost, @updated_at)
            ON CONFLICT (tenant_id, agent_name, period, period_start) DO UPDATE
               SET runs       = {Schema}.quota_usage.runs   + EXCLUDED.runs,
                   tokens     = {Schema}.quota_usage.tokens + EXCLUDED.tokens,
                   cost       = {Schema}.quota_usage.cost   + EXCLUDED.cost,
                   updated_at = EXCLUDED.updated_at;
            """;

        // 🚨 notified_thresholds is a ',key1,key2,'-delimited list -- comma on
        // BOTH sides of every entry, so a LIKE membership check can never
        // false-positive on a digit-prefix collision. Affected rows = 0 means
        // either the row does not exist yet, or the key is already present --
        // the caller cannot tell which and does not need to.
        TryClaimQuotaThresholdNotification = $"""
            UPDATE {Schema}.quota_usage
               SET notified_thresholds = COALESCE(notified_thresholds, ',') || @key || ','
             WHERE tenant_id = @tenant_id AND agent_name = @agent_name
               AND period = @period AND period_start = @period_start
               AND (notified_thresholds IS NULL OR notified_thresholds NOT LIKE '%,' || @key || ',%');
            """;

        // -------------------------------------------------------------------
        // Webhook
        // -------------------------------------------------------------------

        // 🚨 ON CONFLICT names ONE index. Two writers that save the same new record (the same identifier and the same
        // name) both pass the check of the name index before either has written to it, and the second then fails on the
        // primary key when the first commits. Measured: about one send in five failed that way with eight writers. The
        // writers of one (tenant, name) are put in a line before the insert instead: the lock is taken while the row is
        // built, so the second writer reaches the check after the first has committed and updates the row it finds.
        // The lock lives as long as the statement's own transaction; nothing else takes it.
        UpsertWebhookSubscription = $"""
            INSERT INTO {Schema}.webhook_subscriptions
                ({WebhookSubscriptionColumns})
            SELECT @id, @tenant_id, @name, @url, @events, @secret_configuration_key, @headers, @enabled,
                   @consecutive_failures, @created_at, @updated_at, @header_configuration_keys
              FROM (SELECT pg_advisory_xact_lock(
                        hashtextextended('{Schema}.webhook_subscriptions' || chr(31) || @tenant_id || chr(31) || @name, 0))
                   ) AS serialized
            ON CONFLICT (tenant_id, name) DO UPDATE
               SET url                       = EXCLUDED.url,
                   events                    = EXCLUDED.events,
                   secret_configuration_key  = EXCLUDED.secret_configuration_key,
                   headers                   = EXCLUDED.headers,
                   enabled                   = EXCLUDED.enabled,
                   consecutive_failures      = EXCLUDED.consecutive_failures,
                   updated_at                = EXCLUDED.updated_at,
                   header_configuration_keys = EXCLUDED.header_configuration_keys
            RETURNING {WebhookSubscriptionColumns};
            """;

        // events is a text[] column; = ANY(...) looks for an exact match and
        // can use an index. A LIKE-based search would wrongly match the
        // 'run.completed.v2' subscription too when looking for
        // 'run.completed'.
        SelectWebhookSubscriptionsForEvent = $"""
            SELECT {WebhookSubscriptionColumns}
            FROM {Schema}.webhook_subscriptions
            WHERE tenant_id = @tenant_id AND enabled = true AND @event_type = ANY (events)
            ORDER BY name;
            """;

        // The consecutive-failure counter and auto-disable are done in a
        // SINGLE statement; a read-modify-write sequence would race with
        // concurrent deliveries. The returned row answers the question "did
        // this call switch the subscription off".
        // RETURNING sees only the row AFTER the update, so the state before it
        // comes from a locked read in the same statement. 🚨 FOR UPDATE is
        // what makes the answer exact: without it two concurrent failures at
        // the threshold both read the old enabled = true under READ
        // COMMITTED and both answer true. With it the second one waits for the
        // first, reads the row the first one left (off) and answers false.
        // A failure of the delivery the counter counted last is that failure written again: the row is not
        // updated and no row answers. The lock makes a concurrent repeat see the delivery the first one wrote.
        UpdateWebhookSubscriptionOutcome = $"""
            WITH previous AS MATERIALIZED (
                SELECT id, enabled
                  FROM {Schema}.webhook_subscriptions
                 WHERE id = @id
                   FOR UPDATE)
            UPDATE {Schema}.webhook_subscriptions AS s
               SET consecutive_failures = CASE WHEN @succeeded THEN 0 ELSE s.consecutive_failures + 1 END,
                   enabled = CASE
                       WHEN @succeeded THEN s.enabled
                       WHEN @threshold > 0 AND s.consecutive_failures + 1 >= @threshold THEN false
                       ELSE s.enabled
                   END,
                   last_failure_delivery_id = CASE WHEN @succeeded THEN s.last_failure_delivery_id ELSE @delivery_id END,
                   updated_at = @updated_at
              FROM previous AS p
             WHERE s.id = p.id
               AND (@succeeded OR s.last_failure_delivery_id IS DISTINCT FROM @delivery_id)
            RETURNING p.enabled AND NOT s.enabled;
            """;

        SelectWebhookDeliveries = $"""
            SELECT {WebhookDeliveryColumns}
            FROM {Schema}.webhook_deliveries
            WHERE tenant_id = @tenant_id
              AND (@subscription_id IS NULL OR subscription_id = @subscription_id)
              AND (@status          IS NULL OR status          = @status)
            ORDER BY created_at DESC, id DESC
            OFFSET @skip LIMIT @take;
            """;

        // -------------------------------------------------------------------
        // Tenant-scoped API keys
        // -------------------------------------------------------------------

        InsertApiKey = $"""
            INSERT INTO {Schema}.api_keys
                ({ApiKeyColumns})
            VALUES
                (@id, @tenant_id, @name, @key_hash, @key_prefix, @scopes, @expires_at, @revoked_at,
                 @last_used_at, @created_at);
            """;

        // Setup health check (ExternalSurfaceGuard): the tenant
        // filter is DELIBERATELY absent.
        HasApiKeyWithScope = $"""
            SELECT EXISTS (
                SELECT 1 FROM {Schema}.api_keys
                WHERE revoked_at IS NULL
                  AND (expires_at IS NULL OR expires_at > @now)
                  AND @scope = ANY (scopes)
            );
            """;

        UpsertRetentionPolicy = $"""
            INSERT INTO {Schema}.retention_policies
                ({RetentionPolicyColumns})
            VALUES
                (@id, @tenant_id, @target, @max_age_days, @max_rows, @archive, @enabled, @created_at, @updated_at)
            ON CONFLICT (tenant_id, target) DO UPDATE
               SET max_age_days = EXCLUDED.max_age_days,
                   max_rows     = EXCLUDED.max_rows,
                   archive      = EXCLUDED.archive,
                   enabled      = EXCLUDED.enabled,
                   updated_at   = EXCLUDED.updated_at
            RETURNING {RetentionPolicyColumns};
            """;

        SelectRetentionRuns = $"""
            SELECT {RetentionRunColumns}
            FROM {Schema}.retention_runs
            WHERE tenant_id = @tenant_id
              AND (@target IS NULL OR target = @target)
            ORDER BY started_at DESC, id DESC
            OFFSET @skip LIMIT @take;
            """;
        const string voiceSessionColumns =
            "id, tenant_id, session_id, agent_name, started_at, ended_at, turns, input_seconds, output_chars, end_reason, created_by, "
            + "provider, model, live_seconds, duration_cost, character_cost, currency, failed_turns";

        UpsertVoiceSession = $"""
            INSERT INTO {Schema}.voice_sessions
                ({voiceSessionColumns})
            VALUES
                (@id, @tenant_id, @session_id, @agent_name, @started_at, @ended_at, @turns, @input_seconds, @output_chars, @end_reason, @created_by,
                 @provider, @model, @live_seconds, @duration_cost, @character_cost, @currency, @failed_turns)
            ON CONFLICT (id) DO UPDATE
               SET ended_at       = EXCLUDED.ended_at,
                   turns          = EXCLUDED.turns,
                   input_seconds  = EXCLUDED.input_seconds,
                   output_chars   = EXCLUDED.output_chars,
                   end_reason     = EXCLUDED.end_reason,
                   provider       = EXCLUDED.provider,
                   model          = EXCLUDED.model,
                   live_seconds   = EXCLUDED.live_seconds,
                   duration_cost  = EXCLUDED.duration_cost,
                   character_cost = EXCLUDED.character_cost,
                   currency       = EXCLUDED.currency,
                   failed_turns   = EXCLUDED.failed_turns;
            """;

        SelectVoiceSessions = $"""
            SELECT {voiceSessionColumns}
            FROM {Schema}.voice_sessions
            WHERE tenant_id = @tenant_id
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@session_id IS NULL OR session_id = @session_id)
            ORDER BY started_at DESC, id DESC
            OFFSET @skip LIMIT @take;
            """;

        // -------------------------------------------------------------------
        // Run/message score
        // -------------------------------------------------------------------

        // 🚨 The conflict target is the expression COALESCE(message_id, '')
        // (must be IDENTICAL to the uniqueness index in migration 0017);
        // author is a plain column -- when it is NULL no conflict occurs at
        // all and every call opens a new row (no silent uniqueness
        // mechanism is introduced for an identity-less setup).
        UpsertRunScore = $"""
            INSERT INTO {Schema}.run_scores
                ({RunScoreColumns})
            VALUES
                (@id, @tenant_id, @run_id, @message_id, @kind, @value, @comment, @source, @author, @created_at, @name, @text_value, @evaluator_version)
            ON CONFLICT (tenant_id, run_id, COALESCE(message_id, ''), author, name) DO UPDATE
               SET kind              = EXCLUDED.kind,
                   value             = EXCLUDED.value,
                   text_value        = EXCLUDED.text_value,
                   comment           = EXCLUDED.comment,
                   source            = EXCLUDED.source,
                   created_at        = EXCLUDED.created_at,
                   evaluator_version = EXCLUDED.evaluator_version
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
              AND (@agent_name IS NULL OR run_id IN (SELECT id FROM {Schema}.runs WHERE tenant_id = @tenant_id AND agent_name = @agent_name))
            """;

        SelectRunScoreSummary = $"""
            SELECT name,
                   kind,
                   COUNT(*)::bigint,
                   (COUNT(*) - COUNT(value))::bigint,
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}.run_scores
            WHERE tenant_id = @tenant_id
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY name, kind
            ORDER BY COUNT(*) DESC, name
            LIMIT @max_rows;

            -- Second result set: this breakdown's category counts. Fetched
            -- UNBOUNDED (no @max_rows here) and capped per name in code,
            -- because the cap is PER GROUP, not over the whole result set.
            SELECT name,
                   text_value,
                   COUNT(*)::bigint
            FROM {Schema}.run_scores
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
                   COUNT(*)::bigint,
                   (COUNT(*) - COUNT(value))::bigint,
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}.run_scores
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
                   COUNT(*)::bigint,
                   (COUNT(*) - COUNT(value))::bigint,
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}.run_scores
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
                   COUNT(*)::bigint,
                   (COUNT(*) - COUNT(s.value))::bigint,
                   AVG(s.value),
                   MIN(s.value),
                   MAX(s.value)
            FROM {Schema}.run_scores AS s
            JOIN {Schema}.runs AS r ON r.tenant_id = s.tenant_id AND r.id = s.run_id
            WHERE s.tenant_id = @tenant_id
            {ScoreFilter("s.")}
              AND (@agent_name IS NULL OR r.agent_name = @agent_name)
            GROUP BY r.agent_name, s.kind
            ORDER BY COUNT(*) DESC, r.agent_name
            LIMIT @max_rows;
            """;

        // A single result set, run only when RunScoreQuery.Bucket is given
        // (154: no cost when it is not). Buckets with no
        // matching score are NOT produced -- a sparse series, unlike
        // SelectRunTimeSeries. date_trunc('week', ...) truncates to the
        // preceding Monday (ISO 8601), matching RunScoreBucketing.Truncate.
        // TruncateUtc (declared above, by SelectRunTimeSeries) keeps this
        // independent of the server's session time zone.
        SelectRunScoreSeries = $"""
            SELECT {TruncateUtc("@bucket_unit", "created_at")} AS bucket,
                   name,
                   kind,
                   COUNT(*)::bigint,
                   (COUNT(*) - COUNT(value))::bigint,
                   AVG(value),
                   MIN(value),
                   MAX(value)
            FROM {Schema}.run_scores
            WHERE tenant_id = @tenant_id
            {ScoreFilter(string.Empty)}
            {scoreAgentFilterViaSubquery}
            GROUP BY {TruncateUtc("@bucket_unit", "created_at")}, name, kind
            ORDER BY bucket, name;
            """;

        // If the lease is held by someone else and has not expired, WHERE
        // stays false; the conflict row is NOT UPDATED and RETURNING
        // produces no row (the PostgreSQL side of the rule: a single-statement
        // upsert, no second result set).
        AcquireSingletonLease = $"""
            INSERT INTO {Schema}.singleton_leases (name, owner_id, expires_at, updated_at)
            VALUES (@name, @owner_id, {LeaseInstant("lease_until")}, {LeaseNow})
            ON CONFLICT (name) DO UPDATE SET
                owner_id   = EXCLUDED.owner_id,
                expires_at = EXCLUDED.expires_at,
                updated_at = EXCLUDED.updated_at
            WHERE {Schema}.singleton_leases.owner_id = EXCLUDED.owner_id
               OR {Schema}.singleton_leases.expires_at < {LeaseNow}
            RETURNING name;
            """;

        // Rate-limit window counter. One atomic upsert; ON CONFLICT DO UPDATE
        // locks the row, so concurrent callers are counted one after the other. Every
        // right-hand side reads the row as it was BEFORE the update, so the CASE and
        // GREATEST see the same stored window. A later window restarts the count; an
        // earlier one (a slow clock) is counted in the stored window and does not move it back.
        IncrementRateLimitCounter = $"""
            INSERT INTO {Schema}.rate_limit_counters (partition_key, window_start, permit_count)
            VALUES (@partition_key, @window_start, 1)
            ON CONFLICT (partition_key) DO UPDATE SET
                permit_count = CASE
                    WHEN EXCLUDED.window_start > {Schema}.rate_limit_counters.window_start THEN 1
                    ELSE {Schema}.rate_limit_counters.permit_count + 1
                END,
                window_start = GREATEST({Schema}.rate_limit_counters.window_start, EXCLUDED.window_start)
            RETURNING window_start, permit_count;
            """;

        // Removes the counters whose window is over; see IRateLimitCounterStore.RemoveEndedWindowsAsync. Strictly before:
        // a window that started at the cutoff is still open for the shortest window there is.
        RemoveEndedRateLimitCounters = $"""
            DELETE FROM {Schema}.rate_limit_counters
             WHERE window_start < @ended_before;
            """;

        // A PLAIN INSERT, not a DO NOTHING/UPDATE conflict clause: the caller
        // catches the violation with SqlDialect.IsUniqueViolation and reads
        // the existing record with SelectIdempotencyKey (DIFFERENT from
        // the two-branch upsert pattern -- here "already exists" is not
        // an error, it is a normal flow branch).
        InsertIdempotencyKey = $"""
            INSERT INTO {Schema}.idempotency_keys (tenant_id, "key", fingerprint, state, created_at)
            VALUES (@tenant_id, @key, @fingerprint, 0, @created_at);
            """;

        SelectIdempotencyKey = $"""
            SELECT state, fingerprint, status_code, content_type, body, run_id, headers, created_at
              FROM {Schema}.idempotency_keys
             WHERE tenant_id = @tenant_id AND "key" = @key;
            """;

        CompleteIdempotencyKey = $"""
            UPDATE {Schema}.idempotency_keys
               SET state = 2, status_code = @status_code, content_type = @content_type,
                   body = @body, run_id = @run_id, headers = @headers, completed_at = @completed_at
             WHERE tenant_id = @tenant_id AND "key" = @key AND (@reserved_at IS NULL OR (state = 0 AND created_at = @reserved_at));
            """;

        DeleteIdempotencyKey = $"""
            DELETE FROM {Schema}.idempotency_keys
             WHERE tenant_id = @tenant_id AND "key" = @key AND (@reserved_at IS NULL OR (state = 0 AND created_at = @reserved_at));
            """;

        TakeOverIdempotencyKey = $"""
            UPDATE {Schema}.idempotency_keys
               SET fingerprint = @fingerprint, created_at = @created_at
             WHERE tenant_id = @tenant_id AND "key" = @key AND state = 0 AND created_at <= @cutoff;
            """;

        // The SAME pattern as ClaimOrphanedRuns: candidate selection + closing
        // in a SINGLE statement, closed rows are read via RETURNING. There is
        // NO tenant filter -- this is a maintenance operation.
        ExpirePendingApprovals = $"""
            UPDATE {Schema}.pending_approvals
               SET status = @status_expired
             WHERE id IN (
                 SELECT id FROM {Schema}.pending_approvals
                 WHERE status = @status_pending AND expires_at < @older_than
                 ORDER BY expires_at ASC
                 LIMIT @max
             )
             RETURNING id, tenant_id, run_id, session_id, request_id, tool_name, arguments, status,
                       decided_by, decided_at, expires_at, created_at, presentation;
            """;

        // The workflow request inbox. The same close-and-read pattern as
        // ExpirePendingApprovals: the outer WHERE repeats status = open, so of two statements
        // that pick the same row the second waits on the row lock, re-reads it closed and
        // returns nothing. There is NO tenant filter -- this is a maintenance operation.
        SelectWorkflowRequests = BuildSelectWorkflowRequests("OFFSET @skip LIMIT @take;");

        SelectStrandedWorkflowRequests = BuildSelectStrandedWorkflowRequests("", "LIMIT @max;");

        ExpireWorkflowRequests = $"""
            UPDATE {Schema}.workflow_requests AS w
               SET status = @status_closed, closed_at = @now
             WHERE (w.run_id, w.request_id) IN (
                       SELECT run_id, request_id FROM {Schema}.workflow_requests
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
            INSERT INTO {Schema}.tenant_provider_bindings
                ({TenantProviderBindingColumns})
            VALUES
                (@tenant_id, @provider_name, @api_key_configuration_name, @endpoint, @updated_at)
            ON CONFLICT (tenant_id, provider_name) DO UPDATE
                SET api_key_configuration_name = EXCLUDED.api_key_configuration_name,
                    endpoint = EXCLUDED.endpoint,
                    updated_at = EXCLUDED.updated_at;
            """;

        UpsertTenantEgressPolicy = $"""
            INSERT INTO {Schema}.tenant_egress_policies
                (tenant_id, allowed_providers, updated_at)
            VALUES
                (@tenant_id, @allowed_providers, @updated_at)
            ON CONFLICT (tenant_id) DO UPDATE
                SET allowed_providers = EXCLUDED.allowed_providers,
                    updated_at = EXCLUDED.updated_at;
            """;

        UpsertTenantToolPolicy = $"""
            INSERT INTO {Schema}.tenant_tool_policies
                (tenant_id, allowed_tools, granted_permissions, updated_at)
            VALUES
                (@tenant_id, @allowed_tools, @granted_permissions, @updated_at)
            ON CONFLICT (tenant_id) DO UPDATE
                SET allowed_tools = EXCLUDED.allowed_tools,
                    granted_permissions = EXCLUDED.granted_permissions,
                    updated_at = EXCLUDED.updated_at;
            """;

    }
}
