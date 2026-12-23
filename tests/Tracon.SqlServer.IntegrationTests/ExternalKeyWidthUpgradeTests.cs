using System.Text.Json;
using Tracon.SqlServer.IntegrationTests.Infrastructure;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// The six columns that hold an id handed back to Microsoft Agent Framework widen from <c>nvarchar(200)</c> to
/// <c>nvarchar(400)</c>: applied over rows the older release wrote, with both letter cases of one id.
/// </summary>
/// <remarks>
/// <para>
/// The migration drops every index and key that holds one of the columns and builds it again. What can go wrong is that a
/// row is lost or changed, that an index comes back with another definition, or that the column loses its ordinal
/// comparison (<c>ALTER COLUMN</c> without <c>COLLATE</c> takes the collation of the database). Each is read from the
/// catalog and the rows, before and after.
/// </para>
/// <para>
/// The width is the widest every index over the columns still holds; the last case writes ids of the full width, with the
/// tenant and session columns at theirs, into each of those indexes, so the key budget is measured by the server and not
/// only by the arithmetic in the migration's header.
/// </para>
/// </remarks>
public sealed class ExternalKeyWidthUpgradeTests(SqlServerFixture fixture)
{
    private const string Ordinal = "Latin1_General_BIN2";

    private const string Migration = "external_key_width";

    private const string Tenant = "default";

    private const string Session = "Flow-Session";

    private static readonly (string Table, string Column)[] WidenedColumns =
    [
        ("pending_approvals", "request_id"),
        ("workflow_checkpoints", "checkpoint_id"),
        ("workflow_checkpoints", "parent_id"),
        ("workflow_requests", "port_id"),
        ("workflow_requests", "request_id"),
        ("workflow_responses", "request_id"),
    ];

    private static readonly string[] Tables = ["pending_approvals", "workflow_checkpoints", "workflow_requests", "workflow_responses"];

    [Fact]
    public async Task Rows_written_before_the_upgrade_keep_their_count_and_their_values()
    {
        await using var context = await OpenOldSchemaAsync();

        var before = await RowsAsync(context);

        foreach (var table in Tables)
        {
            before[table].ShouldNotBeEmpty($"the seed has to put rows in {table}, or its comparison proves nothing");
        }

        (await context.Migrations.ApplyAsync()).ShouldBeGreaterThan(0);

        (await RowsAsync(context)).ShouldBe(before, "the migration neither adds, removes, merges nor changes a row");
    }

    [Fact]
    public async Task The_six_columns_hold_four_hundred_and_keep_their_collation_and_nullability()
    {
        await using var context = await OpenOldSchemaAsync();

        var before = await ColumnsAsync(context);

        before.Values.ShouldAllBe(static column => column.Characters == 200);

        (await context.Migrations.ApplyAsync()).ShouldBeGreaterThan(0);

        var after = await ColumnsAsync(context);

        foreach (var (name, column) in after)
        {
            column.Characters.ShouldBe(400, name);
            column.Collation.ShouldBe(before[name].Collation, $"{name} keeps its collation");
            column.Nullable.ShouldBe(before[name].Nullable, $"{name} keeps its nullability");
        }

        // The five id columns compare ordinally; the port keeps the collation of the database, which nothing compares it under.
        after.Where(static pair => !pair.Key.EndsWith(".port_id", StringComparison.Ordinal))
            .ShouldAllBe(static pair => pair.Value.Collation == Ordinal);
        after["workflow_requests.port_id"].Collation.ShouldBe(await DatabaseCollationAsync(context));
        after["workflow_checkpoints.parent_id"].Nullable.ShouldBeTrue();
        after["workflow_requests.request_id"].Nullable.ShouldBeFalse();
    }

    [Fact]
    public async Task Every_index_and_key_of_the_four_tables_comes_back_with_the_definition_it_had()
    {
        await using var context = await OpenOldSchemaAsync();

        var before = await IndexesAsync(context);

        before.ShouldContain(static index => index.StartsWith("workflow_requests.workflow_requests_pk|CLUSTERED|1|1|", StringComparison.Ordinal));
        before.ShouldContain(static index => index.StartsWith("workflow_responses.workflow_responses_claim_idx|NONCLUSTERED|1|0|", StringComparison.Ordinal));
        before.ShouldContain(static index => index.StartsWith("workflow_checkpoints.workflow_checkpoints_uq|NONCLUSTERED|1|0|", StringComparison.Ordinal));

        (await context.Migrations.ApplyAsync()).ShouldBeGreaterThan(0);

        (await IndexesAsync(context)).ShouldBe(before);
    }

