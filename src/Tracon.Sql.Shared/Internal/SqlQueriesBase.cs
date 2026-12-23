using System.Globalization;

namespace Tracon;

/// <summary>
/// The provider-independent surface of the SQL texts built for a schema name.
/// </summary>
/// <remarks>
/// <para>
/// This class declares only <em>which</em> queries exist; the provider subclasses
/// write the texts (<c>PostgresQueries</c>, <c>SqlServerQueries</c>). The shared
/// store code therefore depends on a single surface and the dialect difference
/// stays enclosed inside the SQL text.
/// </para>
/// <para>
/// <strong>When a new query is added here, its counterpart must be written in
/// every subclass.</strong> If it is not, the field stays <c>string.Empty</c> and
/// the error appears at run time only. Whoever adds a query must verify that the
/// contract test runs on every provider.
/// </para>
/// <para>
/// The schema name is an identifier and cannot be sent as a parameter; it is placed
/// into the SQL text directly. The name is used only after
/// <see cref="SqlIdentifier.RequireSchemaName"/> validates it strictly.
/// </para>
/// <para>
/// Every query text is built once in the constructor and kept in a field; nothing
/// is concatenated again on each call.
/// </para>
/// </remarks>
internal abstract partial class SqlQueriesBase
{
    /// <summary>Creates a new query set for the given schema/prefix and builds the shared queries.</summary>
    /// <param name="schemaName">The schema name (SQL Server, PostgreSQL) or table prefix (SQLite) to validate.</param>
    /// <exception cref="TraconException">The name is not a valid identifier.</exception>
    /// <remarks>
    /// <see cref="Schema"/> is assigned before the shared queries are built, since
    /// building them calls the (possibly overridden) <see cref="Table"/>, which
    /// reads <see cref="Schema"/>. A derived constructor must not assign
    /// <see cref="Schema"/> again; it is set here once. Building them also calls the
    /// (possibly overridden) <see cref="TenantPredicate"/>, whose override must read
    /// nothing but its argument.
    /// </remarks>
    protected SqlQueriesBase(string schemaName)
    {
        Schema = SqlIdentifier.RequireSchemaName(schemaName);
        BuildSharedQueries();
    }

    /// <summary>
    /// The condition under which a run's row is a <c>Canceled</c> row its job continues: the worker that ran it stopped or
    /// lost the lease (<c>error_type</c> is <c>interrupted</c>) and nobody asked for the stop (no <c>cancel_requested_at</c>).
    /// The values are constants written into the text, not parameters: every start and close reads the condition, and a
    /// parameter each would be an allocation on that path.
    /// </summary>
    /// <param name="table">The table name the columns are qualified with, with its separator (<c>"runs."</c>); empty for none.</param>
    /// <returns>The condition, in parentheses.</returns>
    /// <remarks>The in-memory store applies the same rule (<c>ClosedRunRow</c>); the two are changed together.</remarks>
    protected static string RunLeftToItsJob(string table = "")
        => $"({table}status = {StatusCanceled} AND {table}error_type = '{TraconErrorTypes.Interrupted}' AND {table}cancel_requested_at IS NULL)";

    /// <summary>
    /// The condition under which a run's row is closed for good, so a close leaves it as it is: <c>Completed</c>,
    /// <c>Failed</c>, or <c>Canceled</c> unless its job continues it (<see cref="RunLeftToItsJob"/>). Binds nothing.
    /// </summary>
    /// <param name="table">As for <see cref="RunLeftToItsJob"/>.</param>
    /// <returns>The condition, in parentheses.</returns>
    protected static string RunClosedForGood(string table = "")
        => $"({table}status IN ({StatusCompleted}, {StatusFailed}, {StatusCanceled}) AND NOT {RunLeftToItsJob(table)})";

    /// <summary>
    /// The condition under which an ordinary start may write a run's row: any row but a <c>Canceled</c> one, unless its job
    /// continues it (<see cref="RunLeftToItsJob"/>). Binds nothing.
    /// </summary>
    /// <param name="table">As for <see cref="RunLeftToItsJob"/>.</param>
    /// <returns>The condition, in parentheses.</returns>
    protected static string RunOpensToAStart(string table = "")
        => $"({table}status <> {StatusCanceled} OR {RunLeftToItsJob(table)})";

