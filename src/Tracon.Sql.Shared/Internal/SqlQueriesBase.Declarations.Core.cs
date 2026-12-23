namespace Tracon;

// Query surface declarations: catalog, sessions, runs, and observability.
internal abstract partial class SqlQueriesBase
{
    /// <summary>Qualifies a bare table name for this provider.</summary>
    /// <param name="tableName">The table name without schema or prefix (for example <c>"sessions"</c>).</param>
    /// <returns>The qualified name, ready to embed into runnable SQL.</returns>
    /// <remarks>
    /// The public gateway <see cref="SqlDialect.QualifyTable"/> uses this for the
    /// provider-independent SQL text built outside this class (for example
    /// <see cref="RetentionTargetRegistry"/>).
    /// </remarks>
    public string QualifyTable(string tableName) => Table(tableName);

    /// <summary>
    /// The addends of a cost total, in order. A new cost term is added HERE and
    /// nowhere else: a cost total that reaches the SQL text but not the addend
    /// list here silently under-reports. <c>RunCost.Total()</c>, in
    /// <c>Tracon.Core</c>, is the C# twin of this list.
    /// </summary>
    protected static readonly string[] CostAddends = ["input_cost", "output_cost", "cached_input_cost", "cache_write_cost"];

    /// <summary>Builds the null-preserving sum of <see cref="CostAddends"/> over the current aggregate.</summary>
    /// <param name="alias">The table alias to qualify each addend with, or <see langword="null"/> for none.</param>
    /// <returns>The sum expression, without the surrounding <c>CASE WHEN ... END</c> null guard.</returns>
    /// <remarks>
    /// Virtual because a dialect whose own <c>SUM</c> and <c>+</c> are not exact on the column type has to say the sum in
    /// its own words: SQLite adds a TEXT decimal as a binary double, and its override calls the connection's exact
    /// decimal function. It still builds the expression from <see cref="CostAddends"/>, the one list a new term is added to.
    /// </remarks>
    protected virtual string CostTotal(string? alias = null)
    {
        var prefix = alias is null ? string.Empty : $"{alias}.";

        return string.Join(" + ", CostAddends.Select(addend => $"COALESCE(SUM({prefix}{addend}), 0)"));
    }

    /// <summary>
    /// The currency of a row that carries a token cost amount, upper-cased; NULL for a
    /// row without one.
    /// </summary>
    /// <param name="alias">The table alias, or <see langword="null"/> for none.</param>
    /// <returns>A scalar expression.</returns>
    /// <remarks>
    /// A money total over many runs counts its currencies with this, and a count
    /// above one leaves the amount out (<c>CurrencyTotals</c>). A row with no amount (an
    /// unknown price) adds nothing, so its label does not count. Upper-cased because SQL
    /// Server compares text without regard to case and PostgreSQL and SQLite do not: the
    /// in-memory store counts with a case-insensitive set.
    /// </remarks>
    protected static string PricedCurrency(string? alias)
    {
        var prefix = alias is null ? string.Empty : $"{alias}.";

        return $"CASE WHEN {Priced(prefix)} IS NOT NULL THEN NULLIF(UPPER({prefix}cost_currency), '') END";
    }

    /// <summary>A scalar that is NULL exactly when the row carries no token cost amount.</summary>
    /// <param name="prefix">The alias with its dot, or empty.</param>
    /// <returns>A <c>COALESCE</c> over <see cref="CostAddends"/>.</returns>
    /// <remarks>
    /// Kept short on purpose: the run list repeats it per tree column, and a SQLite command
    /// converts its whole text to UTF-8 on every execution (measured on the
    /// <c>QueryRuns</c> allocation benchmark).
    /// </remarks>
    private static string Priced(string prefix)
        => $"COALESCE({string.Join(", ", CostAddends.Select(addend => prefix + addend))})";

