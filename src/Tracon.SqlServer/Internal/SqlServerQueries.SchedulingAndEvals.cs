namespace Tracon;

// SqlServerQueries initializers: SchedulingAndEvals.
internal sealed partial class SqlServerQueries
{
    /// <summary>
    /// The number of ready jobs a lease lists before it locks one: the jobs a worker can lose to leases that run at the same
    /// instant and still take the next one.
    /// </summary>
    private const int LeaseCandidateCount = 32;

    /// <summary>
    /// Gets the end of both lease statements: it tries the rows listed in <c>@candidates</c> in their order, one key seek
    /// each, and leases the first that is still ready and that no other statement holds.
    /// </summary>
    /// <remarks>
    /// The joins are forced to nested loops in the written order, so the update lock is taken by a seek on each listed row
    /// in turn and never by a scan of the table. The readiness test is repeated under the lock: another worker may have
    /// leased the row since it was listed.
    /// </remarks>
    private string LeaseFirstCandidate => $"""
        WITH next_job AS (
            SELECT TOP (1) j.*
            FROM @candidates AS c
            JOIN {Schema}.jobs AS j WITH (UPDLOCK, READPAST, ROWLOCK) ON j.id = c.id
            WHERE (j.status = 0 AND j.scheduled_for <= {LeaseNow})
               OR (j.status IN (1, 2) AND j.lease_until < {LeaseNow})
            ORDER BY c.position
        )
        UPDATE next_job
           SET status      = 1,
               lease_owner = @owner,
               lease_until = {LeaseInstant("lease_until")},
               attempt     = attempt + 1,
               started_at  = COALESCE(started_at, {LeaseNow})
         OUTPUT {InsertedJobColumns}
        OPTION (FORCE ORDER, LOOP JOIN);
        """;