    /// <summary>
    /// The condition under which an eval run's row is still open, so a write may change it: <c>Pending</c> or
    /// <c>Running</c>. A <c>Completed</c>, <c>Failed</c> or <c>Cancelled</c> row is final. Binds nothing.
    /// </summary>
    /// <remarks>The in-memory eval store applies the same rule; the two are changed together.</remarks>
    private static readonly string EvalRunOpen =
        $"status IN ({((short)EvalRunStatus.Pending).ToString(CultureInfo.InvariantCulture)}, {((short)EvalRunStatus.Running).ToString(CultureInfo.InvariantCulture)})";

    private static readonly string StatusCompleted = ((short)RunStatus.Completed).ToString(CultureInfo.InvariantCulture);

    private static readonly string StatusFailed = ((short)RunStatus.Failed).ToString(CultureInfo.InvariantCulture);

    private static readonly string StatusCanceled = ((short)RunStatus.Canceled).ToString(CultureInfo.InvariantCulture);

    /// <summary>Qualifies a bare table name for this provider.</summary>
    /// <param name="name">The table name without schema or prefix.</param>
    /// <returns>The qualified name, ready to embed into runnable SQL.</returns>
    /// <remarks>
    /// PostgreSQL and SQL Server join with a dot; SQLite concatenates the prefix
    /// directly, since its object names share a single namespace across the
    /// database. The SQLite query set overrides this.
    /// </remarks>
    protected virtual string Table(string name) => $"{Schema}.{name}";

