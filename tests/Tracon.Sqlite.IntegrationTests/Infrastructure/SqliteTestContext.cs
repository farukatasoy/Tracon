using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracon.Sqlite.IntegrationTests.Infrastructure;

/// <summary>
/// Sets up an isolated table prefix and prepares the stores.
/// </summary>
/// <remarks>
/// A table prefix is usually shared by a contract test CLASS (see
/// <see cref="SqliteSchemaFixture"/>); isolation between tests is provided by
/// <see cref="ResetDataAsync"/>, not by a separate prefix per test.
/// <c>MigrationRunnerTests</c> separately verifies that the <c>TablePrefix</c> setting works
/// correctly with a non-default prefix. Each prefix lives in its own database
/// file (<see cref="SqliteFixture.ConnectionStringFor"/>).
/// </remarks>
internal sealed class SqliteTestContext : IAsyncDisposable
{
    // Every contract test CLASS creates its own schema and then applies the whole
    // migration set, and xunit runs classes in parallel — so those transactions used to
    // reach the server together. Measured on SQL Server: '0017_approval_conditions'
    // deadlocked, the server picked one class fixture as the victim, and every test in
    // that class failed with an error naming a migration rather than the race. Schema
    // creation is setup, not the thing under test, so it is serialized per test
    // assembly. The deliberate concurrency tests call ApplyAsync directly and still run
    // in parallel.
    private static readonly SemaphoreSlim SchemaCreationLock = new(1, 1);

    /// <summary>Whether this context created its prefix, and so its database file.</summary>
    private bool _ownsDatabaseFile;

    private SqliteTestContext(
        SqliteDataSource dataSource,
        TraconSqliteOptions options,
        ITenantContext tenantContext)
    {
        DataSource = dataSource;
        Options = options;
        TenantContext = tenantContext;

        var wrapped = new SqlStoreContext
        {
            DataSource = dataSource,
            Dialect = new SqliteDialect(options.TablePrefix),
            CommandTimeoutSeconds = options.CommandTimeoutSeconds,
            // The "views" set is opt-in in production; default
            // FALSE here too -- only ReadViewContractTests needs it.
            EnabledMigrationSets = options.EnableReadViews
                ? new HashSet<string>(StringComparer.Ordinal) { "views" }
                : System.Collections.Immutable.ImmutableHashSet<string>.Empty,
            ProviderName = "SQLite",
        };

        StoreContext = wrapped;

        AgentDefinitions = new SqlAgentDefinitionStore(wrapped, TenantContext);
        Runs = new SqlRunStore(wrapped, TenantContext);
        Sessions = new SqlSessionStore(wrapped, TenantContext);
        Traces = new SqlTraceStore(wrapped, TenantContext);
        ApprovalRules = new SqlToolApprovalRuleStore(wrapped);
        McpServers = new SqlMcpServerStore(wrapped);
        Tenants = new SqlTenantStore(wrapped);
        ChatHistory = new SqlChatHistoryProvider(wrapped, TenantContext);
        AuditLog = new SqlAuditLog(wrapped, TenantContext);
        SkillScriptGrants = new SqlSkillScriptGrantStore(wrapped);
        AgentSkills = new SqlAgentSkillStore(wrapped);
        Attachments = new SqlAttachmentStore(wrapped);
        AgentFiles = new SqlAgentFileStore(wrapped, TenantContext);
        Workflows = new SqlWorkflowDefinitionStore(wrapped);
        WorkflowCheckpoints = new SqlWorkflowCheckpointStore(wrapped);
        Jobs = new SqlJobStore(wrapped);
        JobSchedules = new SqlJobScheduleStore(wrapped);
        Evals = new SqlEvalStore(wrapped);
        Experiments = new SqlExperimentStore(wrapped, TenantContext);
        Quotas = new SqlQuotaStore(wrapped);
        Webhooks = new SqlWebhookStore(wrapped);
        ApiKeys = new SqlApiKeyStore(wrapped);
        NamedIdentityApiKeys = new SqlApiKeyStore(
            wrapped,
            options: Microsoft.Extensions.Options.Options.Create(new TraconOptions { Identity = { Name = "acme" } }));
        TenantProviderBindings = new SqlTenantProviderBindingStore(wrapped);
        TenantEgressPolicies = new SqlTenantEgressPolicyStore(wrapped);
        TenantToolPolicies = new SqlTenantToolPolicyStore(wrapped);
        InboundTriggers = new SqlInboundTriggerStore(wrapped);
        RetentionPolicies = new SqlRetentionPolicyStore(wrapped);
        RetentionData = new SqlRetentionStore(wrapped);
        VoiceSessions = new SqlVoiceSessionStore(wrapped);
        RunScores = new SqlRunScoreStore(wrapped, TenantContext);
        SingletonLeases = new SqlSingletonLeaseStore(wrapped);
        RateLimitCounters = new SqlRateLimitCounterStore(wrapped);
        IdempotencyKeys = new SqlIdempotencyStore(wrapped);
        RunInputs = new SqlRunInputStore(wrapped);
        RunInjections = new SqlRunInjectionStore(wrapped);
        ProviderFiles = new SqlProviderFileStore(wrapped);
        ConversationBranches = new SqlConversationBranchStore(wrapped);
        PendingApprovals = new SqlPendingApprovalStore(wrapped, TenantContext);
        WorkflowResponses = new SqlWorkflowResponseStore(wrapped, TenantContext);
        WorkflowRequests = new SqlWorkflowRequestStore(wrapped, TenantContext);
        DataSubjects = new SqlDataSubjectStore(wrapped);
        Migrations = new MigrationRunner(wrapped, NullLogger<MigrationRunner>.Instance);
    }

