namespace Tracon;

// Shared query initializers: workflows, scheduling, evaluations, and governance.
internal abstract partial class SqlQueriesBase
{
    private void BuildSharedOperationsQueries()
    {
        DeleteWorkflowCheckpoints = $"""
            DELETE FROM {Table("workflow_checkpoints")}
            WHERE {TenantPredicate("tenant_id")} AND session_id = @session_id;
            """;

        InsertAuditEntry = $"""
            INSERT INTO {Table("audit_log")} (id, tenant_id, actor, action, entity, before, after, created_at, prev_hash, hash, key_id)
            VALUES (@id, @tenant_id, @actor, @action, @entity, @before, @after, @created_at, @prev_hash, @hash, @key_id);
            """;

        SelectJobSchedule = $"""
            SELECT {ScheduleColumns}
            FROM {Table("job_schedules")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        SelectJobSchedules = $"""
            SELECT {ScheduleColumns}
            FROM {Table("job_schedules")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY name;
            """;

        DeleteJobSchedule = $"DELETE FROM {Table("job_schedules")} WHERE {TenantPredicate("tenant_id")} AND name = @name;";

        // CAS (compare-and-swap): advances only if the expected `next_run_at`
        // is still current. If another app instance already advanced the same
        // schedule concurrently, the match fails and the affected row count
        // is zero.
        TryClaimJobScheduleNextRun = $"""
            UPDATE {Table("job_schedules")}
               SET next_run_at = @new_next_run_at, last_run_at = @ran_at
             WHERE id = @id AND next_run_at = @expected_next_run_at;
            """;

        SelectInboundTrigger = $"""
            SELECT {InboundTriggerColumns}
            FROM {Table("inbound_triggers")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        SelectInboundTriggers = $"""
            SELECT {InboundTriggerColumns}
            FROM {Table("inbound_triggers")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY name;
            """;

        DeleteInboundTrigger = $"DELETE FROM {Table("inbound_triggers")} WHERE {TenantPredicate("tenant_id")} AND name = @name;";

        InsertJob = $"""
            INSERT INTO {Table("jobs")}
                (id, tenant_id, schedule_id, handler_key, target_name, status, payload, total_items,
                 done_items, failed_items, attempt, scheduled_for, created_at, max_attempts, lane, max_duration_ms)
            VALUES (@id, @tenant_id, @schedule_id, @handler_key, @target_name, 0, @payload, @total_items,
                    0, 0, 0, @scheduled_for, @created_at, @max_attempts, @lane, @max_duration_ms);
            """;

        // 🚨 The four writes a lease holder makes carry the lease as a WHERE clause:
        // the owner AND the attempt, on a job that is still open. The check and the
        // write are one statement, so there is no gap between "I still hold it" and
        // "I changed it". The owner alone is not enough: a worker that leases a job
        // again keeps its owner, and its earlier attempt must not touch the new one.
        // Zero rows updated means the lease is not this caller's any more.
        RenewJobLease = $"""
            UPDATE {Table("jobs")} SET lease_until = {LeaseInstant("lease_until")}
             WHERE id = @id AND lease_owner = @owner AND attempt = @attempt AND status IN (1, 2);
            """;

        MarkJobRunning = $"""
            UPDATE {Table("jobs")} SET status = 2
             WHERE id = @id AND lease_owner = @owner AND attempt = @attempt AND status = 1;
            """;

        // Only an open job the caller still holds is finalized or released. A
        // cancelled job has no owner (cancelling clears the lease) and a terminal
        // job is never changed, so a cancelled job whose handler threw on its way out
        // is not overwritten: Failed on its last attempt, Pending — and run again — on
        // an earlier one.
        CompleteJob = $"""
            UPDATE {Table("jobs")}
               SET status = @status, completed_at = @completed_at, error_message = @error_message,
                   lease_owner = NULL, lease_until = NULL
             WHERE id = @id AND lease_owner = @owner AND attempt = @attempt AND status IN (1, 2);
            """;

        // If the delay is NULL, scheduled_for is left untouched (the old
        // behavior: the job can be re-leased immediately). If it is given,
        // backoff is applied, measured from the lease clock; this makes
        // writing a second queue for webhook delivery unnecessary.
        ReleaseJobForRetry = $"""
            UPDATE {Table("jobs")}
               SET status = 0, lease_owner = NULL, lease_until = NULL, error_message = @error_message,
                   scheduled_for = COALESCE({LeaseInstant("retry_at")}, scheduled_for)
             WHERE id = @id AND lease_owner = @owner AND attempt = @attempt AND status IN (1, 2);
            """;

        // A host that stops while a handler has not begun its work gives the attempt back: the lease counted it
        // (LeaseJob adds one), and the next lease counts the same attempt again. scheduled_for and error_message stay
        // as they are, so the job keeps its place in the queue and its last error. CASE and not a function: it is the
        // one spelling the three dialects share. The lease is checked in the same statement, as in the three above.
        ReleaseJobInterrupted = $"""
            UPDATE {Table("jobs")}
               SET status = 0, lease_owner = NULL, lease_until = NULL,
                   attempt = CASE WHEN attempt > 0 THEN attempt - 1 ELSE 0 END
             WHERE id = @id AND lease_owner = @owner AND attempt = @attempt AND status IN (1, 2);
            """;

        CancelJob = $"""
            UPDATE {Table("jobs")}
               SET status = 5, completed_at = @completed_at, lease_owner = NULL, lease_until = NULL
             WHERE id = @id AND {TenantPredicate("tenant_id")} AND status IN (0, 1, 2);
            """;

        SelectJob = $"""
            SELECT {JobColumns}
            FROM {Table("jobs")}
            WHERE id = @id AND {TenantPredicate("tenant_id")};
            """;

        SelectJobItems = $"""
            SELECT id, job_id, seq, input, run_id, status, error
            FROM {Table("job_items")}
            WHERE job_id = @job_id
            ORDER BY seq;
            """;

        // Counts ONLY the open statuses (Pending, Leased, Running). That set is
        // exactly the partial condition of `jobs_claim_idx (lane, status,
        // scheduled_for) WHERE status IN (0, 1, 2)`, so this needs no index of
        // its own. COUNT(*) is CAST to bigint because SQL Server's COUNT
        // returns int, and the reader takes every dialect through GetInt64.
        SelectJobQueueDepth = $"""
            SELECT lane, status, CAST(COUNT(*) AS bigint)
            FROM {Table("jobs")}
            WHERE status IN (0, 1, 2)
            GROUP BY lane, status;
            """;

        SelectEvalSuites = $"""
            SELECT {SuiteColumns}
            FROM {Table("eval_suites")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY name;
            """;

        SelectEvalSuite = $"""
            SELECT {SuiteColumns}
            FROM {Table("eval_suites")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        DeleteEvalSuite = $"DELETE FROM {Table("eval_suites")} WHERE {TenantPredicate("tenant_id")} AND name = @name;";

        SelectEvalCases = $"""
            SELECT {EvalCaseColumns}
            FROM {Table("eval_cases")}
            WHERE suite_id = @suite_id
            ORDER BY seq;
            """;

        DeleteEvalCases = $"DELETE FROM {Table("eval_cases")} WHERE suite_id = @suite_id;";

        // source_run_id/source_kind/promoted_at are written here as well as in
        // InsertEvalCaseWithComputedSeq: a replace rewrites every row, so
        // leaving them out silently stripped a promoted case of its origin —
        // and with it the eval_cases_source_run_uq guard that stops the same
        // run being promoted twice.
        InsertEvalCase = $"""
            INSERT INTO {Table("eval_cases")}
                (id, suite_id, seq, query, expected_output, expected_tool_calls, context,
                 source_run_id, source_kind, promoted_at, parameters, follow_up_turns)
            VALUES
                (@id, @suite_id, @seq, @query, @expected_output, @expected_tool_calls, @context,
                 @source_run_id, @source_kind, @promoted_at, @parameters, @follow_up_turns);
            """;

        SelectEvalCaseBySourceRun = $"""
            SELECT {EvalCaseColumns}
            FROM {Table("eval_cases")}
            WHERE suite_id = @suite_id AND source_run_id = @source_run_id;
            """;

        // An eval run row that is Completed, Failed or Cancelled is final: both writes below touch only an open row
        // (EvalRunStatus Pending = 0, Running = 1). The values are written into the text, not bound. A new open
        // status changes this condition and the in-memory store's together.
        MarkEvalRunRunning = $"""
            UPDATE {Table("eval_runs")}
               SET status = 1, agent_version = @agent_version, model_id = @model_id
             WHERE id = @id AND {EvalRunOpen};
            """;

        CompleteEvalRun = $"""
            UPDATE {Table("eval_runs")}
               SET status = @status, completed_at = @completed_at, total = @total,
                   passed = @passed, failed = @failed, input_tokens = @input_tokens,
                   output_tokens = @output_tokens
             WHERE id = @id AND {EvalRunOpen};
            """;

        SelectEvalRun = $"""
            SELECT {EvalRunColumns}
            FROM {Table("eval_runs")}
            WHERE id = @id AND {TenantPredicate("tenant_id")};
            """;

        SelectEvalRunByJobId = $"""
            SELECT {EvalRunColumns}
            FROM {Table("eval_runs")}
            WHERE {TenantPredicate("tenant_id")} AND job_id = @job_id;
            """;

        InsertEvalCaseResult = $"""
            INSERT INTO {Table("eval_case_results")}
                (id, eval_run_id, case_id, run_id, passed, output, scores, failure_reason, turn_results)
            VALUES
                (@id, @eval_run_id, @case_id, @run_id, @passed, @output, @scores, @failure_reason, @turn_results);
            """;

        SelectEvalCaseResults = $"""
            SELECT ecr.id, ecr.eval_run_id, ecr.case_id, ecr.run_id, ecr.passed, ecr.output,
                   ecr.scores, ecr.failure_reason, ecr.turn_results
            FROM {Table("eval_case_results")} ecr
            JOIN {Table("eval_runs")} er ON er.id = ecr.eval_run_id
            WHERE {TenantPredicate("er.tenant_id")} AND ecr.eval_run_id = @eval_run_id
            ORDER BY ecr.id;
            """;

        SelectQuota = $"""
            SELECT {QuotaColumns}
            FROM {Table("quotas")}
            WHERE id = @id AND {TenantPredicate("tenant_id")};
            """;

        DeleteQuota = $"""
            DELETE FROM {Table("quotas")} WHERE id = @id AND {TenantPredicate("tenant_id")};
            """;

        SelectQuotaUsage = $"""
            SELECT tenant_id, agent_name, period, period_start, runs, tokens, cost, updated_at
            FROM {Table("quota_usage")}
            WHERE {TenantPredicate("tenant_id")}
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@period     IS NULL OR period     = @period)
            ORDER BY agent_name, period, period_start DESC;
            """;

        SelectQuotaUsageForPeriods = $"""
            SELECT tenant_id, agent_name, period, period_start, runs, tokens, cost, updated_at
            FROM {Table("quota_usage")}
            WHERE {TenantPredicate("tenant_id")}
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND ((period = @first_period  AND period_start = @first_start)
                OR (period = @second_period AND period_start = @second_start))
            ORDER BY agent_name, period, period_start DESC;
            """;

        SelectWebhookSubscriptions = $"""
            SELECT {WebhookSubscriptionColumns}
            FROM {Table("webhook_subscriptions")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY name;
            """;

        SelectWebhookSubscription = $"""
            SELECT {WebhookSubscriptionColumns}
            FROM {Table("webhook_subscriptions")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        DeleteWebhookSubscription = $"""
            DELETE FROM {Table("webhook_subscriptions")} WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        InsertWebhookDelivery = $"""
            INSERT INTO {Table("webhook_deliveries")}
                ({WebhookDeliveryColumns})
            VALUES
                (@id, @subscription_id, @tenant_id, @event_type, @payload, @status, @attempt,
                 @response_code, @error, @created_at, @delivered_at);
            """;

        SelectWebhookDelivery = $"""
            SELECT {WebhookDeliveryColumns}
            FROM {Table("webhook_deliveries")}
            WHERE id = @id;
            """;

        UpdateWebhookDeliveryResult = $"""
            UPDATE {Table("webhook_deliveries")}
               SET status        = @status,
                   attempt       = @attempt,
                   response_code = @response_code,
                   error         = @error,
                   delivered_at  = CASE WHEN @status = 1 THEN @recorded_at ELSE delivered_at END
             WHERE id = @id;
            """;

        // 0 = Pending, 2 = Failed, 3 = Dropped. The status test is part of the write, so a delivery is reopened once.
        ReopenWebhookDelivery = $"""
            UPDATE {Table("webhook_deliveries")}
               SET status = 0
             WHERE id = @id AND {TenantPredicate("tenant_id")} AND status IN (2, 3);
            """;

        SelectApiKeys = $"""
            SELECT {ApiKeyColumns}
            FROM {Table("api_keys")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY created_at;
            """;

        // The tenant filter is DELIBERATELY absent: the tenant
        // is the output of this query, not its input.
        SelectApiKeyByHash = $"""
            SELECT {ApiKeyColumns}
            FROM {Table("api_keys")}
            WHERE key_hash = @key_hash;
            """;

        SelectApiKeyById = $"""
            SELECT {ApiKeyColumns}
            FROM {Table("api_keys")}
            WHERE {TenantPredicate("tenant_id")} AND id = @id;
            """;

        RevokeApiKey = $"""
            UPDATE {Table("api_keys")}
               SET revoked_at = @revoked_at
             WHERE {TenantPredicate("tenant_id")} AND id = @id AND revoked_at IS NULL;
            """;

        TouchApiKeyLastUsed = $"""
            UPDATE {Table("api_keys")}
               SET last_used_at = @last_used_at
             WHERE id = @id;
            """;

        SelectRetentionPolicies = $"""
            SELECT {RetentionPolicyColumns}
            FROM {Table("retention_policies")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY target;
            """;

        SelectRetentionPolicy = $"""
            SELECT {RetentionPolicyColumns}
            FROM {Table("retention_policies")}
            WHERE {TenantPredicate("tenant_id")}
              AND target    = @target;
            """;

        DeleteRetentionPolicy = $"""
            DELETE FROM {Table("retention_policies")}
             WHERE {TenantPredicate("tenant_id")}
               AND target    = @target;
            """;

        InsertRetentionRun = $"""
            INSERT INTO {Table("retention_runs")}
                ({RetentionRunColumns})
            VALUES
                (@id, @tenant_id, @target, 0, 0, @started_at, NULL, NULL);
            """;

        UpdateRetentionRunProgress = $"""
            UPDATE {Table("retention_runs")}
               SET deleted_rows  = deleted_rows + @deleted_delta,
                   archived_rows = archived_rows + @archived_delta
             WHERE id = @id;
            """;

        CompleteRetentionRun = $"""
            UPDATE {Table("retention_runs")}
               SET completed_at = @completed_at,
                   error        = @error
             WHERE id = @id;
            """;

        SelectRunScores = $"""
            SELECT {RunScoreColumns}
            FROM {Table("run_scores")}
            WHERE {TenantPredicate("tenant_id")} AND run_id = @run_id;
            """;

        DeleteRunScore = $"""
            DELETE FROM {Table("run_scores")} WHERE id = @id AND {TenantPredicate("tenant_id")};
            """;

        RenewSingletonLease = $"""
            UPDATE {Table("singleton_leases")}
               SET expires_at = {LeaseInstant("lease_until")}, updated_at = {LeaseNow}
             WHERE name = @name AND owner_id = @owner_id;
            """;

        ReleaseSingletonLease = $"""
            DELETE FROM {Table("singleton_leases")} WHERE name = @name AND owner_id = @owner_id;
            """;

        // 🚨 New columns are ALWAYS appended at the end:
        // presentation reads by fixed ordinal 12, after the original twelve columns.
        InsertPendingApproval = $"""
            INSERT INTO {Table("pending_approvals")}
                (id, tenant_id, run_id, session_id, request_id, tool_name, arguments, status,
                 decided_by, decided_at, expires_at, created_at, presentation)
            VALUES
                (@id, @tenant_id, @run_id, @session_id, @request_id, @tool_name, @arguments, @status,
                 @decided_by, @decided_at, @expires_at, @created_at, @presentation);
            """;

        SelectPendingApprovals = $"""
            SELECT id, tenant_id, run_id, session_id, request_id, tool_name, arguments, status,
                   decided_by, decided_at, expires_at, created_at, presentation
              FROM {Table("pending_approvals")}
             WHERE {TenantPredicate("tenant_id")} AND status = @status
             ORDER BY created_at ASC;
            """;

        SelectPendingApproval = $"""
            SELECT id, tenant_id, run_id, session_id, request_id, tool_name, arguments, status,
                   decided_by, decided_at, expires_at, created_at, presentation
              FROM {Table("pending_approvals")}
             WHERE id = @id AND {TenantPredicate("tenant_id")};
            """;

        SelectApprovalsByRun = $"""
            SELECT id, tenant_id, run_id, session_id, request_id, tool_name, arguments, status,
                   decided_by, decided_at, expires_at, created_at, presentation
              FROM {Table("pending_approvals")}
             WHERE {TenantPredicate("tenant_id")} AND run_id = @run_id
             ORDER BY created_at ASC, id ASC;
            """;

        // Standard SQL on all three providers: the claim is the partial unique
        // index's job, so the insert is a plain INSERT and the race is decided by the index.
        InsertWorkflowResponse = $"""
            INSERT INTO {Table("workflow_responses")}
                ({WorkflowResponseColumns})
            VALUES
                (@response_run_id, @tenant_id, @source_run_id, @session_id, @request_id, @claim_scope,
                 @answer_hash, @status, @responded_by, @responded_at);
            """;

        SelectWorkflowResponseClaim = $"""
            SELECT {WorkflowResponseColumns}
              FROM {Table("workflow_responses")}
             WHERE {TenantPredicate("tenant_id")} AND claim_scope = @claim_scope AND request_id = @request_id
               AND status <> @status_abandoned;
            """;

        AbandonWorkflowResponse = $"""
            UPDATE {Table("workflow_responses")}
               SET status = @status_abandoned
             WHERE response_run_id = @response_run_id AND {TenantPredicate("tenant_id")} AND status <> @status_abandoned;
            """;

        MarkWorkflowResponseDelivered = $"""
            UPDATE {Table("workflow_responses")}
               SET status = @status_delivered
             WHERE response_run_id = @response_run_id AND {TenantPredicate("tenant_id")} AND status = @status_accepted;
            """;

        SelectWorkflowResponsesBySource = $"""
            SELECT {WorkflowResponseColumns}
              FROM {Table("workflow_responses")}
             WHERE {TenantPredicate("tenant_id")} AND source_run_id = @source_run_id
             ORDER BY responded_at ASC, response_run_id ASC;
            """;

        SelectWorkflowResponse = $"""
            SELECT {WorkflowResponseColumns}
              FROM {Table("workflow_responses")}
             WHERE response_run_id = @response_run_id AND {TenantPredicate("tenant_id")};
            """;

        // Standard SQL on all three providers; the list and the expiry are written
        // per provider (paging, RETURNING / OUTPUT).
        InsertWorkflowRequest = $"""
            INSERT INTO {Table("workflow_requests")}
                ({WorkflowRequestColumns})
            VALUES
                (@run_id, @request_id, @tenant_id, @session_id, @workflow_name, @port_id, @event_seq, @requested_at,
                 @expires_at, @status, @answered_at, @last_response_run_id, @closed_at);
            """;

        SelectWorkflowRequestsByRun = $"""
            SELECT {WorkflowRequestColumns}
              FROM {Table("workflow_requests")}
             WHERE {TenantPredicate("tenant_id")} AND run_id = @run_id
             ORDER BY event_seq ASC, request_id ASC;
            """;

        MarkWorkflowRequestsAnswered = $"""
            UPDATE {Table("workflow_requests")}
               SET answered_at = COALESCE(answered_at, @answered_at),
                   last_response_run_id = @last_response_run_id
             WHERE {TenantPredicate("tenant_id")} AND session_id = @session_id AND request_id = @request_id
               AND status = @status_open;
            """;

        // Only the rows that still name the released answer: a later answer's mark stays.
        MarkWorkflowRequestsUnanswered = $"""
            UPDATE {Table("workflow_requests")}
               SET answered_at = NULL,
                   last_response_run_id = NULL
             WHERE {TenantPredicate("tenant_id")} AND session_id = @session_id AND request_id = @request_id
               AND last_response_run_id = @last_response_run_id AND status = @status_open;
            """;

        CloseWorkflowRequestsByRun = $"""
            UPDATE {Table("workflow_requests")}
               SET status = @status_closed, closed_at = @closed_at
             WHERE {TenantPredicate("tenant_id")} AND run_id = @run_id AND status = @status_open;
            """;

        // The same guard as DecidePendingApproval: a request somebody decided first affects 0 rows here.
        ClosePendingApprovalsByRun = $"""
            UPDATE {Table("pending_approvals")}
               SET status = @status_expired
             WHERE run_id = @run_id AND {TenantPredicate("tenant_id")} AND status = @status_pending;
            """;

        // WHERE status = @status_pending: a second decision affects 0 rows,
        // DecideAsync interprets that as false.
        DecidePendingApproval = $"""
            UPDATE {Table("pending_approvals")}
               SET status = @status, decided_by = @decided_by, decided_at = @decided_at
             WHERE id = @id AND {TenantPredicate("tenant_id")} AND status = @status_pending;
            """;

        SelectTenantProviderBinding = $"""
            SELECT {TenantProviderBindingColumns}
            FROM {Table("tenant_provider_bindings")}
            WHERE {TenantPredicate("tenant_id")} AND provider_name = @provider_name;
            """;

        SelectTenantProviderBindings = $"""
            SELECT {TenantProviderBindingColumns}
            FROM {Table("tenant_provider_bindings")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY provider_name;
            """;

        DeleteTenantProviderBinding = $"""
            DELETE FROM {Table("tenant_provider_bindings")}
            WHERE {TenantPredicate("tenant_id")} AND provider_name = @provider_name;
            """;

        SelectTenantEgressPolicy = $"""
            SELECT tenant_id, allowed_providers, updated_at
            FROM {Table("tenant_egress_policies")}
            WHERE {TenantPredicate("tenant_id")};
            """;

        DeleteTenantEgressPolicy = $"""
            DELETE FROM {Table("tenant_egress_policies")}
            WHERE {TenantPredicate("tenant_id")};
            """;

        SelectTenantToolPolicy = $"""
            SELECT tenant_id, allowed_tools, granted_permissions, updated_at
            FROM {Table("tenant_tool_policies")}
            WHERE {TenantPredicate("tenant_id")};
            """;

        DeleteTenantToolPolicy = $"""
            DELETE FROM {Table("tenant_tool_policies")}
            WHERE {TenantPredicate("tenant_id")};
            """;
    }
}
