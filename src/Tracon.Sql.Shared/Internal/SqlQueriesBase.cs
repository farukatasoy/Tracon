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
internal abstract class SqlQueriesBase
{
    /// <summary>Creates a new query set for the given schema/prefix and builds the shared queries.</summary>
    /// <param name="schemaName">The schema name (SQL Server, PostgreSQL) or table prefix (SQLite) to validate.</param>
    /// <exception cref="TraconException">The name is not a valid identifier.</exception>
    /// <remarks>
    /// <see cref="Schema"/> is assigned before the shared queries are built, since
    /// building them calls the (possibly overridden) <see cref="Table"/>, which
    /// reads <see cref="Schema"/>. A derived constructor must not assign
    /// <see cref="Schema"/> again; it is set here once.
    /// </remarks>
    protected SqlQueriesBase(string schemaName)
    {
        Schema = SqlIdentifier.RequireSchemaName(schemaName);
        BuildSharedQueries();
    }

    /// <summary>Qualifies a bare table name for this provider.</summary>
    /// <param name="name">The table name without schema or prefix.</param>
    /// <returns>The qualified name, ready to embed into runnable SQL.</returns>
    /// <remarks>
    /// PostgreSQL and SQL Server join with a dot; SQLite concatenates the prefix
    /// directly, since its object names share a single namespace across the
    /// database. The SQLite query set overrides this.
    /// </remarks>
    protected virtual string Table(string name) => $"{Schema}.{name}";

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
    /// Gets the query that counts the files of a tenant under a path prefix and adds up the size of their
    /// content in bytes. It names no agent: the session workspace is one directory per session,
    /// whichever agent wrote the files, and it is read outside any run. Set by each provider, because the byte
    /// length function differs.
    /// </summary>
    public string SelectAgentFileTreeUsage { get; protected set; } = string.Empty;

    /// <summary>Gets the query that reads the path and content of every file of a tenant under a path prefix.</summary>
    public string SelectAgentFileTree { get; protected set; } = string.Empty;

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

    /// <summary>Gets the query that finishes a run.</summary>
    public string UpdateRunCompletion { get; protected set; } = string.Empty;