    /// <summary>This context's data source.</summary>
    public SqliteDataSource DataSource { get; }

    /// <summary>The shared store layer's context.</summary>
    public SqlStoreContext StoreContext { get; }

    /// <summary>This context's settings.</summary>
    public TraconSqliteOptions Options { get; }

    /// <summary>This context's tenant context.</summary>
    public ITenantContext TenantContext { get; }

    /// <summary>Agent definition store.</summary>
    public SqlAgentDefinitionStore AgentDefinitions { get; }

    /// <summary>Run store.</summary>
    public SqlRunStore Runs { get; }

    /// <summary>Session store.</summary>
    public SqlSessionStore Sessions { get; }

    /// <summary>Span store.</summary>
    public SqlTraceStore Traces { get; }

    /// <summary>Persistent approval rule store.</summary>
    public SqlToolApprovalRuleStore ApprovalRules { get; }

    /// <summary>Pending approval request store.</summary>
    public SqlPendingApprovalStore PendingApprovals { get; }

    /// <summary>Gets the workflow response store.</summary>
    public SqlWorkflowResponseStore WorkflowResponses { get; }

    /// <summary>Gets the workflow request inbox store.</summary>
    public SqlWorkflowRequestStore WorkflowRequests { get; }

    /// <summary>MCP server store.</summary>
    public SqlMcpServerStore McpServers { get; }

    /// <summary>Tenant registry store.</summary>
    public SqlTenantStore Tenants { get; }

    /// <summary>Chat history provider.</summary>
    public SqlChatHistoryProvider ChatHistory { get; }

    /// <summary>Audit log ledger.</summary>
    public SqlAuditLog AuditLog { get; }

    /// <summary>Script execution grant store.</summary>
    public SqlSkillScriptGrantStore SkillScriptGrants { get; }

    /// <summary>Runtime skill store.</summary>
    public SqlAgentSkillStore AgentSkills { get; }

    /// <summary>Attachment store.</summary>
    public SqlAttachmentStore Attachments { get; }

    /// <summary>Persistent agent file storage.</summary>
    public SqlAgentFileStore AgentFiles { get; }

    /// <summary>Workflow definition store.</summary>
    public SqlWorkflowDefinitionStore Workflows { get; }

    /// <summary>Workflow checkpoint store.</summary>
    public SqlWorkflowCheckpointStore WorkflowCheckpoints { get; }