    [Fact]
    public async Task Ids_of_the_full_width_are_written_into_every_index_with_the_other_key_columns_at_theirs()
    {
        await using var context = await OpenOldSchemaAsync();

        (await context.Migrations.ApplyAsync()).ShouldBeGreaterThan(0);

        var schema = context.SchemaName;
        var tenant = Wide('t', 200);
        var session = Wide('s', 200);
        var id = Wide('r', 400);
        var runId = Guid.NewGuid();

        await context.ExecuteAsync(
            $"INSERT INTO {schema}.runs (id, tenant_id, agent_name, session_id, status, started_at, is_streaming) " +
            $"VALUES ('{runId}', N'{tenant}', N'writer', N'{session}', 2, SYSDATETIMEOFFSET(), 0);");

        // workflow_requests: the clustered key (16 + 800 bytes) and the logical index (400 + 400 + 800 + 10, and the
        // clustered key's run_id), the narrowest of all.
        await context.ExecuteAsync(
            $"INSERT INTO {schema}.workflow_requests (run_id, request_id, tenant_id, session_id, workflow_name, port_id, event_seq, requested_at, expires_at, status) " +
            $"VALUES ('{runId}', N'{id}', N'{tenant}', N'{session}', N'flow', N'{Wide('p', 400)}', 1, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), 0);");

        // workflow_responses: the claim index (400 + 400 + 800).
        await context.ExecuteAsync(
            $"INSERT INTO {schema}.workflow_responses (response_run_id, tenant_id, source_run_id, session_id, request_id, claim_scope, answer_hash, status, responded_at) " +
            $"VALUES (NEWID(), N'{tenant}', '{runId}', N'{session}', N'{id}', N'{Wide('c', 200)}', N'{new string('a', 64)}', 0, SYSDATETIMEOFFSET());");

        // workflow_checkpoints: the unique constraint (400 + 400 + 800).
        await context.ExecuteAsync(
            $"INSERT INTO {schema}.workflow_checkpoints (id, tenant_id, session_id, checkpoint_id, parent_id, state, created_at) " +
            $"VALUES (NEWID(), N'{tenant}', N'{session}', N'{id}', N'{id}', N'{{}}', SYSDATETIMEOFFSET());");

        await context.ExecuteAsync(
            $"INSERT INTO {schema}.pending_approvals (id, tenant_id, run_id, session_id, request_id, tool_name, status, expires_at, created_at) " +
            $"VALUES (NEWID(), N'{tenant}', '{runId}', N'{session}', N'{id}', N'tool', 0, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());");

        foreach (var table in Tables)
        {
            var column = string.Equals(table, "workflow_checkpoints", StringComparison.Ordinal) ? "checkpoint_id" : "request_id";

            (await context.ScalarAsync<long>($"SELECT CAST(COUNT(*) AS bigint) FROM {schema}.{table} WHERE {column} = N'{id}';"))
                .ShouldBe(1, table);
        }
    }

    [Fact]
    public async Task The_migration_can_run_again_over_its_own_result()
    {
        await using var context = await OpenOldSchemaAsync();

        (await context.Migrations.ApplyAsync()).ShouldBeGreaterThan(0);

        var migration = MigrationDescriptor
            .Discover(typeof(MigrationRunner).Assembly, "Tracon.SqlServer.Migrations.")
            .Single(static migration => migration.Name.Contains(Migration, StringComparison.Ordinal));

        var rows = await RowsAsync(context);
        var indexes = await IndexesAsync(context);
        var columns = await ColumnsAsync(context);

        // A run that wrote its work but not its ledger line starts over from the top.
        await context.ExecuteRetryingDeadlockAsync(context.StoreContext.Sql.ApplySchema(migration.Sql));

        (await RowsAsync(context)).ShouldBe(rows);
        (await IndexesAsync(context)).ShouldBe(indexes);
        (await ColumnsAsync(context)).ShouldBe(columns);
    }

    private static string Wide(char start, int length) => start + new string('x', length - 1);