    /// <summary>Gets the query that updates the cost of a run (the maintenance path only).</summary>
    public string UpdateRunCost { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that writes the heartbeat mark of a running run. It
    /// affects <c>Running</c> and <c>Queued</c> rows only, and it returns the row's
    /// <c>tenant_id</c> and <c>cancel_requested_at</c>, in that order.
    /// </summary>
    public string TouchRunHeartbeat { get; protected set; } = string.Empty;

    /// <summary>
    /// Gets the query that records a cancellation request on a <c>Running</c> or
    /// <c>Queued</c> row of the expected tenant. It keeps the first request time.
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

    // --- Shared column lists: identical text across all three
    //     providers, used by both the queries built here and the dialect's own.
    protected const string McpServerColumns = """
            id, tenant_id, name, description, endpoint, transport,
            headers, enabled, requires_approval, created_at, updated_at,
            oauth_enabled, oauth_client_id, oauth_client_secret_configuration_key, oauth_scopes, oauth_authorization_mode,
            header_configuration_keys
            """;

    protected const string ScheduleColumns = """
            id, tenant_id, name, handler_key, target_name, cron, time_zone, payload, enabled,
            next_run_at, last_run_at, created_by, created_at, updated_at, lane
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
             WHERE r.tenant_id = @tenant_id
               AND r.status = @status_open
               AND (@workflow_name IS NULL OR r.workflow_name = @workflow_name)
               AND (@state = 2 OR (@state = 0 AND r.answered_at IS NULL) OR (@state = 1 AND r.answered_at IS NOT NULL))
               AND NOT EXISTS (
                       SELECT 1 FROM {Table("workflow_requests")} AS n
                        WHERE n.tenant_id = r.tenant_id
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
            source_run_id, source_kind, promoted_at, parameters, expected_tool_calls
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
        SelectAppliedMigrations = $"SELECT set_name, id, name, checksum FROM {Table("__migrations")} ORDER BY set_name, id;";

        // --- State preflight: read-only, tenant-agnostic ---
        //
        // COUNT(*) is int on SQL Server and bigint on PostgreSQL; the CAST
        // makes all three providers hand back the same CLR type, so the
        // reader needs no per-provider branch.
        //
        // The row-limited samples use ROW_NUMBER(), which every supported
        // provider has (SQLite since 3.25; the bundled build is far newer).
        // That keeps LIMIT/TOP/FETCH out of this text entirely, which is the
        // only reason these two can live here instead of per dialect.
        CountSessionStateGenerations = $"""
            SELECT state_schema_version, CAST(COUNT(*) AS BIGINT)
            FROM {Table("sessions")}
            GROUP BY state_schema_version;
            """;

        CountCheckpointStateGenerations = $"""
            SELECT state_schema_version, CAST(COUNT(*) AS BIGINT)
            FROM {Table("workflow_checkpoints")}
            GROUP BY state_schema_version;
            """;

        SampleSessionStates = $"""
            SELECT id, state_schema_version, state_maf_version, state
            FROM (
                SELECT id, state_schema_version, state_maf_version, state,
                       ROW_NUMBER() OVER (PARTITION BY state_schema_version ORDER BY updated_at DESC, id) AS ap_rn
                FROM {Table("sessions")}
            ) ap_sample
            WHERE ap_rn <= @per_generation
            ORDER BY state_schema_version, id;
            """;

        SampleCheckpointStates = $"""
            SELECT id, state_schema_version, state_maf_version, state
            FROM (
                SELECT id, state_schema_version, state_maf_version, state,
                       ROW_NUMBER() OVER (PARTITION BY state_schema_version ORDER BY created_at DESC, id) AS ap_rn
                FROM {Table("workflow_checkpoints")}
            ) ap_sample
            WHERE ap_rn <= @per_generation
            ORDER BY state_schema_version, id;
            """;

        InsertMigration = $"""
            INSERT INTO {Table("__migrations")} (set_name, id, name, checksum, applied_at)
            VALUES (@set_name, @id, @name, @checksum, @applied_at);
            """;

        // The expected tenant is part of the WHERE, so a row of another tenant
        // is simply not found (zero rows). COALESCE keeps the FIRST request time on
        // a repeated call, and the call still counts as a hit (idempotent).
        RequestRunCancellation = $"""
            UPDATE {Table("runs")}
               SET cancel_requested_at = COALESCE(cancel_requested_at, @at)
             WHERE id = @id AND tenant_id = @tenant_id
               AND status IN (@status_running, @status_queued, @status_awaiting_input, @status_awaiting_approval);
            """;

        InsertAgentDefinitionVersion = $"""
            INSERT INTO {Table("agent_definition_versions")} (id, agent_id, version, definition, created_by, created_at)
            VALUES (@id, @agent_id, @version, @definition, @created_by, @created_at);
            """;

        SelectAgentDefinition = $"""
            SELECT definition, version, updated_at
            FROM {Table("agent_definitions")}
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        SelectAgentDefinitions = $"""
            SELECT name, definition, version, updated_at
            FROM {Table("agent_definitions")}
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        DeleteAgentDefinition = $"DELETE FROM {Table("agent_definitions")} WHERE tenant_id = @tenant_id AND name = @name;";

        SelectAgentDefinitionVersions = $"""
            SELECT v.definition, v.version, v.created_at
            FROM {Table("agent_definition_versions")} v
            JOIN {Table("agent_definitions")} d ON d.id = v.agent_id
            WHERE d.tenant_id = @tenant_id AND d.name = @name
            ORDER BY v.version DESC;
            """;

        SelectAgentDefinitionVersion = $"""
            SELECT v.definition, v.created_at
            FROM {Table("agent_definition_versions")} v
            JOIN {Table("agent_definitions")} d ON d.id = v.agent_id
            WHERE d.tenant_id = @tenant_id AND d.name = @name AND v.version = @version;
            """;

        DeleteAgentSkill = $"DELETE FROM {Table("agent_skills")} WHERE tenant_id = @tenant_id AND name = @name;";

        DeleteAgentSkillResources = $"DELETE FROM {Table("agent_skill_resources")} WHERE skill_id = @skill_id;";

        InsertAgentSkillResource = $"""
            INSERT INTO {Table("agent_skill_resources")}
                (id, skill_id, name, description, media_type, content, created_at)
            VALUES
                (@id, @skill_id, @name, @description, @media_type, @content, @created_at);
            """;

        SelectAgentSkillResources = $"""
            SELECT name, description, media_type, content
            FROM {Table("agent_skill_resources")}
            WHERE skill_id = @skill_id
            ORDER BY name;
            """;

        DeleteAgentSkillScripts = $"DELETE FROM {Table("agent_skill_scripts")} WHERE skill_id = @skill_id;";

        InsertAgentSkillScript = $"""
            INSERT INTO {Table("agent_skill_scripts")}
                (id, skill_id, name, description, extension, content, parameters_schema, created_at)
            VALUES
                (@id, @skill_id, @name, @description, @extension, @content, @parameters_schema, @created_at);
            """;

        SelectAgentSkillScripts = $"""
            SELECT name, description, extension, content, parameters_schema
            FROM {Table("agent_skill_scripts")}
            WHERE skill_id = @skill_id
            ORDER BY name;
            """;

        InsertSession = $"""
            INSERT INTO {Table("sessions")} (id, tenant_id, agent_name, state, state_schema_version, created_at, updated_at, version, state_maf_version, owner_id)
            VALUES (@id, @tenant_id, @agent_name, @state, @state_schema_version, @created_at, @updated_at, 1, @state_maf_version, @owner_id);
            """;

        // `version`, `state_maf_version`, `owner_id` and `id` are appended LAST so
        // every existing ordinal keeps its index (same rule as the `version`
        // column itself). `id` is selected although the caller passed it: the
        // record carries the key as the row holds it (U+0000 is stored as U+FFFD,
        // and SQL Server matches 'a' and 'a ' as one key), like the list query.
        SelectSession = $"""
            SELECT agent_name, state, state_schema_version, created_at, updated_at, tenant_id, version, state_maf_version, owner_id, id
            FROM {Table("sessions")}
            WHERE id = @id AND tenant_id = @tenant_id;
            """;

        // Optimistic concurrency for every write after the first one. Plain
        // ANSI SQL, so no dialect needs its own copy: the predicate carries
        // the expected generation and the SET advances it in the SAME
        // statement, which is what makes the check and the write one atomic
        // step. Zero affected rows means another writer got there first.
        UpdateSessionIfVersionMatches = $"""
            UPDATE {Table("sessions")}
               SET agent_name           = @agent_name,
                   state                = @state,
                   state_schema_version = @state_schema_version,
                   state_maf_version    = @state_maf_version,
                   updated_at           = @updated_at,
                   owner_id             = COALESCE(owner_id, @owner_id),
                   version              = version + 1
             WHERE id = @id AND tenant_id = @tenant_id AND version = @expected_version;
            """;

        DeleteSession = $"DELETE FROM {Table("sessions")} WHERE id = @id AND tenant_id = @tenant_id;";

        // RunEventWriter no longer exists in that process; the reconciler
        // writes the event. The sequence number is the current maximum plus
        // one -- there is no race risk because the run was just closed
        // (SingletonGuard already guarantees a single reconciler).
        InsertOrphanRunEvent = $"""
            INSERT INTO {Table("run_events")} (run_id, seq, type, text, created_at)
            VALUES (@run_id,
                    COALESCE((SELECT MAX(seq) FROM {Table("run_events")} WHERE run_id = @run_id), -1) + 1,
                    @type, @text, @created_at);
            """;

        // 🚨 SELECT ... WHERE EXISTS, not VALUES: the write applies only if
        // the target run belongs to the EXPECTED tenant. No check is
        // made when @tenant_id is NULL. The subquery is a primary-key lookup;
        // its added cost on the hot write path is a single index read.
        InsertRunEvent = $"""
            INSERT INTO {Table("run_events")} (run_id, seq, type, text, tool_name, tool_call_id, payload, custom_type, created_at)
            SELECT @run_id, @seq, @type, @text, @tool_name, @tool_call_id, @payload, @custom_type, @created_at
            WHERE EXISTS (
                SELECT 1 FROM {Table("runs")} r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR r.tenant_id = @tenant_id));
            """;

        SelectRunEvents = $"""
            SELECT e.run_id, e.seq, e.type, e.text, e.tool_name, e.tool_call_id, e.payload, e.created_at, e.custom_type
            FROM {Table("run_events")} e
            JOIN {Table("runs")} r ON r.id = e.run_id
            WHERE e.run_id = @run_id AND e.seq >= @from_sequence AND r.tenant_id = @tenant_id
            ORDER BY e.seq;
            """;

        // No tenant join: the caller is the run's own writer, which is resuming
        // a run it already holds. A tenant filter here would answer "no events"
        // for a legitimate takeover whose ambient tenant differs from the run's
        // (the job queue and workflows both do that) and the writer would
        // restart at zero - the very collision this query exists to avoid.
        SelectLastRunEventSequence = $"""
            SELECT MAX(seq) FROM {Table("run_events")} WHERE run_id = @run_id;
            """;

        SelectNextConversationSequence = $"""
            SELECT COALESCE(MAX(seq), -1) + 1
            FROM {Table("conversation_items")}
            WHERE conversation_id = @conversation_id;
            """;

        InsertConversationItem = $"""
            INSERT INTO {Table("conversation_items")} (id, conversation_id, seq, item, created_at)
            VALUES (@id, @conversation_id, @seq, @item, @created_at);
            """;

        SelectConversationItems = $"""
            SELECT i.item
            FROM {Table("conversation_items")} i
            JOIN {Table("conversations")} c ON c.id = i.conversation_id
            WHERE i.conversation_id = @conversation_id AND c.tenant_id = @tenant_id
            ORDER BY i.seq;
            """;

        // COUNT(*) is CAST to bigint because SQL Server's COUNT returns int
        // while PostgreSQL's and SQLite's return bigint, and the shared reader
        // takes every dialect through GetInt64.
        SelectConversationBranchPoint = $"""
            SELECT COALESCE(MAX(seq), -1), CAST(COUNT(*) AS bigint)
            FROM {Table("conversation_items")}
            WHERE conversation_id = @conversation_id
              AND (@up_to_sequence IS NULL OR seq <= @up_to_sequence);
            """;

        // Metadata (agent_name, metadata) is COPIED from the source: a branch
        // is a conversation of the same agent. The tenant filter is on the
        // SELECT side; for another tenant's conversation no row is written
        // and the caller sees 0 affected rows.
        InsertBranchConversation = $"""
            INSERT INTO {Table("conversations")}
                (id, tenant_id, agent_name, metadata, created_at, updated_at,
                 parent_conversation_id, branch_from_seq)
            SELECT @id, c.tenant_id, c.agent_name, c.metadata, @now, @now,
                   c.id, @branch_from_seq
            FROM {Table("conversations")} c
            WHERE c.id = @parent_conversation_id AND c.tenant_id = @tenant_id;
            """;

        SelectConversationItemsForBranch = $"""
            SELECT i.seq, i.item, i.created_at
            FROM {Table("conversation_items")} i
            WHERE i.conversation_id = @conversation_id
              AND (@up_to_sequence IS NULL OR i.seq <= @up_to_sequence)
            ORDER BY i.seq;
            """;

        SelectRunInput = $"""
            SELECT messages, created_at, parameters
            FROM {Table("run_inputs")}
            WHERE run_id = @run_id AND tenant_id = @tenant_id;
            """;

        // Same tenant guard as InsertRunEvent.
        InsertToolInvocation = $"""
            INSERT INTO {Table("tool_invocations")}
                (id, run_id, tool_name, tool_call_id, source, arguments, result, duration_ms, error, created_at,
                 usage_unit, usage_quantity, usage_estimated, cost, cost_currency,
                 authorization_denied, timed_out, usage_provider, usage_model)
            SELECT @id, @run_id, @tool_name, @tool_call_id, @source, @arguments, @result, @duration_ms, @error, @created_at,
                   @usage_unit, @usage_quantity, @usage_estimated, @cost, @cost_currency,
                   @authorization_denied, @timed_out, @usage_provider, @usage_model
            WHERE EXISTS (
                SELECT 1 FROM {Table("runs")} r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR r.tenant_id = @tenant_id));
            """;

        // 🚨 New columns are ALWAYS appended at the end; existing fixed-index
        // readers (ReadToolInvocation) are never renumbered. Lesson from
        SelectToolInvocations = $"""
            SELECT t.id, t.run_id, t.tool_name, t.tool_call_id, t.source, t.arguments, t.result,
                   t.duration_ms, t.error, t.created_at,
                   t.usage_unit, t.usage_quantity, t.usage_estimated, t.cost, t.cost_currency,
                   t.authorization_denied, t.timed_out, t.late_completed_at,
                   t.usage_provider, t.usage_model
            FROM {Table("tool_invocations")} t
            JOIN {Table("runs")} r ON r.id = t.run_id
            WHERE t.run_id = @run_id AND r.tenant_id = @tenant_id
            ORDER BY t.created_at, t.id;
            """;

        // A tool call that outlived its timeout and settled anyway. It fills in
        // what the timeout left empty and REWRITES NOTHING the model was told:
        // `timed_out` and `error` are absent from the SET list on purpose.
        //
        // 🚨 Every value column is COALESCEd, never assigned flat. A tool that
        // reports its usage BEFORE it hangs (GenerateImageTool reports before
        // it writes the attachment) already has that usage on the row: the
        // accumulator was drained when the timeout was recorded, so the late
        // write carries no usage of its own and a flat assignment would erase
        // the very measurement this whole path exists to keep.
        //
        // 🚨 `late_completed_at IS NULL` makes the write idempotent: the
        // continuation that carries a late outcome runs once per call, but a
        // retry must never overwrite a settled outcome with a second one.
        //
        // Same tenant guard as InsertToolInvocation.
        UpdateLateToolInvocation = $"""
            UPDATE {Table("tool_invocations")}
            SET result            = COALESCE(@result, result),
                duration_ms       = COALESCE(@duration_ms, duration_ms),
                usage_unit        = COALESCE(@usage_unit, usage_unit),
                usage_quantity    = COALESCE(@usage_quantity, usage_quantity),
                usage_estimated   = COALESCE(@usage_estimated, usage_estimated),
                cost              = COALESCE(@cost, cost),
                cost_currency     = COALESCE(@cost_currency, cost_currency),
                usage_provider    = COALESCE(@usage_provider, usage_provider),
                usage_model       = COALESCE(@usage_model, usage_model),
                late_completed_at = @late_completed_at
            WHERE run_id = @run_id
              AND tool_call_id = @tool_call_id
              AND late_completed_at IS NULL
              AND EXISTS (
                SELECT 1 FROM {Table("runs")} r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR r.tenant_id = @tenant_id));
            """;

        // One row per non-token item a function node reported. Same tenant
        // guard as InsertToolInvocation: the row is written only when the
        // expected tenant owns the run, and the owning run carries the tenant.
        InsertNonTokenUsage = $"""
            INSERT INTO {Table("run_non_token_usage")}
                (id, run_id, node_name, unit, quantity, cost, currency, estimated, provider, model, created_at)
            SELECT @id, @run_id, @node_name, @unit, @quantity, @cost, @currency, @estimated, @provider, @model, @created_at
            WHERE EXISTS (
                SELECT 1 FROM {Table("runs")} r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR r.tenant_id = @tenant_id));
            """;

        // The items of the run itself, in the order they were reported. The tenant
        // join is the read-side guard: another tenant's run id reads an empty list.
        SelectNonTokenUsage = $"""
            SELECT n.id, n.run_id, n.node_name, n.unit, n.quantity, n.cost, n.currency, n.estimated,
                   n.provider, n.model, n.created_at
            FROM {Table("run_non_token_usage")} n
            JOIN {Table("runs")} r ON r.id = n.run_id
            WHERE n.run_id = @run_id AND r.tenant_id = @tenant_id
            ORDER BY n.created_at, n.id;
            """;

        DeleteExperiment = $"""
            DELETE FROM {Table("experiments")}
            WHERE tenant_id = @tenant_id AND name = @name AND status <> 1;
            """;

        SelectTraceByRun = $"""
            SELECT id, trace_id, run_id, tenant_id, started_at, ended_at
            FROM {Table("traces")}
            WHERE run_id = @run_id AND tenant_id = @tenant_id;
            """;

        SelectSpans = $"""
            SELECT id, parent_span_id, span_id, name, kind, started_at, ended_at, attributes, status
            FROM {Table("spans")}
            WHERE trace_id = @trace_id
            ORDER BY started_at, id;
            """;

        // 🚨 New columns are ALWAYS appended at the end: SqlToolApprovalRuleStore.ReadRule
        // reads argument_conditions by fixed ordinal 7 and source_fingerprint by 8
        SelectToolApprovalRules = $"""
            SELECT id, tenant_id, agent_name, tool_name, arguments_hash, created_by, created_at, argument_conditions, source_fingerprint
            FROM {Table("tool_approval_rules")}
            WHERE tenant_id = @tenant_id
            ORDER BY created_at DESC;
            """;

        DeleteToolApprovalRule = $"""
            DELETE FROM {Table("tool_approval_rules")}
            WHERE id = @id AND tenant_id = @tenant_id;
            """;

        SelectMcpServers = $"""
            SELECT {McpServerColumns}
            FROM {Table("mcp_servers")}
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        SelectMcpServer = $"""
            SELECT {McpServerColumns}
            FROM {Table("mcp_servers")}
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        DeleteMcpServer = $"DELETE FROM {Table("mcp_servers")} WHERE tenant_id = @tenant_id AND name = @name;";

        SelectTenants = $"""
            SELECT id, slug, display_name, created_at
            FROM {Table("tenants")}
            ORDER BY slug;
            """;

        DeleteTenant = $"DELETE FROM {Table("tenants")} WHERE slug = @slug;";

        InsertAttachment = $"""
            INSERT INTO {Table("attachments")}
                (id, tenant_id, session_id, run_id, file_name, media_type, byte_size, sha256,
                 content, external_uri, created_by, created_at)
            VALUES
                (@id, @tenant_id, @session_id, @run_id, @file_name, @media_type, @byte_size, @sha256,
                 @content, @external_uri, @created_by, @created_at);
            """;

        SelectAttachment = $"""
            SELECT id, tenant_id, session_id, run_id, file_name, media_type, byte_size, sha256, created_by, created_at
            FROM {Table("attachments")}
            WHERE tenant_id = @tenant_id AND id = @id;
            """;

        // content is read only when requested.
        SelectAttachmentContent = $"""
            SELECT content, external_uri, media_type
            FROM {Table("attachments")}
            WHERE tenant_id = @tenant_id AND id = @id;
            """;

        // The external content is deleted BEFORE the row: the row is the
        // only record of where the content is, so it is read first.
        SelectAttachmentExternalUri = $"""
            SELECT external_uri
            FROM {Table("attachments")}
            WHERE tenant_id = @tenant_id AND id = @id;
            """;

        SelectAttachmentExternalUrisBySession = $"""
            SELECT id, external_uri
            FROM {Table("attachments")}
            WHERE tenant_id = @tenant_id AND session_id = @session_id;
            """;

        SelectAgentFile = $"""
            SELECT content
            FROM {Table("agent_files")}
            WHERE tenant_id = @tenant_id AND agent_name = @agent_name AND path = @path;
            """;

        DeleteAgentFile = $"""
            DELETE FROM {Table("agent_files")}
            WHERE tenant_id = @tenant_id AND agent_name = @agent_name AND path = @path;
            """;

        SelectAgentFileTree = $"""
            SELECT path, content
            FROM {Table("agent_files")}
            WHERE tenant_id = @tenant_id AND path LIKE @prefix_like ESCAPE '\'
            ORDER BY path;
            """;

        DeleteAgentFileTree = $"""
            DELETE FROM {Table("agent_files")}
            WHERE tenant_id = @tenant_id AND path LIKE @prefix_like ESCAPE '\';
            """;

        SelectWorkflow = $"""
            SELECT definition, version, updated_at
            FROM {Table("workflows")}
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        SelectWorkflows = $"""
            SELECT definition, version, updated_at, name
            FROM {Table("workflows")}
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        DeleteWorkflow = $"DELETE FROM {Table("workflows")} WHERE tenant_id = @tenant_id AND name = @name;";

        // The history has no foreign key to `workflows` on purpose: deleting a workflow keeps
        // its versions, so a number is never given to a second content.
        InsertWorkflowVersion = $"""
            INSERT INTO {Table("workflow_definition_versions")} (tenant_id, name, version, definition, created_at)
            VALUES (@tenant_id, @name, @version, @definition, @created_at);
            """;

        SelectWorkflowVersion = $"""
            SELECT definition, created_at
            FROM {Table("workflow_definition_versions")}
            WHERE tenant_id = @tenant_id AND name = @name AND version = @version;
            """;

        SelectNextWorkflowVersion = $"""
            SELECT COALESCE(MAX(version), 0) + 1
            FROM {Table("workflow_definition_versions")}
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        // The save takes the larger of the counter and the agent's own row, because a process of an older release
        // writes the row without touching the counter; the forecast takes the same larger one.
        SelectNextAgentDefinitionVersion = $"""
            SELECT CASE WHEN counters.last_version > agents.version THEN counters.last_version ELSE agents.version END + 1
            FROM (SELECT COALESCE(MAX(last_version), 0) AS last_version
                    FROM {Table("agent_definition_version_counters")}
                   WHERE tenant_id = @tenant_id AND name = @name) AS counters
            CROSS JOIN (SELECT COALESCE(MAX(version), 0) AS version
                          FROM {Table("agent_definitions")}
                         WHERE tenant_id = @tenant_id AND name = @name) AS agents;
            """;

        SelectWorkflowVersions = $"""
            SELECT definition, version, created_at
            FROM {Table("workflow_definition_versions")}
            WHERE tenant_id = @tenant_id AND name = @name
            ORDER BY version DESC;
            """;

        // Tracon generates the checkpoint id; a conflict means only that
        // the same id was written twice, and that is an error -- it is not
        // silently skipped, so there is NO ON CONFLICT clause.
        InsertWorkflowCheckpoint = $"""
            INSERT INTO {Table("workflow_checkpoints")}
                (id, tenant_id, session_id, checkpoint_id, parent_id, run_id, state, state_schema_version, state_maf_version, created_at)
            VALUES (@id, @tenant_id, @session_id, @checkpoint_id, @parent_id, @run_id, @state, @state_schema_version, @state_maf_version, @created_at);
            """;

        SelectWorkflowCheckpoint = $"""
            SELECT state
            FROM {Table("workflow_checkpoints")}
            WHERE tenant_id = @tenant_id AND session_id = @session_id AND checkpoint_id = @checkpoint_id;
            """;

        // The state payload is DELIBERATELY not selected: this is a list of
        // metadata, and carrying kilobytes of opaque JSON next to every row
        // would make the UI's checkpoint list unopenable.
        SelectWorkflowCheckpoints = $"""
            SELECT id, tenant_id, session_id, checkpoint_id, parent_id, run_id, created_at, state_schema_version, state_maf_version
            FROM {Table("workflow_checkpoints")}
            WHERE tenant_id = @tenant_id AND session_id = @session_id
            ORDER BY created_at, checkpoint_id;
            """;

        SelectWorkflowCheckpointsByRun = $"""
            SELECT id, tenant_id, session_id, checkpoint_id, parent_id, run_id, created_at, state_schema_version, state_maf_version
            FROM {Table("workflow_checkpoints")}
            WHERE tenant_id = @tenant_id AND run_id = @run_id
            ORDER BY created_at, checkpoint_id;
            """;

        DeleteWorkflowCheckpoints = $"""
            DELETE FROM {Table("workflow_checkpoints")}
            WHERE tenant_id = @tenant_id AND session_id = @session_id;
            """;

        InsertAuditEntry = $"""
            INSERT INTO {Table("audit_log")} (id, tenant_id, actor, action, entity, before, after, created_at, prev_hash, hash, key_id)
            VALUES (@id, @tenant_id, @actor, @action, @entity, @before, @after, @created_at, @prev_hash, @hash, @key_id);
            """;

        SelectJobSchedule = $"""
            SELECT {ScheduleColumns}
            FROM {Table("job_schedules")}
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        SelectJobSchedules = $"""
            SELECT {ScheduleColumns}
            FROM {Table("job_schedules")}
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        DeleteJobSchedule = $"DELETE FROM {Table("job_schedules")} WHERE tenant_id = @tenant_id AND name = @name;";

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
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        SelectInboundTriggers = $"""
            SELECT {InboundTriggerColumns}
            FROM {Table("inbound_triggers")}
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        DeleteInboundTrigger = $"DELETE FROM {Table("inbound_triggers")} WHERE tenant_id = @tenant_id AND name = @name;";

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
             WHERE id = @id AND tenant_id = @tenant_id AND status IN (0, 1, 2);
            """;

        SelectJob = $"""
            SELECT {JobColumns}
            FROM {Table("jobs")}
            WHERE id = @id AND tenant_id = @tenant_id;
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
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        SelectEvalSuite = $"""
            SELECT {SuiteColumns}
            FROM {Table("eval_suites")}
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        DeleteEvalSuite = $"DELETE FROM {Table("eval_suites")} WHERE tenant_id = @tenant_id AND name = @name;";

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
                 source_run_id, source_kind, promoted_at, parameters)
            VALUES
                (@id, @suite_id, @seq, @query, @expected_output, @expected_tool_calls, @context,
                 @source_run_id, @source_kind, @promoted_at, @parameters);
            """;

        SelectEvalCaseBySourceRun = $"""
            SELECT {EvalCaseColumns}
            FROM {Table("eval_cases")}
            WHERE suite_id = @suite_id AND source_run_id = @source_run_id;
            """;

        MarkEvalRunRunning = $"""
            UPDATE {Table("eval_runs")}
               SET status = 1, agent_version = @agent_version, model_id = @model_id
             WHERE id = @id;
            """;

        CompleteEvalRun = $"""
            UPDATE {Table("eval_runs")}
               SET status = @status, completed_at = @completed_at, total = @total,
                   passed = @passed, failed = @failed, input_tokens = @input_tokens,
                   output_tokens = @output_tokens
             WHERE id = @id;
            """;

        SelectEvalRun = $"""
            SELECT {EvalRunColumns}
            FROM {Table("eval_runs")}
            WHERE id = @id AND tenant_id = @tenant_id;
            """;

        SelectEvalRunByJobId = $"""
            SELECT {EvalRunColumns}
            FROM {Table("eval_runs")}
            WHERE tenant_id = @tenant_id AND job_id = @job_id;
            """;

        InsertEvalCaseResult = $"""
            INSERT INTO {Table("eval_case_results")}
                (id, eval_run_id, case_id, run_id, passed, output, scores, failure_reason)
            VALUES
                (@id, @eval_run_id, @case_id, @run_id, @passed, @output, @scores, @failure_reason);
            """;

        SelectEvalCaseResults = $"""
            SELECT ecr.id, ecr.eval_run_id, ecr.case_id, ecr.run_id, ecr.passed, ecr.output,
                   ecr.scores, ecr.failure_reason
            FROM {Table("eval_case_results")} ecr
            JOIN {Table("eval_runs")} er ON er.id = ecr.eval_run_id
            WHERE er.tenant_id = @tenant_id AND ecr.eval_run_id = @eval_run_id
            ORDER BY ecr.id;
            """;

        SelectQuota = $"""
            SELECT {QuotaColumns}
            FROM {Table("quotas")}
            WHERE id = @id AND tenant_id = @tenant_id;
            """;

        DeleteQuota = $"""
            DELETE FROM {Table("quotas")} WHERE id = @id AND tenant_id = @tenant_id;
            """;

        SelectQuotaUsage = $"""
            SELECT tenant_id, agent_name, period, period_start, runs, tokens, cost, updated_at
            FROM {Table("quota_usage")}
            WHERE tenant_id = @tenant_id
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@period     IS NULL OR period     = @period)
            ORDER BY agent_name, period, period_start DESC;
            """;

        SelectQuotaUsageForPeriods = $"""
            SELECT tenant_id, agent_name, period, period_start, runs, tokens, cost, updated_at
            FROM {Table("quota_usage")}
            WHERE tenant_id = @tenant_id
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND ((period = @first_period  AND period_start = @first_start)
                OR (period = @second_period AND period_start = @second_start))
            ORDER BY agent_name, period, period_start DESC;
            """;

        SelectWebhookSubscriptions = $"""
            SELECT {WebhookSubscriptionColumns}
            FROM {Table("webhook_subscriptions")}
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        SelectWebhookSubscription = $"""
            SELECT {WebhookSubscriptionColumns}
            FROM {Table("webhook_subscriptions")}
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        DeleteWebhookSubscription = $"""
            DELETE FROM {Table("webhook_subscriptions")} WHERE tenant_id = @tenant_id AND name = @name;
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

        SelectApiKeys = $"""
            SELECT {ApiKeyColumns}
            FROM {Table("api_keys")}
            WHERE tenant_id = @tenant_id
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
            WHERE tenant_id = @tenant_id AND id = @id;
            """;

        RevokeApiKey = $"""
            UPDATE {Table("api_keys")}
               SET revoked_at = @revoked_at
             WHERE tenant_id = @tenant_id AND id = @id AND revoked_at IS NULL;
            """;

        TouchApiKeyLastUsed = $"""
            UPDATE {Table("api_keys")}
               SET last_used_at = @last_used_at
             WHERE id = @id;
            """;

        SelectRetentionPolicies = $"""
            SELECT {RetentionPolicyColumns}
            FROM {Table("retention_policies")}
            WHERE tenant_id = @tenant_id
            ORDER BY target;
            """;

        SelectRetentionPolicy = $"""
            SELECT {RetentionPolicyColumns}
            FROM {Table("retention_policies")}
            WHERE tenant_id = @tenant_id
              AND target    = @target;
            """;

        DeleteRetentionPolicy = $"""
            DELETE FROM {Table("retention_policies")}
             WHERE tenant_id = @tenant_id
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
            WHERE tenant_id = @tenant_id AND run_id = @run_id;
            """;

        DeleteRunScore = $"""
            DELETE FROM {Table("run_scores")} WHERE id = @id AND tenant_id = @tenant_id;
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
             WHERE tenant_id = @tenant_id AND status = @status
             ORDER BY created_at ASC;
            """;

        SelectPendingApproval = $"""
            SELECT id, tenant_id, run_id, session_id, request_id, tool_name, arguments, status,
                   decided_by, decided_at, expires_at, created_at, presentation
              FROM {Table("pending_approvals")}
             WHERE id = @id AND tenant_id = @tenant_id;
            """;

        SelectApprovalsByRun = $"""
            SELECT id, tenant_id, run_id, session_id, request_id, tool_name, arguments, status,
                   decided_by, decided_at, expires_at, created_at, presentation
              FROM {Table("pending_approvals")}
             WHERE tenant_id = @tenant_id AND run_id = @run_id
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
             WHERE tenant_id = @tenant_id AND claim_scope = @claim_scope AND request_id = @request_id
               AND status <> @status_abandoned;
            """;

        AbandonWorkflowResponse = $"""
            UPDATE {Table("workflow_responses")}
               SET status = @status_abandoned
             WHERE response_run_id = @response_run_id AND tenant_id = @tenant_id AND status <> @status_abandoned;
            """;

        MarkWorkflowResponseDelivered = $"""
            UPDATE {Table("workflow_responses")}
               SET status = @status_delivered
             WHERE response_run_id = @response_run_id AND tenant_id = @tenant_id AND status = @status_accepted;
            """;

        SelectWorkflowResponsesBySource = $"""
            SELECT {WorkflowResponseColumns}
              FROM {Table("workflow_responses")}
             WHERE tenant_id = @tenant_id AND source_run_id = @source_run_id
             ORDER BY responded_at ASC, response_run_id ASC;
            """;

        SelectWorkflowResponse = $"""
            SELECT {WorkflowResponseColumns}
              FROM {Table("workflow_responses")}
             WHERE response_run_id = @response_run_id AND tenant_id = @tenant_id;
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
             WHERE tenant_id = @tenant_id AND run_id = @run_id
             ORDER BY event_seq ASC, request_id ASC;
            """;

        MarkWorkflowRequestsAnswered = $"""
            UPDATE {Table("workflow_requests")}
               SET answered_at = COALESCE(answered_at, @answered_at),
                   last_response_run_id = @last_response_run_id
             WHERE tenant_id = @tenant_id AND session_id = @session_id AND request_id = @request_id
               AND status = @status_open;
            """;

        CloseWorkflowRequestsByRun = $"""
            UPDATE {Table("workflow_requests")}
               SET status = @status_closed, closed_at = @closed_at
             WHERE tenant_id = @tenant_id AND run_id = @run_id AND status = @status_open;
            """;

        // The same guard as DecidePendingApproval: a request somebody decided first affects 0 rows here.
        ClosePendingApprovalsByRun = $"""
            UPDATE {Table("pending_approvals")}
               SET status = @status_expired
             WHERE run_id = @run_id AND tenant_id = @tenant_id AND status = @status_pending;
            """;

        // WHERE status = @status_pending: a second decision affects 0 rows,
        // DecideAsync interprets that as false.
        DecidePendingApproval = $"""
            UPDATE {Table("pending_approvals")}
               SET status = @status, decided_by = @decided_by, decided_at = @decided_at
             WHERE id = @id AND tenant_id = @tenant_id AND status = @status_pending;
            """;

        SelectTenantProviderBinding = $"""
            SELECT {TenantProviderBindingColumns}
            FROM {Table("tenant_provider_bindings")}
            WHERE tenant_id = @tenant_id AND provider_name = @provider_name;
            """;

        SelectTenantProviderBindings = $"""
            SELECT {TenantProviderBindingColumns}
            FROM {Table("tenant_provider_bindings")}
            WHERE tenant_id = @tenant_id
            ORDER BY provider_name;
            """;

        DeleteTenantProviderBinding = $"""
            DELETE FROM {Table("tenant_provider_bindings")}
            WHERE tenant_id = @tenant_id AND provider_name = @provider_name;
            """;

        SelectTenantEgressPolicy = $"""
            SELECT tenant_id, allowed_providers, updated_at
            FROM {Table("tenant_egress_policies")}
            WHERE tenant_id = @tenant_id;
            """;

        DeleteTenantEgressPolicy = $"""
            DELETE FROM {Table("tenant_egress_policies")}
            WHERE tenant_id = @tenant_id;
            """;

        SelectTenantToolPolicy = $"""
            SELECT tenant_id, allowed_tools, granted_permissions, updated_at
            FROM {Table("tenant_tool_policies")}
            WHERE tenant_id = @tenant_id;
            """;

        DeleteTenantToolPolicy = $"""
            DELETE FROM {Table("tenant_tool_policies")}
            WHERE tenant_id = @tenant_id;
            """;
    }
}