    /// <summary>Job queue store.</summary>
    public SqlJobStore Jobs { get; }

    /// <summary>Schedule store.</summary>
    public SqlJobScheduleStore JobSchedules { get; }

    /// <summary>Eval suite/case/run store.</summary>
    public SqlEvalStore Evals { get; }

    /// <summary>A/B experiment store.</summary>
    public SqlExperimentStore Experiments { get; }

    /// <summary>Quota store.</summary>
    public SqlQuotaStore Quotas { get; }

    /// <summary>Webhook store.</summary>
    public SqlWebhookStore Webhooks { get; }

    /// <summary>Tenant-scoped API key store.</summary>
    public SqlApiKeyStore ApiKeys { get; }

    /// <summary>The API key store of an installation whose identity is named <c>acme</c>: its keys start with <c>acme_</c>.</summary>
    public SqlApiKeyStore NamedIdentityApiKeys { get; }

    /// <summary>Tenant provider binding store (BYOK).</summary>
    public SqlTenantProviderBindingStore TenantProviderBindings { get; }

    /// <summary>Tenant egress policy store.</summary>
    public SqlTenantEgressPolicyStore TenantEgressPolicies { get; }

    /// <summary>Tenant tool policy store.</summary>
    public SqlTenantToolPolicyStore TenantToolPolicies { get; }

    /// <summary>Inbound trigger definition store.</summary>
    public SqlInboundTriggerStore InboundTriggers { get; }

    /// <summary>Retention policy and run history store.</summary>
    public SqlRetentionPolicyStore RetentionPolicies { get; }

    /// <summary>Retention data plane (count/delete/archive read).</summary>
    public SqlRetentionStore RetentionData { get; }

    /// <summary>Voice session store.</summary>
    public SqlVoiceSessionStore VoiceSessions { get; }

    /// <summary>Run/message score store.</summary>
    public SqlRunScoreStore RunScores { get; }

    /// <summary>Single-executor election lease store.</summary>
    public SqlSingletonLeaseStore SingletonLeases { get; }

    /// <summary>The shared rate-limit counter store.</summary>
    public SqlRateLimitCounterStore RateLimitCounters { get; }

    /// <summary>Idempotency store.</summary>
    public SqlIdempotencyStore IdempotencyKeys { get; }

    /// <summary>Run input store.</summary>
    public SqlRunInputStore RunInputs { get; }

    public SqlRunInjectionStore RunInjections { get; }

    /// <summary>Provider file copy store.</summary>
    public SqlProviderFileStore ProviderFiles { get; }

    /// <summary>Conversation branching store.</summary>
    public SqlConversationBranchStore ConversationBranches { get; }

    /// <summary>Migration runner.</summary>
    public MigrationRunner Migrations { get; }

    /// <summary>Data subject export/erasure data plane.</summary>
    public SqlDataSubjectStore DataSubjects { get; }

    /// <summary>The table prefix in use.</summary>
    public string TablePrefix => Options.TablePrefix;

    /// <summary>
    /// Sets up a new isolated table prefix, applies migrations, and prepares the stores.
    /// </summary>
    /// <param name="fixture">The running SQLite database file.</param>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="applyMigrations">Whether migrations should be applied immediately.</param>
    /// <returns>A context ready for use.</returns>
    public static ValueTask<SqliteTestContext> CreateAsync(
        SqliteFixture fixture,
        string tenantId = "default",
        bool applyMigrations = true,
        bool enableReadViews = false)
        => CreateAsync(fixture, new FixedTenantContext(tenantId), applyMigrations, enableReadViews);

    /// <summary>
    /// Setup with an externally supplied tenant context. Used because the tenant isolation
    /// contract needs to switch tenants on the same store instance.
    /// </summary>
    /// <param name="fixture">The running SQLite file.</param>
    /// <param name="tenantContext">The tenant context the stores will read.</param>
    /// <param name="applyMigrations">Whether migrations should be applied immediately.</param>
    /// <param name="enableReadViews">Whether the "views" migration set applies. Default <see langword="false"/>: only <c>ReadViewContractTests</c> needs it.</param>
    /// <returns>A context ready for use.</returns>
    public static async ValueTask<SqliteTestContext> CreateAsync(
        SqliteFixture fixture,
        ITenantContext tenantContext,
        bool applyMigrations = true,
        bool enableReadViews = false)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        var context = Create(fixture, NewTablePrefix(), tenantContext, enableReadViews);
        context._ownsDatabaseFile = true;