    /// <summary>The currency of a row that carries a reported (non-token) amount, upper-cased; NULL otherwise.</summary>
    /// <param name="alias">The table alias, or <see langword="null"/> for none.</param>
    /// <returns>A scalar expression.</returns>
    protected static string ReportedCurrency(string? alias)
    {
        var prefix = alias is null ? string.Empty : $"{alias}.";

        return $"CASE WHEN {prefix}non_token_cost IS NOT NULL THEN NULLIF(UPPER({prefix}non_token_currency), '') END";
    }

    /// <summary>
    /// The token-cost currency label of the current aggregate: one a priced row carries,
    /// or, when no row carries an amount, any row's.
    /// </summary>
    /// <param name="alias">The table alias, or <see langword="null"/> for none.</param>
    /// <returns>An aggregate expression.</returns>
    protected static string CostCurrencyLabel(string? alias)
    {
        var prefix = alias is null ? string.Empty : $"{alias}.";

        return $"COALESCE(MAX(CASE WHEN {Priced(prefix)} IS NOT NULL THEN {prefix}cost_currency END), MAX({prefix}cost_currency))";
    }

    /// <summary>The reported (non-token) currency label of the current aggregate; see <see cref="CostCurrencyLabel"/>.</summary>
    /// <param name="alias">The table alias, or <see langword="null"/> for none.</param>
    /// <returns>An aggregate expression.</returns>
    protected static string ReportedCurrencyLabel(string? alias)
    {
        var prefix = alias is null ? string.Empty : $"{alias}.";

        return $"COALESCE(MAX(CASE WHEN {prefix}non_token_cost IS NOT NULL THEN {prefix}non_token_currency END), " +
               $"MAX({prefix}non_token_currency))";
    }

    /// <summary>Counts the distinct token-cost currencies of the current aggregate.</summary>
    /// <param name="alias">The table alias, or <see langword="null"/> for none.</param>
    /// <returns>An aggregate expression.</returns>
    protected static string CostCurrencyCount(string? alias) => $"COUNT(DISTINCT {PricedCurrency(alias)})";

    /// <summary>
    /// Counts the distinct currencies of a run's DESCENDANTS that its own row does not
    /// already carry.
    /// </summary>
    /// <param name="currency">
    /// <see cref="PricedCurrency"/> or <see cref="ReportedCurrency"/>: which amount.
    /// </param>
    /// <param name="descendant">The descendant rows' alias.</param>
    /// <param name="ownCurrency">
    /// The run's own currency, as <paramref name="currency"/> computes it for the own row.
    /// PostgreSQL and SQLite pass the expression over the outer row; SQL Server refuses
    /// an outer reference inside an aggregate that also reads an inner column, so it
    /// passes a column of an inner <c>CROSS APPLY</c> that computed it.
    /// </param>
    /// <returns>An aggregate expression.</returns>
    /// <remarks>
    /// A tree aggregate covers the descendants only, and the reader adds the run's own
    /// share (<c>SqlRunStore.ReadTreeCost</c>). Counting the descendants' currencies alone
    /// could not say whether the own one is among them; leaving the own one out here
    /// makes the tree's count this value plus one when the run carries an amount.
    /// <c>NULLIF</c> drops the own currency; with no own currency it compares to an empty
    /// label, which no row carries: an empty label is not a currency anywhere.
    /// </remarks>
    protected static string DescendantCurrencyCount(Func<string?, string> currency, string descendant, string ownCurrency)
        => $"COUNT(DISTINCT NULLIF({currency(descendant)}, COALESCE({ownCurrency}, '')))";

    /// <summary>Counts the rows in which any of <paramref name="columns"/> is not null.</summary>
    /// <param name="columns">The columns to test.</param>
    /// <param name="alias">The table alias to qualify each column with, or <see langword="null"/> for none.</param>
    /// <returns>A scalar aggregate expression, for the <see cref="CostTotal"/> null guard.</returns>
    /// <remarks>SQL Server has no <c>FILTER</c> clause and overrides this.</remarks>
    protected virtual string CountWhereAnyNotNull(IReadOnlyList<string> columns, string? alias)
    {
        var prefix = alias is null ? string.Empty : $"{alias}.";
        var condition = string.Join(" OR ", columns.Select(column => $"{prefix}{column} IS NOT NULL"));

        return $"COUNT(*) FILTER (WHERE {condition})";
    }