    private static ValueTask<string?> DatabaseCollationAsync(SqlServerTestContext context)
        => context.CatalogScalarAsync<string>("SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128));");

    /// <summary>The width, collation and nullability of each widened column, by <c>table.column</c>.</summary>
    private static async ValueTask<SortedDictionary<string, ColumnShape>> ColumnsAsync(SqlServerTestContext context)
    {
        var shapes = new SortedDictionary<string, ColumnShape>(StringComparer.Ordinal);

        foreach (var (table, column) in WidenedColumns)
        {
            var text = await context.CatalogScalarAsync<string>(
                "SELECT CAST(c.max_length / 2 AS nvarchar(10)) + N'|' + ISNULL(c.collation_name, N'') + N'|' + CAST(c.is_nullable AS nvarchar(1)) " +
                $"FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'{context.SchemaName}.{table}') AND c.name = N'{column}';");

            var parts = text.ShouldNotBeNull($"{table}.{column} exists").Split('|');

            shapes[$"{table}.{column}"] = new ColumnShape(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), parts[1], string.Equals(parts[2], "1", StringComparison.Ordinal));
        }

        return shapes;
    }

    /// <summary>
    /// Each index and key of the four tables as one line: name, type, uniqueness, primary key, filter, and the key and included
    /// columns in their order with their direction.
    /// </summary>
    private static async ValueTask<List<string>> IndexesAsync(SqlServerTestContext context)
    {
        var text = await context.CatalogScalarAsync<string>(
            "SELECT STRING_AGG(CAST(line AS nvarchar(max)), NCHAR(10)) WITHIN GROUP (ORDER BY line) FROM (" +
            "SELECT t.name COLLATE Latin1_General_BIN2 + N'.' + i.name COLLATE Latin1_General_BIN2 + N'|' + i.type_desc COLLATE Latin1_General_BIN2 + N'|' + CAST(i.is_unique AS nvarchar(1)) + N'|' + CAST(i.is_primary_key AS nvarchar(1)) + N'|' " +
            "+ ISNULL(i.filter_definition COLLATE Latin1_General_BIN2, N'') + N'|' + ISNULL((SELECT STRING_AGG(CAST(c.name COLLATE Latin1_General_BIN2 + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N'' END + CASE WHEN ic.is_included_column = 1 THEN N' INCLUDE' ELSE N'' END AS nvarchar(max)), N',') " +
            "WITHIN GROUP (ORDER BY ic.is_included_column, ic.key_ordinal, ic.index_column_id) " +
            "FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.index_column_id " +
            "WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id), N'') AS line " +
            "FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id " +
            $"WHERE SCHEMA_NAME(t.schema_id) = N'{context.SchemaName}' AND t.name IN (N'pending_approvals', N'workflow_checkpoints', N'workflow_requests', N'workflow_responses') AND i.name IS NOT NULL" +
            ") AS indexes;");

        return [.. text.ShouldNotBeNull().Split('\n')];
    }

    /// <summary>The ids of every row of the four tables, sorted, by table.</summary>
    private static async ValueTask<SortedDictionary<string, string>> RowsAsync(SqlServerTestContext context)
    {
        var schema = context.SchemaName;
        var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var (table, columns) in new[]
        {
            // Each column is read under one collation: port_id keeps the database's, and a concatenation of two refuses to run.
            ("pending_approvals", "CAST(id AS nvarchar(36)) + N'|' + request_id COLLATE Latin1_General_BIN2"),
            ("workflow_checkpoints", "CAST(id AS nvarchar(36)) + N'|' + checkpoint_id COLLATE Latin1_General_BIN2 + N'|' + ISNULL(parent_id COLLATE Latin1_General_BIN2, N'<null>')"),
            ("workflow_requests", "CAST(run_id AS nvarchar(36)) + N'|' + request_id COLLATE Latin1_General_BIN2 + N'|' + port_id COLLATE Latin1_General_BIN2"),
            ("workflow_responses", "CAST(response_run_id AS nvarchar(36)) + N'|' + request_id COLLATE Latin1_General_BIN2 + N'|' + ISNULL(claim_scope COLLATE Latin1_General_BIN2, N'<null>')"),
        })
        {
            rows[table] = await context.ScalarAsync<string>(
                $"SELECT ISNULL(STRING_AGG(CAST({columns} AS nvarchar(max)), NCHAR(10)) WITHIN GROUP (ORDER BY {columns}), N'') FROM {schema}.{table};")
                ?? string.Empty;
        }

        return rows;
    }

    /// <summary>
    /// Builds the schema as it was before the migration and writes into it through the stores, the way the older release did:
    /// each id in two letter cases, at the full width of the old columns.
    /// </summary>
    private async Task<SqlServerTestContext> OpenOldSchemaAsync()
    {
        var schemaName = SqlServerTestContext.NewSchemaName();
        var context = SqlServerTestContext.Create(fixture, schemaName);
        var all = MigrationDescriptor.Discover(typeof(MigrationRunner).Assembly, "Tracon.SqlServer.Migrations.");
        var target = all.Single(static migration => migration.Name.Contains(Migration, StringComparison.Ordinal)).Id;
        var before = all.Where(migration => migration.Id < target).OrderBy(migration => migration.Id).ToArray();

        before.ShouldNotBeEmpty("the pre-upgrade migration set has to exist");

        await context.ExecuteAsync($"IF SCHEMA_ID(N'{schemaName}') IS NULL EXEC(N'CREATE SCHEMA {schemaName}');");
        await context.ExecuteAsync(context.StoreContext.Sql.CreateMigrationsTable);

        foreach (var migration in before)
        {
            await context.ExecuteRetryingDeadlockAsync(context.StoreContext.Sql.ApplySchema(migration.Sql));
            await context.ExecuteRetryingDeadlockAsync(
                $"INSERT INTO {schemaName}.__migrations (set_name, id, name, checksum, applied_at) " +
                $"VALUES ('core', {migration.Id}, '{migration.Name}', '{migration.Checksum}', SYSDATETIMEOFFSET());");
        }

        await SeedAsync(context);

        return context;
    }

    private static async ValueTask SeedAsync(SqlServerTestContext context)
    {
        var runId = Guid.NewGuid();

        // Written by hand: today's store writes columns later migrations add, and this schema stops before them.
        await context.ExecuteAsync(
            $"INSERT INTO {context.SchemaName}.runs (id, tenant_id, agent_name, session_id, kind, workflow_name, status, started_at, is_streaming) " +
            $"VALUES ('{runId}', N'{Tenant}', N'writer', N'{Session}', {(int)RunKind.Workflow}, N'flow', 0, SYSDATETIMEOFFSET(), 0);");

        var full = "Id-" + new string('k', 197);

        foreach (var id in new[] { full, full.ToLowerInvariant(), "Req-A", "req-a" })
        {
            await context.PendingApprovals.CreateAsync(new PendingApproval
            {
                Id = TraconId.NewId(),
                TenantId = Tenant,
                RunId = runId,
                SessionId = Session,
                RequestId = id,
                ToolName = "tool",
                Status = ApprovalStatus.Pending,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await context.WorkflowCheckpoints.CreateAsync(new WorkflowCheckpointRecord
            {
                Id = TraconId.NewId(),
                TenantId = Tenant,
                SessionId = Session,
                CheckpointId = id,
                ParentCheckpointId = full,
                RunId = runId,
                CreatedAt = DateTimeOffset.UtcNow,
                State = JsonDocument.Parse("""{"stepNumber":1}""").RootElement.Clone(),
            });

            (await context.WorkflowResponses.AddAsync(new WorkflowResponseRecord
            {
                ResponseRunId = Guid.NewGuid(),
                SourceRunId = runId,
                SessionId = Session,
                RequestId = id,
                AnswerHash = new string('a', 64),
                ClaimScope = Session,
                Status = WorkflowResponseStatus.Accepted,
                RespondedAt = DateTimeOffset.UtcNow,
                TenantId = Tenant,
            })).Claimed.ShouldBeTrue();
        }

        await context.WorkflowRequests.AddAsync(
        [
            .. new[] { full, full.ToLowerInvariant(), "Req-A", "req-a" }.Select((id, index) => new WorkflowRequestRecord
            {
                RunId = runId,
                RequestId = id,
                SessionId = Session,
                WorkflowName = "flow",
                PortId = index % 2 == 0 ? "Port-" + new string('p', 195) : "port",
                EventSequence = index,
                RequestedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                Status = WorkflowRequestStatus.Open,
                TenantId = Tenant,
            }),
        ]);
    }

    private sealed record ColumnShape(int Characters, string Collation, bool Nullable);
}