    /// <summary>Gets the condition that keeps the rows of the tenant bound as <c>@tenant_id</c>.</summary>
    /// <param name="column">The tenant column, with its table alias when the statement names more than one table.</param>
    /// <returns>A condition on <c>@tenant_id</c>, ready to embed into runnable SQL.</returns>
    /// <exception cref="ArgumentException"><paramref name="column"/> is empty or white space.</exception>
    /// <remarks>
    /// <para>
    /// Every statement that keeps one tenant's rows writes its condition through this member, so the text has one owner. The
    /// base text is a plain equality: PostgreSQL and SQLite compare the characters, and the parameter is always canonical.
    /// SQL Server's default collation does not compare the characters: two tenant names that differ in case or width are equal
    /// to it, so its query set overrides this with a condition that also compares the folded name as binary.
    /// </para>
    /// <para>
    /// The constructor builds the shared queries with this member, as it does with <see cref="Table"/>, so an override runs
    /// before the derived constructor has set anything. It must read only its argument.
    /// </para>
    /// <para>
    /// The column of an assignment in a <c>SET</c> list and the value list of an <c>INSERT</c> are not a
    /// condition and do not use this member.
    /// </para>
    /// </remarks>
    public virtual string TenantPredicate(string column)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);

        return $"{column} = @tenant_id";
    }

    /// <summary>
    /// The SQL expression a lease statement reads as the current time: the instant a lease is compared with and
    /// the instant its bookkeeping columns are stamped with.
    /// </summary>
    /// <remarks>
    /// PostgreSQL and SQL Server answer with the database server's clock, so that every node that shares the
    /// database decides on the same time and the clock of the application node never enters a lease decision.
    /// SQLite answers with the <c>@now</c> parameter the store binds: its file is used by one process, so there is
    /// no second node to disagree with. <see cref="SqlDialect.AddLeaseWindow"/> binds what this text expects, and
    /// the two are changed together.
    /// </remarks>
    protected abstract string LeaseNow { get; }

    /// <summary>
    /// The SQL expression for the instant a duration after <see cref="LeaseNow"/>, for a duration bound by
    /// <see cref="SqlDialect.AddLeaseInstant"/> under <paramref name="name"/>; a <see langword="null"/> duration
    /// gives <c>NULL</c>.
    /// </summary>
    /// <param name="name">The parameter name without the <c>@</c>.</param>
    /// <returns>The expression, ready to embed into runnable SQL.</returns>
    protected abstract string LeaseInstant(string name);

    // --- Shared column lists: identical text across all three
    //     providers, used by both the queries built here and the dialect's own.
    protected const string McpServerColumns = """
            id, tenant_id, name, description, endpoint, transport,
            headers, enabled, requires_approval, created_at, updated_at,
            oauth_enabled, oauth_client_id, oauth_client_secret_configuration_key, oauth_scopes, oauth_authorization_mode,
            header_configuration_keys, oauth_client_registration, oauth_issuer
            """;

    protected const string ScheduleColumns = """
            id, tenant_id, name, handler_key, target_name, cron, time_zone, payload, enabled,
            next_run_at, last_run_at, created_by, created_at, updated_at, lane, user_id
            """;

    // SqlWorkflowResponseStore reads these by fixed ordinal; a new column is
    // appended at the end.
    protected const string WorkflowResponseColumns = """
            response_run_id, tenant_id, source_run_id, session_id, request_id, claim_scope,
            answer_hash, status, responded_by, responded_at
            """;

    // SqlWorkflowRequestStore reads these by fixed ordinal; a new column is
    // appended at the end.
    protected const string WorkflowRequestColumns = """
            run_id, request_id, tenant_id, session_id, workflow_name, port_id, event_seq, requested_at,
            expires_at, status, answered_at, last_response_run_id, closed_at
            """;

    /// <summary>Qualifies each column of a column list with a table alias or a pseudo-table (<c>inserted</c>).</summary>
    /// <param name="columns">The column list, comma separated.</param>
    /// <param name="alias">The alias.</param>
    /// <returns>The column list, in the same order.</returns>
    protected static string QualifiedColumns(string columns, string alias)
        => string.Join(
            ", ",
            columns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(column => $"{alias}.{column}"));

    /// <summary>Qualifies each column of <see cref="WorkflowRequestColumns"/> with a table alias.</summary>
    /// <param name="alias">The alias.</param>
    /// <returns>The column list, in the same order.</returns>
    protected static string WorkflowRequestColumnsOf(string alias)
        => string.Join(
            ", ",
            WorkflowRequestColumns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(column => $"{alias}.{column}"));

    /// <summary>
    /// Builds <see cref="SelectWorkflowRequests"/> around the provider's paging clause. The row is
    /// kept only when no NEWER open row holds the same request of the same session, so the filter
    /// and the page run over logical requests (a filter applied after the page would
    /// break <c>skip</c>/<c>take</c>).
    /// </summary>
    /// <param name="paging">The provider's skip/take clause, ending the statement.</param>
    /// <returns>The query text.</returns>
    protected string BuildSelectWorkflowRequests(string paging)
        => $"""
            SELECT {WorkflowRequestColumnsOf("r")}
              FROM {Table("workflow_requests")} AS r
             WHERE {TenantPredicate("r.tenant_id")}
               AND r.status = @status_open
               AND (@workflow_name IS NULL OR r.workflow_name = @workflow_name)
               AND (@state = 2 OR (@state = 0 AND r.answered_at IS NULL) OR (@state = 1 AND r.answered_at IS NOT NULL))
               AND NOT EXISTS (
                       SELECT 1 FROM {Table("workflow_requests")} AS n
                        WHERE {TenantPredicate("n.tenant_id")}
                          AND n.session_id = r.session_id
                          AND n.request_id = r.request_id
                          AND n.status = @status_open
                          AND (n.requested_at > r.requested_at
                               OR (n.requested_at = r.requested_at AND n.run_id > r.run_id)))
             ORDER BY r.requested_at ASC, r.run_id ASC, r.request_id ASC
             {paging}
            """;

    /// <summary>
    /// Builds <see cref="SelectStrandedWorkflowRequests"/> around the provider's row-limit syntax.
    /// </summary>
    /// <param name="top">The text after <c>SELECT</c> that limits the rows (<c>TOP (@max)</c>), or empty.</param>
    /// <param name="limit">The clause ending the statement (<c>LIMIT @max;</c>), or just <c>;</c>.</param>
    /// <returns>The query text.</returns>
    protected string BuildSelectStrandedWorkflowRequests(string top, string limit)
        => $"""
            SELECT {top}{WorkflowRequestColumnsOf("w")}
              FROM {Table("workflow_requests")} AS w
              JOIN {Table("runs")} AS r ON r.id = w.run_id
             WHERE w.status = @status_closed
               AND r.status = @status_awaiting
               AND NOT EXISTS (
                       SELECT 1 FROM {Table("workflow_requests")} AS o
                        WHERE o.run_id = w.run_id AND o.status = @status_open)
             ORDER BY w.closed_at ASC, w.run_id ASC, w.request_id ASC
             {limit}
            """;

    protected const string InboundTriggerColumns = """
            id, tenant_id, name, target_kind, target_name, signing_secret_configuration_name,
            payload_mode, payload_path, enabled, created_at, updated_at
            """;

    protected const string JobColumns = """
            id, tenant_id, schedule_id, handler_key, target_name, status, payload, total_items, done_items,
            failed_items, attempt, lease_owner, lease_until, scheduled_for, started_at, completed_at,
            error_message, created_at, max_attempts, lane, max_duration_ms
            """;

    // 🚨 Derived, never retyped. SQL Server's lease query spelled this list out
    // by hand, so renaming a column in JobColumns left its OUTPUT clause
    // pointing at the old name -- a drift no compiler, and no SQL snapshot of
    // the OTHER two providers, could see. The reader maps by ORDINAL, so the
    // two lists must also stay in the same ORDER, which deriving guarantees.
    /// <summary>
    /// <see cref="JobColumns"/> with every name qualified by <c>inserted.</c>,
    /// for T-SQL's <c>OUTPUT</c> clause.
    /// </summary>
    protected static string InsertedJobColumns { get; } = Qualify(JobColumns, "inserted.");

    /// <summary>Prefixes every comma-separated name in a column list.</summary>
    /// <param name="columns">The column list.</param>
    /// <param name="prefix">The qualifier to prepend, including its dot.</param>
    /// <returns>The qualified list, line breaks preserved.</returns>
    private static string Qualify(string columns, string prefix)
        => string.Join(
            ",",
            columns.Split(',').Select(part =>
            {
                var trimmed = part.TrimStart();
                var leading = part[..^trimmed.Length];

                return leading + prefix + trimmed;
            }));

    protected const string SuiteColumns = """
            id, tenant_id, name, description, agent_name, checks, created_at, updated_at
            """;

    protected const string EvalCaseColumns = """
            id, suite_id, seq, query, expected_output, expected_tools, context,
            source_run_id, source_kind, promoted_at, parameters, expected_tool_calls, follow_up_turns
            """;

    protected const string EvalRunColumns = """
            id, tenant_id, suite_id, job_id, agent_version, model_id, status, total, passed, failed,
            input_tokens, output_tokens, started_at, completed_at
            """;

    protected const string QuotaColumns = """
            id, tenant_id, agent_name, period, max_runs, max_tokens, max_cost, enabled,
            created_at, updated_at
            """;

    protected const string WebhookSubscriptionColumns = """
            id, tenant_id, name, url, events, secret_configuration_key, headers, enabled,
            consecutive_failures, created_at, updated_at, header_configuration_keys
            """;

    protected const string WebhookDeliveryColumns = """
            id, subscription_id, tenant_id, event_type, payload, status, attempt, response_code,
            error, created_at, delivered_at
            """;

    protected const string ApiKeyColumns = """
            id, tenant_id, name, key_hash, key_prefix, scopes, expires_at, revoked_at,
            last_used_at, created_at
            """;

    protected const string RetentionPolicyColumns =
         "id, tenant_id, target, max_age_days, max_rows, archive, enabled, created_at, updated_at";

    protected const string RetentionRunColumns =
         "id, tenant_id, target, deleted_rows, archived_rows, started_at, completed_at, error";

    // 🚨 name and text_value are APPENDED, and evaluator_version
    // after them, not slotted in: the reader
    // (SqlRunScoreStore.Read) addresses columns by ordinal, so an insertion in
    // the middle would silently shift every field after it.
    protected const string RunScoreColumns =
         "id, tenant_id, run_id, message_id, kind, value, comment, source, author, created_at, name, text_value, evaluator_version";

    protected const string TenantProviderBindingColumns =
         "tenant_id, provider_name, api_key_configuration_name, endpoint, updated_at";

    /// <summary>
    /// Builds the queries whose resolved text is identical across all three
    /// providers once the schema qualifier is abstracted through
    /// <see cref="Table"/>. The queries that genuinely differ (including a few
    /// that look identical in source but differ only in whitespace once
    /// resolved) stay in the provider's own constructor, unchanged.
    /// </summary>
    private void BuildSharedQueries()
    {
        BuildSharedCoreQueries();
        BuildSharedOperationsQueries();
    }
}