    /// <summary>Builds the sum of a single token-tree column.</summary>
    /// <param name="column">The column to sum.</param>
    /// <param name="alias">The table alias to qualify the column with, or <see langword="null"/> for none.</param>
    /// <param name="coalesceToZero">
    /// Whether an empty group reads as <c>0</c>. <see langword="false"/> for a column whose
    /// zero and "not reported" states must stay distinguishable — a descendant tree in which
    /// nobody reported cache usage must read as "not measured", not "measured zero".
    /// </param>
    /// <returns>The sum expression.</returns>
    protected static string TreeSum(string column, string? alias, bool coalesceToZero)
    {
        var prefix = alias is null ? string.Empty : $"{alias}.";
        var sum = $"SUM({prefix}{column})";

        return coalesceToZero ? $"COALESCE({sum}, 0)" : sum;
    }

    /// <summary>
    /// The <c>runs</c> reader columns, in ordinal order. A new column is APPENDED,
    /// never inserted: <c>SqlRunStore</c> reads the <c>SelectRun</c>/<c>SelectRuns</c>
    /// result by ordinal, through the named constants in <c>RunOrdinals</c>, and a
    /// test cross-checks that every ordinal from <c>0</c> to <c>Length - 1</c> is
    /// named exactly once. Each entry names the value and where it comes from
    /// (<see cref="RunColumnSource.Own"/> — the run's own row, or
    /// <see cref="RunColumnSource.Tree"/> — an aggregate over its descendant tree).
    /// This list is the single record of the ordinal SEQUENCE; it does not generate
    /// the SQL text — each dialect still writes its own <c>runColumns</c>, because a
    /// <c>Tree</c> entry resolves through a join on PostgreSQL/SQL Server and through
    /// a correlated subquery on SQLite (no <c>treeJoin</c> there). Appending a
    /// column therefore still means updating four places (the three <c>runColumns</c>
    /// texts and this list); the difference is only that a mismatch is a build-time
    /// test failure instead of a run-time "wrong value" that reaches the API surface.
    /// </summary>
    protected static readonly RunColumn[] RunColumnOrder =
    [
        new("id", RunColumnSource.Own),
        new("tenant_id", RunColumnSource.Own),
        new("agent_name", RunColumnSource.Own),
        new("session_id", RunColumnSource.Own),
        new("status", RunColumnSource.Own),
        new("started_at", RunColumnSource.Own),
        new("completed_at", RunColumnSource.Own),
        new("is_streaming", RunColumnSource.Own),
        new("input_tokens", RunColumnSource.Own),
        new("output_tokens", RunColumnSource.Own),
        new("total_tokens", RunColumnSource.Own),
        new("event_count", RunColumnSource.Own),
        new("error_type", RunColumnSource.Own),
        new("error_message", RunColumnSource.Own),
        new("model_id", RunColumnSource.Own),
        new("parent_run_id", RunColumnSource.Own),
        new("root_run_id", RunColumnSource.Own),
        new("depth", RunColumnSource.Own),
        new("child_count", RunColumnSource.Tree),
        new("input_tokens", RunColumnSource.Tree),
        new("output_tokens", RunColumnSource.Tree),
        new("total_tokens", RunColumnSource.Tree),
        new("usage_rows", RunColumnSource.Tree),
        new("kind", RunColumnSource.Own),
        new("workflow_name", RunColumnSource.Own),
        new("agent_version", RunColumnSource.Own),
        new("experiment_id", RunColumnSource.Own),
        new("variant", RunColumnSource.Own),
        new("input_cost", RunColumnSource.Own),
        new("output_cost", RunColumnSource.Own),
        new("cost_currency", RunColumnSource.Own),
        new("pricing_source", RunColumnSource.Own),
        new("cost_input", RunColumnSource.Tree),
        new("cost_output", RunColumnSource.Tree),
        new("cost_currency", RunColumnSource.Tree),
        new("unknown_pricing_rows", RunColumnSource.Tree),
        new("pricing_rows", RunColumnSource.Tree),
        new("error_class", RunColumnSource.Own),
        new("error_fingerprint", RunColumnSource.Own),
        new("replay_of_run_id", RunColumnSource.Own),
        new("user_id", RunColumnSource.Own),
        new("labels", RunColumnSource.Own),
        new("cached_input_tokens", RunColumnSource.Own),
        new("reasoning_tokens", RunColumnSource.Own),
        new("audio_input_tokens", RunColumnSource.Own),
        new("audio_output_tokens", RunColumnSource.Own),
        new("cached_input_cost", RunColumnSource.Own),
        new("cached_input_tokens", RunColumnSource.Tree),
        new("reasoning_tokens", RunColumnSource.Tree),
        new("audio_input_tokens", RunColumnSource.Tree),
        new("audio_output_tokens", RunColumnSource.Tree),
        new("cost_cached_input", RunColumnSource.Tree),
        new("continued_from_run_id", RunColumnSource.Own),
        new("model_provider", RunColumnSource.Own),
        new("input_price_per_mtok", RunColumnSource.Own),
        new("output_price_per_mtok", RunColumnSource.Own),
        new("cached_input_price_per_mtok", RunColumnSource.Own),
        new("non_token_cost", RunColumnSource.Own),
        new("non_token_currency", RunColumnSource.Own),
        new("non_token_estimated", RunColumnSource.Own),
        new("non_token_unsummed", RunColumnSource.Own),
        new("non_token_cost", RunColumnSource.Tree),
        new("non_token_currency", RunColumnSource.Tree),
        new("non_token_estimated_rows", RunColumnSource.Tree),
        new("non_token_unsummed", RunColumnSource.Tree),
        new("cost_currencies", RunColumnSource.Tree),
        new("non_token_currencies", RunColumnSource.Tree),
        new("cache_write_input_tokens", RunColumnSource.Own),
        new("cache_write_long_input_tokens", RunColumnSource.Own),
        new("cache_write_cost", RunColumnSource.Own),
        new("cache_write_price_per_mtok", RunColumnSource.Own),
        new("cache_write_long_price_per_mtok", RunColumnSource.Own),
        new("cache_write_input_tokens", RunColumnSource.Tree),
        new("cache_write_long_input_tokens", RunColumnSource.Tree),
        new("cost_cache_write", RunColumnSource.Tree),
        new("cancel_requested_at", RunColumnSource.Own),
        new("cost_includes_other_models", RunColumnSource.Own),
        new("culture", RunColumnSource.Own),
    ];

