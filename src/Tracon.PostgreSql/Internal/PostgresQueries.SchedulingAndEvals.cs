namespace Tracon;

// PostgresQueries initializers: SchedulingAndEvals.
internal sealed partial class PostgresQueries
{
    private void InitSchedulingAndEvalsQueries()
    {
        // --- Scheduling and job queue ---

        UpsertJobSchedule = $"""
            INSERT INTO {Schema}.job_schedules
                (id, tenant_id, name, handler_key, target_name, cron, time_zone, payload, enabled,
                 next_run_at, last_run_at, created_by, created_at, updated_at, lane, user_id)
            VALUES (@id, @tenant_id, @name, @handler_key, @target_name, @cron, @time_zone, @payload, @enabled,
                    @next_run_at, @last_run_at, @created_by, @created_at, @updated_at, @lane, @user_id)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET handler_key = EXCLUDED.handler_key,
                    target_name = EXCLUDED.target_name,
                    cron        = EXCLUDED.cron,
                    time_zone   = EXCLUDED.time_zone,
                    payload     = EXCLUDED.payload,
                    enabled     = EXCLUDED.enabled,
                    next_run_at = EXCLUDED.next_run_at,
                    last_run_at = EXCLUDED.last_run_at,
                    updated_at  = EXCLUDED.updated_at,
                    lane        = EXCLUDED.lane,
                    user_id     = EXCLUDED.user_id
            RETURNING {ScheduleColumns};
            """;

        // Not scoped by tenant: this query belongs to the worker, not to an
        // HTTP request.
        SelectDueJobSchedules = $"""
            SELECT {ScheduleColumns}
            FROM {Schema}.job_schedules
            WHERE enabled = TRUE AND cron IS NOT NULL AND next_run_at IS NOT NULL AND next_run_at <= @as_of;
            """;

        // --- Inbound triggers ---

        UpsertInboundTrigger = $"""
            INSERT INTO {Schema}.inbound_triggers
                (id, tenant_id, name, target_kind, target_name, signing_secret_configuration_name,
                 payload_mode, payload_path, enabled, created_at, updated_at)
            VALUES (@id, @tenant_id, @name, @target_kind, @target_name, @signing_secret_configuration_name,
                    @payload_mode, @payload_path, @enabled, @created_at, @updated_at)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET target_kind                       = EXCLUDED.target_kind,
                    target_name                        = EXCLUDED.target_name,
                    signing_secret_configuration_name  = EXCLUDED.signing_secret_configuration_name,
                    payload_mode                       = EXCLUDED.payload_mode,
                    payload_path                        = EXCLUDED.payload_path,
                    enabled                             = EXCLUDED.enabled,
                    updated_at                          = EXCLUDED.updated_at
            RETURNING {InboundTriggerColumns};
            """;

        // Ids are generated on the C# side (gen_random_uuid() is a dependency
        // that varies by server version); the two arrays are matched via
        // UNNEST using the ordinal position (1-based ord).
        InsertJobItems = $"""
            INSERT INTO {Schema}.job_items (id, job_id, seq, input, status)
            SELECT t.id, @job_id, (t.ord - 1)::int, t.input, 0
            FROM UNNEST(@ids, @inputs) WITH ORDINALITY AS t(id, input, ord);
            """;

        // FOR UPDATE SKIP LOCKED: even if multiple workers connect to the
        // same database, a job is claimed by only one worker. An expired
        // lease (status IN (1, 2) AND lease_until < the lease clock) can also be
        // reclaimed. The lease clock is the database server's: a node's own
        // clock never decides whether a lease is over.
        LeaseJob = $"""
            UPDATE {Schema}.jobs
               SET status = 1, lease_owner = @owner, lease_until = {LeaseInstant("lease_until")}, attempt = attempt + 1,
                   started_at = COALESCE(started_at, {LeaseNow})
             WHERE id = (
                   SELECT id FROM {Schema}.jobs
                    WHERE ((status = 0 AND scheduled_for <= {LeaseNow})
                       OR (status IN (1, 2) AND lease_until < {LeaseNow}))
                      AND (@lanes IS NULL OR lane = ANY(@lanes))
                    ORDER BY scheduled_for
                    FOR UPDATE SKIP LOCKED
                    LIMIT 1)
            RETURNING {JobColumns};
            """;

        // The same statement with per-tenant ceilings. @cap_keys, @cap_groups and @cap_maxes are three arrays of one length: a
        // row for each handler key, with the number of the ceiling it belongs to and that ceiling's size. A job whose key
        // is named is skipped while its tenant holds the ceiling's number of LIVE leases on the keys of ITS ceiling
        // (status IN (1, 2) AND lease_until >= the lease clock); an expired lease does not count, and a ceiling is
        // counted without regard to the others. The pairs (tenant, key) at a ceiling come from ONE uncorrelated subquery,
        // which the planner hashes and evaluates once per call: a tenant that has reached a ceiling is listed with
        // every key of that ceiling, so the check on a candidate is one probe. A per-row correlated count was measured
        // at 70x the cost with 3,000 ready jobs (37.8 ms against 0.54 ms) for the single ceiling this statement
        // replaces. The count is a plain read, not a lock: SKIP LOCKED protects the row being leased, not the tenant's
        // total, so workers that lease at the same moment can take a tenant past a ceiling by up to their own number.
        LeaseJobWithTenantCaps = $"""
            UPDATE {Schema}.jobs
               SET status = 1, lease_owner = @owner, lease_until = {LeaseInstant("lease_until")}, attempt = attempt + 1,
                   started_at = COALESCE(started_at, {LeaseNow})
             WHERE id = (
                   SELECT j.id FROM {Schema}.jobs AS j
                    WHERE ((j.status = 0 AND j.scheduled_for <= {LeaseNow})
                       OR (j.status IN (1, 2) AND j.lease_until < {LeaseNow}))
                      AND (@lanes IS NULL OR j.lane = ANY(@lanes))
                      AND NOT (j.handler_key = ANY(@cap_keys) AND (j.tenant_id, j.handler_key) IN (
                            SELECT counted.tenant_id, member.handler_key
                              FROM (SELECT held.tenant_id, own.grp, own.max_leased
                                      FROM {Schema}.jobs AS held
                                      JOIN UNNEST(@cap_keys, @cap_groups, @cap_maxes) AS own(handler_key, grp, max_leased)
                                        ON own.handler_key = held.handler_key
                                     WHERE held.status IN (1, 2)
                                       AND held.lease_until >= {LeaseNow}
                                     GROUP BY held.tenant_id, own.grp, own.max_leased
                                    HAVING COUNT(*) >= own.max_leased) AS counted
                              JOIN UNNEST(@cap_keys, @cap_groups) AS member(handler_key, grp)
                                ON member.grp = counted.grp))
                    ORDER BY j.scheduled_for
                    FOR UPDATE OF j SKIP LOCKED
                    LIMIT 1)
            RETURNING {JobColumns};
            """;

        SelectJobs = $"""
            SELECT {JobColumns}
            FROM {Schema}.jobs
            WHERE (@tenant_id   IS NULL OR tenant_id   = @tenant_id)
              AND (@handler_key IS NULL OR handler_key = @handler_key)
              AND (@status      IS NULL OR status      = @status)
              AND (@schedule_id IS NULL OR schedule_id = @schedule_id)
              AND (@lane        IS NULL OR lane         = @lane)
            ORDER BY created_at DESC, id DESC
            OFFSET @skip LIMIT @take;
            """;

        // Idempotent reporting: the `updated` CTE returns a row only if the
        // item is still Pending (0); if the lease expires and the same item
        // is reported twice, the second call does NOT increment the counters
        // AGAIN.
        ReportJobItem = $"""
            WITH updated AS (
                UPDATE {Schema}.job_items
                   SET status = @status, run_id = @run_id, error = @error
                 WHERE job_id = @job_id AND seq = @seq AND status = 0
                RETURNING status
            )
            UPDATE {Schema}.jobs
               SET done_items   = done_items   + (SELECT COUNT(*) FROM updated WHERE status = 1),
                   failed_items = failed_items + (SELECT COUNT(*) FROM updated WHERE status = 2)
             -- 🚨 Only a report that finished an item writes the job's row. `FOR UPDATE SKIP LOCKED` of the lease passes over
             -- a row another statement holds, so a report that added nothing and still held the row made a lease at that
             -- moment take the next job instead of the earliest one.
             WHERE id = @job_id AND EXISTS (SELECT 1 FROM updated WHERE status IN (1, 2));
            """;

    }
}
