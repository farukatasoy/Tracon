namespace Tracon;

// Query surface declarations: workflows, scheduling, evaluations, quotas, and governance.
internal abstract partial class SqlQueriesBase
{
    /// <summary>Gets the query that inserts a skill resource.</summary>
    public string InsertAgentSkillResource { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the skill resources.</summary>
    public string SelectAgentSkillResources { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes every script of a skill.</summary>
    public string DeleteAgentSkillScripts { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts a skill script.</summary>
    public string InsertAgentSkillScript { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the scripts of a skill.</summary>
    public string SelectAgentSkillScripts { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads every script execution grant of a tenant.</summary>
    public string SelectSkillScriptGrants { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the active grant for a specific script.</summary>
    public string SelectActiveSkillScriptGrant { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or renews a script execution grant.</summary>
    public string UpsertSkillScriptGrant { get; protected set; } = string.Empty;

    /// <summary>Gets the query that revokes a script execution grant.</summary>
    public string RevokeSkillScriptGrant { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a session.</summary>
    public string UpsertSession { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that inserts a new session ONLY when it is absent. It is a
    /// plain <c>INSERT</c>; a concurrent second call with the same (tenant_id, id)
    /// hits a unique violation and is caught with
    /// <see cref="SqlDialect.IsUniqueViolation"/> — the same pattern as
    /// <see cref="InsertIdempotencyKey"/>.
    /// the unconditional overwrite of <see cref="UpsertSession"/> made two
    /// concurrent first requests to the same NEW session produce a different
    /// conversation identifier each, and the messages of the loser stayed silently
    /// unreachable.
    /// </summary>
    public string InsertSession { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a session.</summary>
    public string SelectSession { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that replaces a session row only when its stored
    /// <c>version</c> still matches the caller's. The sibling of
    /// <see cref="InsertSession"/>: that one makes the FIRST write safe
    /// against a concurrent writer, this one makes every LATER write safe.
    /// <see cref="UpsertSession"/> is unconditional and does neither.
    /// </summary>
    public string UpdateSessionIfVersionMatches { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a session.</summary>
    public string DeleteSession { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the sessions with a filter.</summary>
    public string SelectSessions { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the read-only query that counts the sessions per stored schema
    /// generation, across every tenant.
    /// </summary>
    /// <remarks>
    /// An upgrade is not a per-tenant event, so this one deliberately carries
    /// NO tenant predicate — unlike <see cref="SelectSessions"/>, which always
    /// filters. It is a single aggregate and never reads the state payload.
    /// </remarks>
    public string CountSessionStateGenerations { get; protected set; } = string.Empty;

    /// <summary>Gets the read-only query that counts the workflow checkpoints per stored schema generation.</summary>
    /// <remarks>Same reasoning as <see cref="CountSessionStateGenerations"/>.</remarks>
    public string CountCheckpointStateGenerations { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the read-only query that reads at most <c>@per_generation</c>
    /// sessions of EACH stored generation, newest first.
    /// </summary>
    public string SampleSessionStates { get; protected set; } = string.Empty;

    /// <summary>Gets the read-only query that samples workflow checkpoints the same way.</summary>
    public string SampleCheckpointStates { get; protected set; } = string.Empty;

    /// <summary>Gets the query that opens a new run record.</summary>
    public string InsertRun { get; protected set; } = string.Empty;

    /// <summary>
    /// The write that moves a run out of the queue: the statement of <see cref="InsertRun"/> that leaves a row which exists and
    /// does not read Queued as it is, and returns no row then.
    /// </summary>
    public string PromoteQueuedRun { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that finishes a run. A row that is closed for good (<see cref="RunClosedForGood"/>) is left as it is,
    /// and the statement affects no row then.
    /// </summary>
    public string UpdateRunCompletion { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads the status of a run by its id and the expected tenant (<c>NULL</c>: any tenant): the answer
    /// to a close that affected no row, which tells a row that was closed already from a row that is not there.
    /// </summary>
    public string SelectRunStatus { get; protected set; } = string.Empty;

    /// <summary>Gets the query that updates the cost of a run (the maintenance path only).</summary>
    public string UpdateRunCost { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that writes the heartbeat mark of a running run. It
    /// affects <c>Running</c> and <c>Queued</c> rows only, and it returns the row's
    /// <c>tenant_id</c> and <c>cancel_requested_at</c>, in that order.
    /// </summary>
    public string TouchRunHeartbeat { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that records a cancellation request on a <c>Running</c>, <c>Queued</c>, <c>AwaitingInput</c> or
    /// <c>AwaitingApproval</c> row of the expected tenant, or on a <c>Canceled</c> row its job continues
    /// (<see cref="RunLeftToItsJob"/>). It keeps the first request time.
    /// </summary>
    public string RequestRunCancellation { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that closes the top N <c>Running</c> rows past the heartbeat
    /// threshold as <c>Failed</c> and returns the closed rows.
    /// </summary>
    public string ClaimOrphanedRuns { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that inserts the <c>RunFailed</c> event reporting the closure
    /// of an orphaned run; the sequence number is one more than the current maximum.
    /// </summary>
    public string InsertOrphanRunEvent { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a run.</summary>
    public string SelectRun { get; protected set; } = string.Empty;

    /// <summary>The marker inside <see cref="SelectRuns"/> where the status condition (<c>AND r.status IN (...)</c>) is written.</summary>
    /// <remarks>
    /// The marker is not valid SQL on purpose: a statement that reaches a server with the marker still in it fails
    /// loudly instead of running without the filter.
    /// </remarks>
    public const string RunStatusFilterMarker = "{{run_status_filter}}";

    /// <summary>The marker inside <see cref="SelectRuns"/> where the label conditions (one <c>AND (...)</c> per filter) are written.</summary>
    public const string RunLabelFiltersMarker = "{{run_label_filters}}";

    /// <summary>The marker inside <see cref="SelectLatestRunsByLabel"/> where the condition on the label key and values is written.</summary>
    public const string LatestRunLabelFilterMarker = "{{latest_run_label_filter}}";

    /// <summary>The marker inside <see cref="SelectLatestRunsByLabel"/> where the status condition on the newest run is written.</summary>
    public const string LatestRunStatusFilterMarker = "{{latest_run_status_filter}}";

    /// <summary>
    /// Gets the query that reads the runs with a filter. The text carries <see cref="RunStatusFilterMarker"/> and
    /// <see cref="RunLabelFiltersMarker"/>; the store replaces them before it sends the statement.
    /// </summary>
    public string SelectRuns { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads the newest run of every value of one label key. The text carries
    /// <see cref="LatestRunLabelFilterMarker"/> and <see cref="LatestRunStatusFilterMarker"/>; the store replaces them
    /// before it sends the statement.
    /// </summary>
    public string SelectLatestRunsByLabel { get; protected set; } = string.Empty;

    /// <summary>Gets the query that returns the run summary and the per-agent breakdown as two result sets.</summary>
    public string SelectRunStatistics { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query for the per-bucket run, error, token and cost time series. Empty
    /// buckets are returned as well.
    /// </summary>
    public string SelectRunTimeSeries { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts a run event.</summary>
    public string InsertRunEvent { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that inserts a group of events of one run in a single statement: <c>@run_id</c>,
    /// <c>@tenant_id</c> (<see langword="null"/> for no check) and <c>@events</c>, a JSON array of objects with the keys
    /// <c>seq</c>, <c>type</c>, <c>text</c>, <c>tool_name</c>, <c>tool_call_id</c>, <c>payload</c>, <c>custom_type</c> and
    /// <c>created_at</c> (an ISO 8601 instant in UTC).
    /// </summary>
    /// <remarks>
    /// One statement text for every group size: the group travels as a single parameter, so the number of events meets no
    /// parameter limit and the plan is the same whatever the size. A single statement is also all or nothing, and carries
    /// the same tenant guard as <see cref="InsertRunEvent"/>: a run of another tenant writes no row at all.
    /// </remarks>
    public string InsertRunEvents { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the run events by sequence number.</summary>
    public string SelectRunEvents { get; protected set; } = string.Empty;

    /// <summary>The marker inside <see cref="SelectEventsOfRuns"/> where the run identifiers (<c>@run_0, @run_1, …</c>) are written.</summary>
    public const string EventRunIdsMarker = "{{event_run_ids}}";

    /// <summary>The marker inside <see cref="SelectEventsOfRuns"/> where the type and custom type conditions are written.</summary>
    public const string EventTypeFiltersMarker = "{{event_type_filters}}";

    /// <summary>
    /// Gets the query that reads the events of several runs, in the ambient tenant. The text carries
    /// <see cref="EventRunIdsMarker"/> and <see cref="EventTypeFiltersMarker"/>; the store replaces them before it sends it.
    /// </summary>
    public string SelectEventsOfRuns { get; protected set; } = string.Empty;

    /// <summary>Gets the query that returns the highest sequence number a run has written.</summary>
    public string SelectLastRunEventSequence { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a conversation.</summary>
    public string UpsertConversation { get; protected set; } = string.Empty;

    /// <summary>Gets the query that returns the next sequence number in a conversation.</summary>
    public string SelectNextConversationSequence { get; protected set; } = string.Empty;

    /// <summary>Gets the query that adds a message to a conversation.</summary>
    public string InsertConversationItem { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the messages of a conversation in order.</summary>
    public string SelectConversationItems { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that measures the branch point: the last sequence number to
    /// copy and the item count. When there is no item at all the sequence
    /// number is <c>-1</c>.
    /// </summary>
    public string SelectConversationBranchPoint { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that opens a new branch conversation by copying the metadata of
    /// the source conversation. When the source is absent or belongs to
    /// another tenant, no row is written.
    /// </summary>
    public string InsertBranchConversation { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads the items to copy while branching, in order.
    /// </summary>
    public string SelectConversationItemsForBranch { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that writes the input messages of a run. A second
    /// write for the same run is <strong>ignored</strong>.
    /// </summary>
    public string InsertRunInput { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the stored input of a run.</summary>
    public string SelectRunInput { get; protected set; } = string.Empty;

    /// <summary>Placeholder replaced per call with the parameterized run identifier list for <see cref="ClaimRunInjections"/>.</summary>
    public const string RunInjectionIdsMarker = "{{run_ids}}";

    /// <summary>Gets the query that atomically enqueues a pending run injection if below the pending cap.</summary>
    public string InsertRunInjection { get; protected set; } = string.Empty;

    /// <summary>Gets the query template that atomically claims pending injections for a set of runs.</summary>
    public string ClaimRunInjections { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists every injection of a run in acceptance order.</summary>
    public string SelectRunInjections { get; protected set; } = string.Empty;

    /// <summary>The columns of a provider file row, in the order <c>SqlProviderFileStore</c> reads them.</summary>
    protected const string ProviderFileColumns =
        "id, tenant_id, attachment_id, provider, credential_scope, credential_revision, endpoint, " +
        "provider_file_id, state, created_at, expires_at, retired_at, delete_attempts";

    /// <summary>
    /// Gets the query that reads the current row of a key, with whether its upload lease holds and whether its copy
    /// expires before <c>usable_until</c>.
    /// </summary>
    public string SelectCurrentProviderFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that retires a current row.</summary>
    public string RetireProviderFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that retires a row whose copy the provider refused, and marks it refused.</summary>
    public string RefuseProviderFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that writes a claimed upload and returns the row.</summary>
    public string InsertProviderFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that records the copy an upload produced.</summary>
    public string CompleteProviderFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that removes a row that records no copy.</summary>
    public string DeleteEmptyProviderFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that removes a row.</summary>
    public string DeleteProviderFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that claims the rows whose copy may need deleting, across tenants.</summary>
    public string ClaimOrphanedProviderFiles { get; protected set; } = string.Empty;

    /// <summary>Gets the query that counts a failed delete and returns the row's state.</summary>
    public string RecordProviderFileDeleteFailure { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the eval suites of a tenant.</summary>
    public string SelectEvalSuites { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single eval suite.</summary>
    public string SelectEvalSuite { get; protected set; } = string.Empty;

    /// <summary>Gets the query that creates or updates an eval suite.</summary>
    public string UpsertEvalSuite { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes an eval suite (the cases and runs are deleted by cascade).</summary>
    public string DeleteEvalSuite { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the cases of a suite by sequence number.</summary>
    public string SelectEvalCases { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes every case of a suite (before the replacements are written).</summary>
    public string DeleteEvalCases { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts an eval case.</summary>
    public string InsertEvalCase { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that inserts a SINGLE eval case into a suite, computing
    /// <c>seq</c> atomically (promotion from production).
    /// </summary>
    public string InsertEvalCaseWithComputedSeq { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the case promoted from a given source run in a suite.</summary>
    public string SelectEvalCaseBySourceRun { get; protected set; } = string.Empty;

    /// <summary>Gets the query that opens a new eval run record.</summary>
    public string InsertEvalRun { get; protected set; } = string.Empty;

    /// <summary>Gets the query that moves the run into the running state and writes the measured version and model.</summary>
    public string MarkEvalRunRunning { get; protected set; } = string.Empty;

    /// <summary>Gets the query that finishes the run and writes the summary counters.</summary>
    public string CompleteEvalRun { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads an eval run.</summary>
    public string SelectEvalRun { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the eval run produced by a job record.</summary>
    public string SelectEvalRunByJobId { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the eval runs with a filter.</summary>
    public string SelectEvalRuns { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts an eval case result.</summary>
    public string InsertEvalCaseResult { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the case results of a run.</summary>
    public string SelectEvalCaseResults { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a quota rule (on a scope conflict).</summary>
    public string UpsertQuota { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the quota rules of a tenant.</summary>
    public string SelectQuotas { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single quota rule.</summary>
    public string SelectQuota { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a quota rule.</summary>
    public string DeleteQuota { get; protected set; } = string.Empty;

    /// <summary>Gets the query that increments the quota consumption atomically.</summary>
    public string AddQuotaUsage { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the quota consumption counters.</summary>
    public string SelectQuotaUsage { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads the quota consumption counters of up to two
    /// named periods, each for its given first day.
    /// </summary>
    /// <remarks>
    /// Every parameter is non-null: a store passes the same pair twice when it
    /// names one period. A nullable <c>date</c> parameter would need its type
    /// set explicitly per driver, which this shape avoids.
    /// </remarks>
    public string SelectQuotaUsageForPeriods { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that atomically claims a quota threshold notification —
    /// appends the threshold key to <c>notified_thresholds</c> only if it is
    /// not already present, and only if the usage row exists. The affected
    /// row count (0 or 1) reports whether this call won the claim.
    /// </summary>
    public string TryClaimQuotaThresholdNotification { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a webhook subscription.</summary>
    public string UpsertWebhookSubscription { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the webhook subscriptions of a tenant.</summary>
    public string SelectWebhookSubscriptions { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single webhook subscription by name.</summary>
    public string SelectWebhookSubscription { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the enabled subscriptions of a specific event.</summary>
    public string SelectWebhookSubscriptionsForEvent { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a webhook subscription.</summary>
    public string DeleteWebhookSubscription { get; protected set; } = string.Empty;

    /// <summary>Gets the query that updates the failure counter of a subscription and disables it at the threshold.</summary>
    public string UpdateWebhookSubscriptionOutcome { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts a webhook delivery record.</summary>
    public string InsertWebhookDelivery { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single delivery record.</summary>
    public string SelectWebhookDelivery { get; protected set; } = string.Empty;

    /// <summary>Gets the query that writes the outcome of a delivery attempt.</summary>
    public string UpdateWebhookDeliveryResult { get; protected set; } = string.Empty;

    /// <summary>Gets the query that makes a failed or dropped delivery of a tenant pending again.</summary>
    public string ReopenWebhookDelivery { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the delivery history with a filter.</summary>
    public string SelectWebhookDeliveries { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts a new API key.</summary>
    public string InsertApiKey { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the API keys of a tenant.</summary>
    public string SelectApiKeys { get; protected set; } = string.Empty;

    /// <summary>Gets the query that looks an API key up by its hash. There is NO tenant filter.</summary>
    public string SelectApiKeyByHash { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads one API key of a tenant by its identifier.</summary>
    public string SelectApiKeyById { get; protected set; } = string.Empty;

    /// <summary>Gets the query that revokes an API key within the tenant boundary.</summary>
    public string RevokeApiKey { get; protected set; } = string.Empty;

    /// <summary>Gets the query that updates the last-used stamp of an API key.</summary>
    public string TouchApiKeyLastUsed { get; protected set; } = string.Empty;

    /// <summary>Gets the query that determines whether the system holds a valid key carrying the given scope.</summary>
    public string HasApiKeyWithScope { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a retention policy (on a scope conflict).</summary>
    public string UpsertRetentionPolicy { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the retention policies of a tenant.</summary>
    public string SelectRetentionPolicies { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the policy of a single target inside the tenant.</summary>
    public string SelectRetentionPolicy { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a retention policy.</summary>
    public string DeleteRetentionPolicy { get; protected set; } = string.Empty;

    /// <summary>Gets the query that opens a new cleanup run.</summary>
    public string InsertRetentionRun { get; protected set; } = string.Empty;

    /// <summary>Gets the query that increments the counters of a running cleanup run atomically.</summary>
    public string UpdateRetentionRunProgress { get; protected set; } = string.Empty;

    /// <summary>Gets the query that finishes a cleanup run.</summary>
    public string CompleteRetentionRun { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the cleanup run history with a filter.</summary>
    public string SelectRetentionRuns { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates the summary record of a voice connection.</summary>
    public string UpsertVoiceSession { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the voice records from newest to oldest.</summary>
    public string SelectVoiceSessions { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that inserts a run/message score or updates it (when the author
    /// and target are the same).
    /// </summary>
    public string UpsertRunScore { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists every score of a run.</summary>
    public string SelectRunScores { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a score.</summary>
    public string DeleteRunScore { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the multi-statement query that aggregates scores by name, author,
    /// source, and agent. Five result sets, in order: the by-name
    /// breakdown, that breakdown's category counts (only <c>Categorical</c>
    /// rows), the by-author breakdown, the by-source breakdown, and the
    /// by-agent breakdown (joined against <c>runs</c>). Every breakdown but
    /// the categories one is capped at <c>@max_rows</c>; category counts are
    /// fetched unbounded and capped in code, once per name, because the cap
    /// there is PER GROUP, not over the whole result set.
    /// </summary>
    public string SelectRunScoreSummary { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that aggregates scores by time bucket and
    /// (name, kind) -- feeds <see cref="RunScoreSummary.Series"/>. Unlike
    /// <c>SelectRunTimeSeries</c>, buckets with no matching score are NOT
    /// produced — this is a sparse series. Run only when
    /// <see cref="RunScoreQuery.Bucket"/> is given, so no cost is paid when it
    /// is not.
    /// </summary>
    public string SelectRunScoreSeries { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that acquires the singleton lease (it inserts when the row is
    /// absent, and updates when the owner or the expiry allows it).
    /// </summary>
    public string AcquireSingletonLease { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that adds one to a rate-limit partition's window counter and returns
    /// <c>window_start, permit_count</c> after the add. It inserts the row when the partition is new,
    /// restarts the count when the caller's window is later than the stored one, and never moves the
    /// stored window back.
    /// </summary>
    public string IncrementRateLimitCounter { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that deletes the rate-limit counters whose window started before <c>@ended_before</c>. A counter
    /// whose window is over restarts at one on its next call anyway, so removing it changes no limit; the table has no
    /// index on <c>window_start</c> and the statement scans it, which runs about once per longest window.
    /// </summary>
    public string RemoveEndedRateLimitCounters { get; protected set; } = string.Empty;

    /// <summary>Gets the query that extends a held singleton lease.</summary>
    public string RenewSingletonLease { get; protected set; } = string.Empty;

    /// <summary>Gets the query that releases the singleton lease.</summary>
    public string ReleaseSingletonLease { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that tries to insert an idempotency key as <c>Reserved</c>.
    /// When the key already exists it throws a violation that is caught with
    /// <see cref="SqlDialect.IsUniqueViolation"/>; the caller then reads the existing
    /// record with <see cref="SelectIdempotencyKey"/>.
    /// </summary>
    public string InsertIdempotencyKey { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads an idempotency key by tenant and key.</summary>
    public string SelectIdempotencyKey { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that turns a reserved idempotency key into <c>Completed</c> and writes the response. With
    /// <c>@reserved_at</c> given it changes the row only while it is still that reservation (<c>Reserved</c>, created at
    /// that time); with it <c>NULL</c> it changes the row whoever holds it.
    /// </summary>
    public string CompleteIdempotencyKey { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that deletes an idempotency key (releasing it after a failed request). <c>@reserved_at</c> fences it
    /// the same way as <see cref="CompleteIdempotencyKey"/>.
    /// </summary>
    public string DeleteIdempotencyKey { get; protected set; } = string.Empty;

    /// <summary>
    /// Takes over a reservation nobody finished: sets the fingerprint and the time of the taker on a row that is still
    /// <c>Reserved</c> and not newer than <c>@cutoff</c>. One statement, so of several requests that race for one expired
    /// reservation exactly one changes the row (the row count says which); the others find a row newer than their cutoff.
    /// </summary>
    public string TakeOverIdempotencyKey { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts a new pending approval request.</summary>
    public string InsertPendingApproval { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the pending requests of the caller tenant from oldest to newest.</summary>
    public string SelectPendingApprovals { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single pending approval request, restricted to the tenant.</summary>
    public string SelectPendingApproval { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the approval requests of one run in any status, restricted to the tenant.</summary>
    public string SelectApprovalsByRun { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that writes a decision on a pending request. The <c>WHERE</c>
    /// targets only the row that is still <c>Pending</c>; a second decision affects 0
    /// rows.
    /// </summary>
    public string DecidePendingApproval { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that closes the pending requests of one run without a decision, restricted to the tenant. The
    /// <c>WHERE</c> targets only the rows that are still <c>Pending</c>: of this and a decision, exactly one changes a row.
    /// </summary>
    public string ClosePendingApprovalsByRun { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that closes the expired requests that are still <c>Pending</c>
    /// as <c>Expired</c> and returns the closed rows (THE SAME pattern as
    /// <c>ClaimOrphanedRuns</c>). It carries NO tenant filter — it is a maintenance
    /// operation.
    /// </summary>
    public string ExpirePendingApprovals { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts the record of one answer to a workflow request.</summary>
    /// <remarks>
    /// A record that claims a request fails with a violation that
    /// <see cref="SqlDialect.IsUniqueViolation"/> recognizes when an active record already
    /// holds the claim (the partial unique index of <c>workflow_responses</c>).
    /// </remarks>
    public string InsertWorkflowResponse { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the active record holding a claim, restricted to the tenant.</summary>
    public string SelectWorkflowResponseClaim { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that abandons an active record. The <c>WHERE</c> targets only a record that
    /// is not abandoned yet, so of two concurrent abandons one affects 0 rows.
    /// </summary>
    public string AbandonWorkflowResponse { get; protected set; } = string.Empty;

    /// <summary>Gets the query that marks an accepted record delivered.</summary>
    public string MarkWorkflowResponseDelivered { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists a source run's answer records, oldest first.</summary>
    public string SelectWorkflowResponsesBySource { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads one answer record by its run id, restricted to the tenant.</summary>
    public string SelectWorkflowResponse { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts one row of the workflow request inbox.</summary>
    /// <remarks>
    /// A row whose <c>(run_id, request_id)</c> is stored fails with a violation that
    /// <see cref="SqlDialect.IsUniqueViolation"/> recognizes; the store treats it as written.
    /// </remarks>
    public string InsertWorkflowRequest { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists a tenant's open inbox rows, one per logical request, oldest first.</summary>
    public string SelectWorkflowRequests { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists every inbox row of one run, restricted to the tenant.</summary>
    public string SelectWorkflowRequestsByRun { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that marks every open row of a logical request answered. The <c>WHERE</c>
    /// targets only open rows, so an expired (closed) row is not touched.
    /// </summary>
    public string MarkWorkflowRequestsAnswered { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that takes back the answered mark of the open rows of a logical request whose latest answer is
    /// one given run, restricted to the tenant.
    /// </summary>
    public string MarkWorkflowRequestsUnanswered { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that closes every open row of one run, answered or not, restricted to the tenant. The <c>WHERE</c>
    /// targets only open rows, so a closed row is not touched and a second call changes nothing.
    /// </summary>
    public string CloseWorkflowRequestsByRun { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that closes the open rows whose time limit has passed and returns the closed
    /// rows (the same pattern as <see cref="ExpirePendingApprovals"/>). It carries NO tenant
    /// filter - it is a maintenance operation.
    /// </summary>
    public string ExpireWorkflowRequests { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that lists the closed inbox rows of runs that still wait on input and have no
    /// open row left (the run a process stopped before closing). It carries NO tenant filter - it
    /// is a maintenance operation, like <see cref="ExpireWorkflowRequests"/>.
    /// </summary>
    public string SelectStrandedWorkflowRequests { get; protected set; } = string.Empty;

    /// <summary>Gets the query that creates or replaces a tenant's provider binding (BYOK).</summary>
    public string UpsertTenantProviderBinding { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single tenant provider binding.</summary>
    public string SelectTenantProviderBinding { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists every provider binding of a tenant.</summary>
    public string SelectTenantProviderBindings { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a tenant provider binding.</summary>
    public string DeleteTenantProviderBinding { get; protected set; } = string.Empty;

    /// <summary>Gets the query that creates or replaces a tenant's egress policy.</summary>
    public string UpsertTenantEgressPolicy { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a tenant's egress policy.</summary>
    public string SelectTenantEgressPolicy { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a tenant's egress policy.</summary>
    public string DeleteTenantEgressPolicy { get; protected set; } = string.Empty;

    /// <summary>Gets the query that creates or replaces a tenant's tool policy.</summary>
    public string UpsertTenantToolPolicy { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a tenant's tool policy.</summary>
    public string SelectTenantToolPolicy { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a tenant's tool policy.</summary>
    public string DeleteTenantToolPolicy { get; protected set; } = string.Empty;

    /// <summary>Replaces the schema placeholder in the embedded migration text with the real name.</summary>
    /// <param name="sql">The raw migration text.</param>
    /// <returns>Runnable SQL.</returns>
    public string ApplySchema(string sql)
        => sql.Replace(SchemaPlaceholder, Schema, StringComparison.Ordinal);

    /// <summary>The marker that stands in for the schema name in the embedded SQL files.</summary>
    public const string SchemaPlaceholder = "{schema}";

}