    /// <summary>Gets the query that inserts a tool invocation record.</summary>
    public string InsertToolInvocation { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the tool invocations of a run.</summary>
    public string SelectToolInvocations { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts a non-token usage item a function node reported.</summary>
    public string InsertNonTokenUsage { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the non-token usage items of a run.</summary>
    public string SelectNonTokenUsage { get; protected set; } = string.Empty;

    /// <summary>Gets the query that writes a late-settled outcome onto an existing tool invocation record.</summary>
    public string UpdateLateToolInvocation { get; protected set; } = string.Empty;

    /// <summary>Gets the query that produces the usage summary per tool.</summary>
    public string SelectToolUsage { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists every experiment of the tenant.</summary>
    public string SelectExperiments { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the named experiment.</summary>
    public string SelectExperiment { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the Running experiment of an agent.</summary>
    public string SelectRunningExperiment { get; protected set; } = string.Empty;

    /// <summary>Gets the query that creates an experiment or updates it (only while it is Draft).</summary>
    public string UpsertExperiment { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes an experiment (only when it is not Running).</summary>
    public string DeleteExperiment { get; protected set; } = string.Empty;

    /// <summary>Gets the query that moves an experiment into the Running state.</summary>
    public string StartExperiment { get; protected set; } = string.Empty;

    /// <summary>Gets the query that moves an experiment into the Stopped state.</summary>
    public string StopExperiment { get; protected set; } = string.Empty;

    /// <summary>Gets the query that produces the per-arm run results of an experiment.</summary>
    public string SelectExperimentResults { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the experiments across all tenants that are Running AND have a canary policy.</summary>
    public string SelectRunningExperimentsWithCanary { get; protected set; } = string.Empty;

    /// <summary>Gets the query that sets or clears the canary policy of an experiment.</summary>
    public string SetExperimentCanaryPolicy { get; protected set; } = string.Empty;

    /// <summary>Gets the query that applies a canary ramp step (weight only, the experiment stays Running).</summary>
    public string AdvanceExperimentCanaryRamp { get; protected set; } = string.Empty;

    /// <summary>Gets the query that applies an automatic canary rollback (weight + Stopped + reason).</summary>
    public string RollbackExperimentCanary { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates the trace header and returns its identifier.</summary>
    public string UpsertTrace { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a span.</summary>
    public string UpsertSpan { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the trace header of a run.</summary>
    public string SelectTraceByRun { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the spans of a trace.</summary>
    public string SelectSpans { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the approval rules of a tenant.</summary>
    public string SelectToolApprovalRules { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that inserts an approval rule; it returns the existing record
    /// when the same scope is present.
    /// </summary>
    public string InsertToolApprovalRule { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes an approval rule.</summary>
    public string DeleteToolApprovalRule { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the MCP servers of a tenant.</summary>
    public string SelectMcpServers { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single MCP server.</summary>
    public string SelectMcpServer { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates an MCP server.</summary>
    public string UpsertMcpServer { get; protected set; } = string.Empty;

    /// <summary>Gets the statement that records the authorization server of an MCP server under a condition.</summary>
    public string UpdateMcpServerOAuthIssuer { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes an MCP server.</summary>
    public string DeleteMcpServer { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the registered tenants.</summary>
    public string SelectTenants { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a tenant record.</summary>
    public string UpsertTenantDescriptor { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a tenant record.</summary>
    public string DeleteTenant { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts a new attachment.</summary>
    public string InsertAttachment { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the metadata of an attachment.</summary>
    public string SelectAttachment { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the raw content of an attachment.</summary>
    public string SelectAttachmentContent { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the attachments with a filter.</summary>
    public string SelectAttachments { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes an attachment and returns its external store location.</summary>
    public string DeleteAttachment { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes every attachment of a session.</summary>
    public string DeleteAttachmentsBySession { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads where an attachment's external content is,
    /// before the attachment is deleted.
    /// </summary>
    public string SelectAttachmentExternalUri { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads the id and external content location of every
    /// attachment of a session, before they are deleted.
    /// </summary>
    public string SelectAttachmentExternalUrisBySession { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the content of a persistent agent file.</summary>
    public string SelectAgentFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a persistent agent file.</summary>
    public string UpsertAgentFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a persistent agent file.</summary>
    public string DeleteAgentFile { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads the files of an agent, narrowed down in SQL by a
    /// path prefix, an optional depth limit, an optional glob filter and (on
    /// PostgreSQL only) an optional regex prefilter (item A). It replaces
    /// the earlier <c>SelectAgentFiles</c> (which loaded every file into memory);
    /// the prefix is always supplied (<c>"/"</c> for the root directory), so no
    /// separate "fetch everything" query was needed.
    /// </summary>
    public string SelectAgentFilesFiltered { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that counts the files of a tenant under a path prefix, adds up the UTF-8 bytes of their text
    /// and counts the files whose size is not known yet. It names no agent: the session workspace is one directory
    /// per session, whichever agent wrote the files, and it is read outside any run. It reads the size column, not
    /// the content, so the index on the tenant and the path answers it alone.
    /// </summary>
    public string SelectAgentFileTreeUsage { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads the agent, path and content of every file of a tenant under a path prefix whose size
    /// is not known yet: a row written before the size column existed.
    /// </summary>
    public string SelectUnsizedAgentFileTree { get; protected set; } = string.Empty;

    /// <summary>Gets the query that records the size of one file whose size is not known yet, and of no other.</summary>
    public string UpdateAgentFileContentBytes { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the path and content of every file of a tenant under a path prefix.</summary>
    public string SelectAgentFileTree { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads the path, size and change time of every file of a tenant under a path prefix, without
    /// the content. A size is <c>NULL</c> for a row written before the size column existed.
    /// </summary>
    public string SelectAgentFileTreeItems { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that reads the content of one file of a tenant by its whole path. It names no agent: the session
    /// workspace is read outside any run, and its path already names the agent's directory.
    /// </summary>
    public string SelectAgentFileTreeFile { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes every file of a tenant under a path prefix.</summary>
    public string DeleteAgentFileTree { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that saves a workflow definition and increments its version. A name that
    /// has no current row continues the numbering from the highest version in the history.
    /// </summary>
    public string UpsertWorkflow { get; protected set; } = string.Empty;

    /// <summary>Gets the query that writes one version into the workflow definition history.</summary>
    public string InsertWorkflowVersion { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads one version from the workflow definition history.</summary>
    public string SelectWorkflowVersion { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists a workflow definition's history, newest first.</summary>
    public string SelectWorkflowVersions { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single workflow definition.</summary>
    public string SelectWorkflow { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the workflow definitions of a tenant.</summary>
    public string SelectWorkflows { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a workflow definition.</summary>
    public string DeleteWorkflow { get; protected set; } = string.Empty;

    /// <summary>Gets the query that writes a checkpoint.</summary>
    public string InsertWorkflowCheckpoint { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the state of a single checkpoint.</summary>
    public string SelectWorkflowCheckpoint { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the checkpoint metadata of a session.</summary>
    public string SelectWorkflowCheckpoints { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the checkpoint metadata of a run.</summary>
    public string SelectWorkflowCheckpointsByRun { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes every checkpoint of a session.</summary>
    public string DeleteWorkflowCheckpoints { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts an audit log record.</summary>
    public string InsertAuditEntry { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the audit log records with a filter.</summary>
    public string SelectAuditLog { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the hash and the signing key id of a tenant's newest audit log record.</summary>
    public string SelectLastAuditHash { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a tenant's audit log records, oldest first, for hash chain verification.</summary>
    public string SelectAuditChain { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a schedule.</summary>
    public string UpsertJobSchedule { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single schedule.</summary>
    public string SelectJobSchedule { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the schedules of a tenant.</summary>
    public string SelectJobSchedules { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the due schedules of every tenant.</summary>
    public string SelectDueJobSchedules { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a schedule.</summary>
    public string DeleteJobSchedule { get; protected set; } = string.Empty;

    /// <summary>Gets the query that tries to advance the next run time of a schedule atomically.</summary>
    public string TryClaimJobScheduleNextRun { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates an inbound trigger.</summary>
    public string UpsertInboundTrigger { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single inbound trigger.</summary>
    public string SelectInboundTrigger { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the inbound triggers of a tenant.</summary>
    public string SelectInboundTriggers { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes an inbound trigger.</summary>
    public string DeleteInboundTrigger { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts a new job.</summary>
    public string InsertJob { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts the items of a job in bulk.</summary>
    public string InsertJobItems { get; protected set; } = string.Empty;

    /// <summary>Gets the query that leases the oldest job ready to run, with <c>FOR UPDATE SKIP LOCKED</c>.</summary>
    public string LeaseJob { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the lease query with per-tenant ceilings: it skips a ready job while its tenant already holds as many live
    /// leases as the ceiling of the job's handler key allows, counted over that ceiling's keys, and leases the oldest job
    /// that is still eligible. The ceilings arrive as rows, one for each handler key (see <see cref="SqlDialect.AddTenantCaps"/>),
    /// so one text serves any number of them. A separate text from <see cref="LeaseJob"/> so the statement with no
    /// ceiling stays exactly what it was.
    /// </summary>
    public string LeaseJobWithTenantCaps { get; protected set; } = string.Empty;

    /// <summary>Gets the query that extends the lease of a running job.</summary>
    public string RenewJobLease { get; protected set; } = string.Empty;

    /// <summary>Gets the query that moves a leased job into the running state.</summary>
    public string MarkJobRunning { get; protected set; } = string.Empty;

    /// <summary>Gets the query that finishes a job.</summary>
    public string CompleteJob { get; protected set; } = string.Empty;

    /// <summary>Gets the query that puts a job back into the queue for a retry.</summary>
    public string ReleaseJobForRetry { get; protected set; } = string.Empty;

    /// <summary>Gets the query that puts a job back into the queue and gives back the attempt its lease counted.</summary>
    public string ReleaseJobInterrupted { get; protected set; } = string.Empty;

    /// <summary>Gets the query that tries to cancel a job.</summary>
    public string CancelJob { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single job record.</summary>
    public string SelectJob { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the jobs with a filter.</summary>
    public string SelectJobs { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the items of a job.</summary>
    public string SelectJobItems { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reports the outcome of a job item and updates the job counters.</summary>
    public string ReportJobItem { get; protected set; } = string.Empty;

    /// <summary>Gets the query that counts the OPEN jobs, grouped by lane and status.</summary>
    public string SelectJobQueueDepth { get; protected set; } = string.Empty;

    /// <summary>Gets the validated schema name.</summary>
    public string Schema { get; private set; } = string.Empty;

    /// <summary>Gets the statement that creates the schema.</summary>
    public string CreateSchema { get; protected set; } = string.Empty;

    /// <summary>Gets the statement that creates the migration ledger.</summary>
    public string CreateMigrationsTable { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the statement that upgrades an older ledger (one with no <c>set_name</c>
    /// column) to the current shape. Empty when the provider does this in code
    /// instead (see <see cref="SqlDialect.UpgradeMigrationsTableAsync"/>).
    /// </summary>
    public string UpgradeMigrationsTable { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the applied migrations.</summary>
    public string SelectAppliedMigrations { get; protected set; } = string.Empty;

    /// <summary>Gets the query that writes an applied migration into the ledger.</summary>
    public string InsertMigration { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts the tenant record when it is absent.</summary>
    public string UpsertTenant { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that takes the next version number of a name from its counter and returns it. The counter
    /// outlives the definition: a delete keeps it, so a number is never given twice.
    /// </summary>
    public string UpsertAgentDefinitionVersionCounter { get; protected set; } = string.Empty;

    /// <summary>
    /// Reads the version the next save of an agent name would get, without writing: the larger of
    /// <c>agent_definition_version_counters</c> and the agent's own row, plus one, as the save takes it. The counter
    /// is the one the save moves, so a deleted definition's numbering is included.
    /// Parameters: <c>@tenant_id</c>, <c>@name</c>.
    /// </summary>
    public string SelectNextAgentDefinitionVersion { get; protected set; } = string.Empty;

    /// <summary>
    /// Reads the version the next save of a workflow name would get: one more than the highest version in
    /// <c>workflow_definition_versions</c>, which a delete keeps. Parameters: <c>@tenant_id</c>, <c>@name</c>.
    /// </summary>
    public string SelectNextWorkflowVersion { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts an agent definition or moves it to the version the counter gave.</summary>
    public string UpsertAgentDefinition { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts the immutable version record of a definition.</summary>
    public string InsertAgentDefinitionVersion { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the current version of a definition.</summary>
    public string SelectAgentDefinition { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads every definition of the tenant.</summary>
    public string SelectAgentDefinitions { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a definition and its history.</summary>
    public string DeleteAgentDefinition { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads every version of a definition.</summary>
    public string SelectAgentDefinitionVersions { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a specific version of a definition.</summary>
    public string SelectAgentDefinitionVersion { get; protected set; } = string.Empty;

    /// <summary>Gets the query that lists the skills of the tenant.</summary>
    public string SelectAgentSkills { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads a single skill.</summary>
    public string SelectAgentSkill { get; protected set; } = string.Empty;

    /// <summary>Gets the query that inserts or updates a skill.</summary>
    public string UpsertAgentSkill { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes a skill.</summary>
    public string DeleteAgentSkill { get; protected set; } = string.Empty;

    /// <summary>Gets the query that deletes the resources of a skill.</summary>
    public string DeleteAgentSkillResources { get; protected set; } = string.Empty;

}
