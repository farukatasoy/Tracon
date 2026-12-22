namespace Tracon;

// SqliteQueries initializers: SchedulingAndEvals.
internal sealed partial class SqliteQueries
{
    private void InitSchedulingAndEvalsQueries()
    {
        // --- Scheduling and job queue ---

        UpsertJobSchedule = $"""
            INSERT INTO {Schema}job_schedules ({ScheduleColumns})
            VALUES (@id, @tenant_id, @name, @handler_key, @target_name, @cron, @time_zone, @payload, @enabled,
                    @next_run_at, @last_run_at, @created_by, @created_at, @updated_at, @lane, @user_id)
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
                    lane        = excluded.lane,
                    user_id     = excluded.user_id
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
                 source_run_id, source_kind, promoted_at, parameters, follow_up_turns)
            VALUES
                (@id, @suite_id,
                 COALESCE((SELECT MAX(seq) FROM {Schema}eval_cases WHERE suite_id = @suite_id), -1) + 1,
                 @query, @expected_output, @expected_tool_calls, @context,
                 @source_run_id, @source_kind, @promoted_at, @parameters, @follow_up_turns)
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
        // A failure of the delivery the counter counted last is that failure written again: neither statement
        // finds the row (IS NOT is NULL-safe), and no row answers.
        UpdateWebhookSubscriptionOutcome = $"""
            UPDATE {Schema}webhook_subscriptions
               SET consecutive_failures = CASE WHEN @succeeded = 1 THEN 0 ELSE consecutive_failures + 1 END,
                   last_failure_delivery_id = CASE WHEN @succeeded = 1 THEN last_failure_delivery_id ELSE @delivery_id END,
                   updated_at = @updated_at
             WHERE id = @id AND enabled = 0
               AND (@succeeded = 1 OR last_failure_delivery_id IS NOT @delivery_id);

            UPDATE {Schema}webhook_subscriptions
               SET consecutive_failures = CASE WHEN @succeeded = 1 THEN 0 ELSE consecutive_failures + 1 END,
                   enabled = CASE
                       WHEN @succeeded = 1 THEN enabled
                       WHEN @threshold > 0 AND consecutive_failures + 1 >= @threshold THEN 0
                       ELSE enabled
                   END,
                   last_failure_delivery_id = CASE WHEN @succeeded = 1 THEN last_failure_delivery_id ELSE @delivery_id END,
                   updated_at = @updated_at
             WHERE id = @id AND enabled = 1
               AND (@succeeded = 1 OR last_failure_delivery_id IS NOT @delivery_id)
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

    }
}