        if (applyMigrations)
        {
            await SchemaCreationLock.WaitAsync();

            try
            {
                await context.Migrations.ApplyAsync();
            }
            finally
            {
                SchemaCreationLock.Release();
            }
        }

        return context;
    }

    /// <summary>
    /// Sets up a second context connecting to an existing table prefix. Used for concurrency
    /// and tenant isolation tests.
    /// </summary>
    /// <param name="fixture">The running SQLite database file.</param>
    /// <param name="tablePrefix">The table prefix to use; the context opens that prefix's database file.</param>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <returns>A new context pointing at the same prefix.</returns>
    public static SqliteTestContext Create(
        SqliteFixture fixture,
        string tablePrefix,
        string tenantId = "default",
        bool enableReadViews = false)
        => Create(fixture, tablePrefix, new FixedTenantContext(tenantId), enableReadViews);

    /// <summary>Setup with an externally supplied tenant context.</summary>
    /// <param name="fixture">The running SQLite file.</param>
    /// <param name="tablePrefix">The table prefix to use.</param>
    /// <param name="tenantContext">The tenant context the stores will read.</param>
    /// <param name="enableReadViews">Whether the "views" migration set applies. Default <see langword="false"/>: only <c>ReadViewContractTests</c> needs it.</param>
    /// <returns>A new context pointing at the same backend.</returns>
    public static SqliteTestContext Create(
        SqliteFixture fixture,
        string tablePrefix,
        ITenantContext tenantContext,
        bool enableReadViews = false)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        var options = new TraconSqliteOptions
        {
            // One file per prefix: a context never shares SQLite's
            // writer lock with another test class, only with contexts that
            // name the same prefix on purpose.
            ConnectionString = fixture.ConnectionStringFor(tablePrefix),
            TablePrefix = tablePrefix,
            AutoApplyMigrations = false,
            CommandTimeoutSeconds = 30,
            EnableReadViews = enableReadViews,
        };

        var dataSource = new SqliteDataSource(options.ConnectionString!);

        return new SqliteTestContext(dataSource, options, tenantContext);
    }

    /// <summary>Generates a new, unique test table prefix.</summary>
    /// <returns>A valid identifier made of lowercase letters, ending with an underscore.</returns>
    public static string NewTablePrefix()
        => "t_" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..16] + "_";

    /// <summary>Executes raw SQL on this context.</summary>
    /// <param name="sql">The SQL to execute.</param>
    /// <returns>The number of affected rows.</returns>
    public async ValueTask<int> ExecuteAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return await command.ExecuteNonQueryAsync();
    }

    /// <summary>Executes raw SQL that returns a single value.</summary>
    /// <typeparam name="T">The expected type.</typeparam>
    /// <param name="sql">The SQL to execute.</param>
    /// <returns>The first column of the first row.</returns>
    public async ValueTask<T?> ScalarAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        var result = await command.ExecuteScalarAsync();

        return result is T value ? value : default;
    }

    /// <summary>Drops the test tables and views.</summary>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// <para>
    /// SQLite has no schema concept; each test prefix drops its own set of
    /// objects. The context that CREATED the prefix then deletes the prefix's
    /// database file as well (one file per prefix), so the files do not
    /// pile up in the temporary directory during a run.
    /// </para>
    /// <para>
    /// Views are dropped FIRST and separately from tables --
    /// the "views" optional set (<c>EnableReadViews</c>) creates
    /// <c>{prefix}runs_v1</c>, which is a VIEW, not a TABLE, so the original
    /// table-only cleanup left it behind as a DANGLING object once its
    /// underlying table was dropped. SQLite's <c>ALTER TABLE ... RENAME</c>
    /// (used by later migrations, e.g. <c>0006_sessions_tenant_key</c>)
    /// reparses EVERY view in the WHOLE file to fix up name references, for
    /// EVERY prefix, not just the one being altered -- a single leftover
    /// dangling view from an EARLIER, already-disposed test then broke a
    /// LATER, unrelated test's migration with "no such table". Measured: a
    /// sequential loop of four <c>SqliteTestContext</c> instances failed on
    /// the second one, every time, until this cleanup order was fixed.
    /// </para>
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        var viewNames = await ReadObjectNamesAsync("view").ConfigureAwait(false);

        foreach (var viewName in viewNames)
        {
            await ExecuteAsync($"DROP VIEW IF EXISTS \"{viewName}\";").ConfigureAwait(false);
        }

        var tableNames = await ReadObjectNamesAsync("table").ConfigureAwait(false);

        foreach (var tableName in tableNames)
        {
            await ExecuteAsync($"DROP TABLE IF EXISTS \"{tableName}\";").ConfigureAwait(false);
        }

        await DataSource.DisposeAsync().ConfigureAwait(false);

        if (_ownsDatabaseFile)
        {
            DeleteDatabaseFile();
        }
    }

    /// <summary>Deletes this prefix's database file and its WAL journal, best effort.</summary>
    /// <remarks>
    /// Measured without it: about 3 MB per prefix and 330 MB at the peak of one
    /// test run. The pool is cleared first because Windows refuses to delete a
    /// file a pooled connection still holds; a file that stays locked is left to
    /// <see cref="SqliteFixture.DisposeAsync"/>, which removes the whole directory.
    /// </remarks>
    private void DeleteDatabaseFile()
    {
        using (var connection = new SqliteConnection(Options.ConnectionString))
        {
            SqliteConnection.ClearPool(connection);
        }

        var path = new SqliteConnectionStringBuilder(Options.ConnectionString).DataSource;

        foreach (var file in new[] { path + "-wal", path + "-shm", path })
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Still open elsewhere; the fixture's directory cleanup takes it.
            }
        }
    }

    private async ValueTask<List<string>> ReadObjectNamesAsync(string type)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT name FROM sqlite_master WHERE type = @type AND name LIKE @prefix ESCAPE '\\';");

        var typeParameter = command.CreateParameter();
        typeParameter.ParameterName = "@type";
        typeParameter.Value = type;
        command.Parameters.Add(typeParameter);

        var prefixParameter = command.CreateParameter();
        prefixParameter.ParameterName = "@prefix";
        prefixParameter.Value = TablePrefix.Replace("_", "\\_", StringComparison.Ordinal) + "%";
        command.Parameters.Add(prefixParameter);

        var names = new List<string>();

        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);

        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    /// <summary>
    /// Empties all data tables in the prefix within a single transaction; the tables and the
    /// <c>__migrations</c> ledger REMAIN.
    /// </summary>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// <c>PRAGMA defer_foreign_keys = ON</c> defers FOREIGN KEY checking to the end of the
    /// transaction, so all tables can be emptied in a single transaction regardless of delete
    /// order. The table list is read from the catalog (<see cref="ReadObjectNamesAsync"/>), not
    /// hardcoded.
    /// </remarks>
    public async ValueTask ResetDataAsync()
    {
        var migrationsTable = $"{TablePrefix}__migrations";
        var tableNames = (await ReadObjectNamesAsync("table").ConfigureAwait(false))
            .Where(name => !string.Equals(name, migrationsTable, StringComparison.Ordinal))
            .ToList();

        if (tableNames.Count == 0)
        {
            return;
        }

        await using var connection = await DataSource.OpenConnectionAsync().ConfigureAwait(false);

        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA defer_foreign_keys = ON;";
            await pragma.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var transaction = await connection.BeginTransactionAsync().ConfigureAwait(false);

        await using (transaction.ConfigureAwait(false))
        {
            foreach (var tableName in tableNames)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"DELETE FROM \"{tableName}\";";
                command.Transaction = transaction;
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            await transaction.CommitAsync().ConfigureAwait(false);
        }
    }
}