    private void InitSchedulingAndEvalsQueries()
    {
        // --- Scheduling and job queue ---

        UpsertJobSchedule = $"""
            UPDATE {Schema}.job_schedules WITH (UPDLOCK, SERIALIZABLE)
               SET handler_key = @handler_key,
                   target_name = @target_name,
                   cron        = @cron,
                   time_zone   = @time_zone,
                   payload     = @payload,
                   enabled     = @enabled,
                   next_run_at = @next_run_at,
                   last_run_at = @last_run_at,
                   updated_at  = @updated_at,
                   lane        = @lane,
                   user_id     = @user_id
             OUTPUT {QualifiedColumns(ScheduleColumns, "inserted")}
             WHERE {TenantPredicate("tenant_id")} AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.job_schedules ({ScheduleColumns})
            OUTPUT {QualifiedColumns(ScheduleColumns, "inserted")}
            VALUES (@id, @tenant_id, @name, @handler_key, @target_name, @cron, @time_zone, @payload, @enabled,
                    @next_run_at, @last_run_at, @created_by, @created_at, @updated_at, @lane, @user_id);
            """;

        // Not scoped by tenant: this query belongs to the worker, not to an
        // HTTP request.
        SelectDueJobSchedules = $"""
            SELECT {ScheduleColumns}
            FROM {Schema}.job_schedules
            WHERE enabled = 1 AND cron IS NOT NULL AND next_run_at IS NOT NULL AND next_run_at <= @as_of;
            """;

        // --- Inbound triggers ---

        UpsertInboundTrigger = $"""
            UPDATE {Schema}.inbound_triggers WITH (UPDLOCK, SERIALIZABLE)
               SET target_kind                        = @target_kind,
                   target_name                         = @target_name,
                   signing_secret_configuration_name   = @signing_secret_configuration_name,
                   payload_mode                        = @payload_mode,
                   payload_path                         = @payload_path,
                   enabled                              = @enabled,
                   updated_at                           = @updated_at
             OUTPUT {QualifiedColumns(InboundTriggerColumns, "inserted")}
             WHERE {TenantPredicate("tenant_id")} AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.inbound_triggers ({InboundTriggerColumns})
            OUTPUT {QualifiedColumns(InboundTriggerColumns, "inserted")}
            VALUES (@id, @tenant_id, @name, @target_kind, @target_name, @signing_secret_configuration_name,
                    @payload_mode, @payload_path, @enabled, @created_at, @updated_at);
            """;

        // 🚨 SQL Server has no array parameter: instead of `UNNEST(@ids,
        // @inputs) WITH ORDINALITY`, the two JSON arrays are opened with
        // OPENJSON and matched on `[key]` (0-based index).
        InsertJobItems = $"""
            INSERT INTO {Schema}.job_items (id, job_id, seq, input, status)
            SELECT CAST(ids.value AS uniqueidentifier), @job_id, CAST(ids.[key] AS int), inputs.value, 0
            FROM OPENJSON(@ids) AS ids
            JOIN OPENJSON(@inputs) AS inputs ON inputs.[key] = ids.[key];
            """;

        // 🚨 The `FOR UPDATE SKIP LOCKED` counterpart is the `WITH (UPDLOCK,
        // READPAST, ROWLOCK)` hints: UPDLOCK locks the selected row for
        // writing, READPAST SKIPS a row another worker already locked, ROWLOCK
        // keeps the lock at row granularity.
        //
        // 🚨 UPDLOCK holds its lock on EVERY row the read touches until the
        // statement ends, not only on the row it takes: a row of another lane,
        // a row of a tenant at its ceiling, every ready row the sort reads
        // before it picks one. PostgreSQL locks only the row the LIMIT returns.
        // A concurrent lease that passed over those rows with READPAST found no
        // job although one was ready for it. So the statement reads in two
        // steps: the oldest ready rows are listed WITHOUT an update lock (READPAST
        // still passes over a row another statement is writing), then they are
        // tried in that order one key seek at a time, and only the row the
        // update takes keeps a lock. A row is tried again under the lock: another
        // worker may have leased it between the two reads. The list is longer
        // than one so that a worker that loses its first row to a concurrent
        // lease takes the next one instead of finding none; it ends empty only
        // when every listed row was taken in that instant, and the worker asks
        // again at its next poll. The update goes through a CTE; `UPDATE TOP (n)`
        // does not accept ORDER BY and could not guarantee picking the oldest job.
        LeaseJob = $"""
            DECLARE @candidates TABLE (position int IDENTITY(1, 1) PRIMARY KEY, id uniqueidentifier NOT NULL);

            INSERT INTO @candidates (id)
            SELECT TOP ({LeaseCandidateCount}) id
            FROM {Schema}.jobs WITH (READPAST, ROWLOCK)
            WHERE ((status = 0 AND scheduled_for <= {LeaseNow})
               OR (status IN (1, 2) AND lease_until < {LeaseNow}))
              AND (@lanes IS NULL OR EXISTS (SELECT 1 FROM OPENJSON(@lanes) WHERE value = lane))
            ORDER BY scheduled_for;

            {LeaseFirstCandidate}
            """;

        // The same statement with per-tenant ceilings; the rule is the PostgreSQL text's. @cap_rows is one JSON array, a row
        // of {"k": handler key, "g": ceiling number, "m": ceiling size} for each handler key: it is opened ONCE into a table
        // variable, and the (tenant, key) pairs at a ceiling are collected into a second one FIRST, then probed by key.
        //
        // 🚨 Measured on SQL Server 2022 with 100,000 ready jobs, for the single ceiling this statement replaces: the same
        // set written as an uncorrelated `tenant_id IN (SELECT ... GROUP BY ... HAVING)` was NOT evaluated once. The
        // optimizer ran it per candidate row (100,011 scans of `jobs`, 76.9 million reads, 177 s) where PostgreSQL hashes it.
        // The table variable costs one pass over the live leases and a key seek per candidate (152 ms against 79 ms for the
        // uncapped statement, which already sorts every ready job).
        //
        // The count reads the table under the default isolation, so it waits for a lease another worker is
        // writing at that instant instead of skipping it (READPAST would undercount); only the row being
        // leased keeps a lock, as in LeaseJob above. A ceiling stays soft for the reason given there.
        LeaseJobWithTenantCaps = $"""
            DECLARE @caps TABLE (handler_key nvarchar(200) NOT NULL, grp int NOT NULL, max_leased int NOT NULL);

            INSERT INTO @caps (handler_key, grp, max_leased)
            SELECT handler_key, grp, max_leased
              FROM OPENJSON(@cap_rows)
                   WITH (handler_key nvarchar(200) '$.k', grp int '$.g', max_leased int '$.m');

            DECLARE @at_cap TABLE (tenant_id nvarchar(200) COLLATE Latin1_General_BIN2 NOT NULL, handler_key nvarchar(200) NOT NULL, PRIMARY KEY (tenant_id, handler_key));

            INSERT INTO @at_cap (tenant_id, handler_key)
            SELECT counted.tenant_id, member.handler_key
              FROM (SELECT LOWER(held.tenant_id COLLATE Latin1_General_BIN2) AS tenant_id, own.grp, own.max_leased
                      FROM {Schema}.jobs AS held
                      JOIN @caps AS own ON own.handler_key = held.handler_key
                     WHERE held.status IN (1, 2)
                       AND held.lease_until >= {LeaseNow}
                     GROUP BY LOWER(held.tenant_id COLLATE Latin1_General_BIN2), own.grp, own.max_leased
                    HAVING COUNT(*) >= own.max_leased) AS counted
              JOIN @caps AS member ON member.grp = counted.grp;

            DECLARE @candidates TABLE (position int IDENTITY(1, 1) PRIMARY KEY, id uniqueidentifier NOT NULL);

            INSERT INTO @candidates (id)
            SELECT TOP ({LeaseCandidateCount}) j.id
            FROM {Schema}.jobs AS j WITH (READPAST, ROWLOCK)
            WHERE ((j.status = 0 AND j.scheduled_for <= {LeaseNow})
               OR (j.status IN (1, 2) AND j.lease_until < {LeaseNow}))
              AND (@lanes IS NULL OR EXISTS (SELECT 1 FROM OPENJSON(@lanes) WHERE value = j.lane))
              AND NOT EXISTS (SELECT 1 FROM @at_cap AS capped
                               WHERE capped.tenant_id = LOWER(j.tenant_id COLLATE Latin1_General_BIN2) AND capped.handler_key = j.handler_key)
            ORDER BY j.scheduled_for;

            {LeaseFirstCandidate}
            """;

        SelectJobs = $"""
            SELECT {JobColumns}
            FROM {Schema}.jobs
            WHERE (@tenant_id   IS NULL OR {TenantPredicate("tenant_id")})
              AND (@handler_key IS NULL OR handler_key = @handler_key)
              AND (@lane        IS NULL OR lane         = @lane)
              AND (@status      IS NULL OR status      = @status)
              AND (@schedule_id IS NULL OR schedule_id = @schedule_id)
              {TakeGuard}
            ORDER BY created_at DESC, id DESC
            {Paging}
            """;

        // 🚨 T-SQL has no data-modifying CTE; PostgreSQL's
        // `WITH updated AS (UPDATE ... RETURNING)` structure is built by
        // writing to a table variable with OUTPUT. It is idempotent: the
        // item is updated only if it is still Pending (0), so if the same
        // item is reported twice the counters do NOT increment AGAIN.
        ReportJobItem = $"""
            DECLARE @updated TABLE (status smallint);

            UPDATE {Schema}.job_items
               SET status = @status, run_id = @run_id, error = @error
             OUTPUT inserted.status INTO @updated
             WHERE job_id = @job_id AND seq = @seq AND status = 0;

            -- Only a report that finished an item writes the job's row: a lease with READPAST passes over a row another
            -- statement holds (see the PostgreSQL text). A predicate on the UPDATE is not enough here, because the
            -- statement reads the row (and waits for its lock) before it evaluates it; the IF decides before the statement.
            IF EXISTS (SELECT 1 FROM @updated WHERE status IN (1, 2))
            UPDATE {Schema}.jobs
               SET done_items   = done_items   + (SELECT COUNT(*) FROM @updated WHERE status = 1),
                   failed_items = failed_items + (SELECT COUNT(*) FROM @updated WHERE status = 2)
             WHERE id = @job_id;
            """;

        // --- Degerlendirme (eval) ---

        UpsertEvalSuite = $"""
            UPDATE {Schema}.eval_suites WITH (UPDLOCK, SERIALIZABLE)
               SET description = @description,
                   agent_name  = @agent_name,
                   checks      = @checks,
                   updated_at  = @now
             OUTPUT inserted.id, inserted.tenant_id, inserted.name, inserted.description,
                    inserted.agent_name, inserted.checks, inserted.created_at, inserted.updated_at
             WHERE {TenantPredicate("tenant_id")} AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.eval_suites ({SuiteColumns})
            OUTPUT inserted.id, inserted.tenant_id, inserted.name, inserted.description,
                   inserted.agent_name, inserted.checks, inserted.created_at, inserted.updated_at
            VALUES (@id, @tenant_id, @name, @description, @agent_name, @checks, @now, @now);
            """;

        // Same rationale as PostgreSQL's InsertEvalCaseWithComputedSeq
        // MERGE is not used.
        InsertEvalCaseWithComputedSeq = $"""
            INSERT INTO {Schema}.eval_cases
                (id, suite_id, seq, query, expected_output, expected_tool_calls, context,
                 source_run_id, source_kind, promoted_at, parameters, follow_up_turns)
            OUTPUT inserted.id, inserted.suite_id, inserted.seq, inserted.query,
                   inserted.expected_output, inserted.expected_tools, inserted.context,
                   inserted.source_run_id, inserted.source_kind, inserted.promoted_at, inserted.parameters,
                   inserted.expected_tool_calls, inserted.follow_up_turns
            VALUES
                (@id, @suite_id,
                 ISNULL((SELECT MAX(seq) FROM {Schema}.eval_cases WHERE suite_id = @suite_id), -1) + 1,
                 @query, @expected_output, @expected_tool_calls, @context,
                 @source_run_id, @source_kind, @promoted_at, @parameters, @follow_up_turns);
            """;

        InsertEvalRun = $"""
            INSERT INTO {Schema}.eval_runs
                (id, tenant_id, suite_id, job_id, status, total, passed, failed, started_at)
            OUTPUT inserted.id, inserted.tenant_id, inserted.suite_id, inserted.job_id,
                   inserted.agent_version, inserted.model_id, inserted.status, inserted.total,
                   inserted.passed, inserted.failed, inserted.input_tokens, inserted.output_tokens,
                   inserted.started_at, inserted.completed_at
            VALUES (@id, @tenant_id, @suite_id, @job_id, 0, @total, 0, 0, @started_at);
            """;

        SelectEvalRuns = $"""
            SELECT {EvalRunColumns}
            FROM {Schema}.eval_runs
            WHERE (@tenant_id IS NULL OR {TenantPredicate("tenant_id")})
              AND (@suite_id  IS NULL OR suite_id  = @suite_id)
              {TakeGuard}
            ORDER BY started_at DESC, id DESC
            {Paging}
            """;

        // --- Kota ---

        const string quotaOutput = """
            inserted.id, inserted.tenant_id, inserted.agent_name, inserted.period, inserted.max_runs,
            inserted.max_tokens, inserted.max_cost, inserted.enabled, inserted.created_at,
            inserted.updated_at
            """;

        UpsertQuota = $"""
            UPDATE {Schema}.quotas WITH (UPDLOCK, SERIALIZABLE)
               SET max_runs   = @max_runs,
                   max_tokens = @max_tokens,
                   max_cost   = @max_cost,
                   enabled    = @enabled,
                   updated_at = @updated_at
             OUTPUT {quotaOutput}
             WHERE {TenantPredicate("tenant_id")}
               AND EXISTS (SELECT agent_name INTERSECT SELECT @agent_name)
               AND period = @period;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.quotas ({QuotaColumns})
            OUTPUT {quotaOutput}
            VALUES (@id, @tenant_id, @agent_name, @period, @max_runs, @max_tokens, @max_cost, @enabled,
                    @created_at, @updated_at);
            """;

        SelectQuotas = $"""
            SELECT {QuotaColumns}
            FROM {Schema}.quotas
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY ISNULL(agent_name, N''), period;
            """;

        // Consumption is incremented ATOMICALLY. UPDATE ... SET x = x + @y is
        // a single statement; no increment is lost across concurrent runs.
        AddQuotaUsage = $"""
            UPDATE {Schema}.quota_usage WITH (UPDLOCK, SERIALIZABLE)
               SET runs       = runs   + @runs,
                   tokens     = tokens + @tokens,
                   cost       = cost   + @cost,
                   updated_at = @updated_at
             WHERE {TenantPredicate("tenant_id")} AND agent_name = @agent_name
               AND period = @period AND period_start = @period_start;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.quota_usage
                (tenant_id, agent_name, period, period_start, runs, tokens, cost, updated_at)
            VALUES
                (@tenant_id, @agent_name, @period, @period_start, @runs, @tokens, @cost, @updated_at);
            """;

        // For the ',key1,key2,' delimiter rationale see PostgreSQL's
        // TryClaimQuotaThresholdNotification. UPDLOCK/SERIALIZABLE matches the
        // AddQuotaUsage pattern above -- two workers racing the same threshold
        // must not both read "not present" before either writes.
        TryClaimQuotaThresholdNotification = $"""
            UPDATE {Schema}.quota_usage WITH (UPDLOCK, SERIALIZABLE)
               SET notified_thresholds = COALESCE(notified_thresholds, ',') + @key + ','
             WHERE {TenantPredicate("tenant_id")} AND agent_name = @agent_name
               AND period = @period AND period_start = @period_start
               AND (notified_thresholds IS NULL OR notified_thresholds NOT LIKE '%,' + @key + ',%');
            """;

        // --- Webhook ---

        const string webhookSubscriptionOutput = """
            inserted.id, inserted.tenant_id, inserted.name, inserted.url, inserted.events,
            inserted.secret_configuration_key, inserted.headers, inserted.enabled,
            inserted.consecutive_failures, inserted.created_at, inserted.updated_at,
            inserted.header_configuration_keys
            """;

        UpsertWebhookSubscription = $"""
            UPDATE {Schema}.webhook_subscriptions WITH (UPDLOCK, SERIALIZABLE)
               SET url                      = @url,
                   events                   = @events,
                   secret_configuration_key = @secret_configuration_key,
                   headers                   = @headers,
                   enabled                   = @enabled,
                   consecutive_failures      = @consecutive_failures,
                   updated_at                = @updated_at,
                   header_configuration_keys = @header_configuration_keys
             OUTPUT {webhookSubscriptionOutput}
             WHERE {TenantPredicate("tenant_id")} AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.webhook_subscriptions ({WebhookSubscriptionColumns})
            OUTPUT {webhookSubscriptionOutput}
            VALUES (@id, @tenant_id, @name, @url, @events, @secret_configuration_key, @headers, @enabled,
                    @consecutive_failures, @created_at, @updated_at, @header_configuration_keys);
            """;

        // 🚨 `events` is a JSON array; the counterpart of PostgreSQL's
        // `@event_type = ANY(events)` is an EXACT match over OPENJSON. A
        // LIKE-based search would wrongly match a 'run.completed.v2'
        // subscription while searching for 'run.completed'.
        // An event name is matched by its characters: the collation of the database folds letter case, and an event name
        // is a fixed identifier, so the comparison names a binary collation (explicit, so it wins over the column's).
        SelectWebhookSubscriptionsForEvent = $"""
            SELECT {WebhookSubscriptionColumns}
            FROM {Schema}.webhook_subscriptions
            WHERE {TenantPredicate("tenant_id")}
              AND enabled = 1
              AND EXISTS (SELECT 1 FROM OPENJSON(events) WHERE value = @event_type COLLATE Latin1_General_BIN2)
            ORDER BY name;
            """;

        // The consecutive-failure counter and the auto-disable happen in a
        // SINGLE statement. The returned row answers "did this call switch the
        // subscription off": OUTPUT sees the row before (deleted) and after
        // (inserted) the update under the row lock the update holds, so a
        // failure of a subscription that was already off answers false and, of
        // several concurrent failures at the threshold, exactly one answers true.
        // A failure of the delivery the counter counted last is that failure written again: the row is not
        // updated and OUTPUT answers no row. IS DISTINCT FROM is SQL Server 2022; @delivery_id is never NULL,
        // so the NULL-safe difference is spelled out.
        UpdateWebhookSubscriptionOutcome = $"""
            UPDATE {Schema}.webhook_subscriptions
               SET consecutive_failures = CASE WHEN @succeeded = 1 THEN 0 ELSE consecutive_failures + 1 END,
                   enabled = CASE
                       WHEN @succeeded = 1 THEN enabled
                       WHEN @threshold > 0 AND consecutive_failures + 1 >= @threshold THEN 0
                       ELSE enabled
                   END,
                   last_failure_delivery_id = CASE WHEN @succeeded = 1 THEN last_failure_delivery_id ELSE @delivery_id END,
                   updated_at = @updated_at
             OUTPUT CASE WHEN deleted.enabled = 1 AND inserted.enabled = 0
                         THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
             WHERE id = @id
               AND (@succeeded = 1 OR last_failure_delivery_id IS NULL OR last_failure_delivery_id <> @delivery_id);
            """;

        SelectWebhookDeliveries = $"""
            SELECT {WebhookDeliveryColumns}
            FROM {Schema}.webhook_deliveries
            WHERE {TenantPredicate("tenant_id")}
              AND (@subscription_id IS NULL OR subscription_id = @subscription_id)
              AND (@status          IS NULL OR status          = @status)
              {TakeGuard}
            ORDER BY created_at DESC, id DESC
            {Paging}
            """;

    }
}
