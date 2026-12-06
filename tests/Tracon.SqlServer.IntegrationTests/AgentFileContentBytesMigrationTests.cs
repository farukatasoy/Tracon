using Tracon.SqlServer.IntegrationTests.Infrastructure;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// Files written before the size column existed are sized by the first measure of their directory, from their
/// text: plain and protected alike, and only the files of that tenant under that directory.
/// </summary>
/// <remarks>
/// The rows are written into the schema as it was before the migration, the real migration runner upgrades it and
/// the real store measures it. The migration cannot size the rows itself: protected content is ciphertext that only
/// the application can decrypt.
/// </remarks>
// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as the product code.
#pragma warning disable MAAI001
public sealed class AgentFileContentBytesMigrationTests(SqlServerFixture fixture) : IDisposable
{
    private const int ContentBytesMigrationId = 68;

    private const string Directory = "tenant-a/~workspace/key";

    public void Dispose() => TraconRunContext.SetCurrent(null);

    [Fact]
    public async Task Files_written_before_the_upgrade_are_sized_by_the_first_measure_of_their_directory_and_no_other_file_is()
    {
        var schemaName = SqlServerTestContext.NewSchemaName();
        await using var context = SqlServerTestContext.Create(fixture, schemaName);
        var prefix = schemaName + ".";
        await context.ExecuteAsync($"IF SCHEMA_ID(N'{schemaName}') IS NULL EXEC(N'CREATE SCHEMA {schemaName}');");
        await ApplyThroughAsync(context, prefix, ContentBytesMigrationId - 1);
        var protecting = ContentProtectionTests.BuildProtectingContext(context, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.AgentFileContent });

        await SeedFileAsync(context, prefix, "tenant-a", "/" + Directory + "/drafter/plain.md", "A\u011Fa\u00E7 \U0001F642");
        await SeedFileAsync(context, prefix, "tenant-a", "/" + Directory + "/drafter/secret.md", ProtectedValue.Write(protecting, ProtectedColumn.AgentFileContent, "\u0131\u015F\u0131k")!);
        await SeedFileAsync(context, prefix, "tenant-b", "/" + Directory + "/drafter/plain.md", "the same path in another tenant");
        await SeedFileAsync(context, prefix, "tenant-a", "/tenant-a/drafter/memory.md", "the file memory of the agent");

        (await context.Migrations.ApplyAsync()).ShouldBeGreaterThan(0);
        (await SizeAsync(context, prefix, "tenant-a", "/" + Directory + "/drafter/plain.md")).ShouldBeNull("the migration sizes no row");

        var store = new SqlAgentFileStore(protecting, new FixedTenantContext("tenant-a"));

        // The plain text is 1 + 2 + 1 + 2 + 1 + 4 = 11 bytes (two two-byte letters and a four-byte emoji); the protected one is
        // 2 + 2 + 2 + 1 = 7, though it is kept as ciphertext.
        (await store.MeasureAsync("tenant-a", Directory, CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(2, 18));

        (await SizeAsync(context, prefix, "tenant-a", "/" + Directory + "/drafter/plain.md")).ShouldBe(11);
        (await SizeAsync(context, prefix, "tenant-a", "/" + Directory + "/drafter/secret.md")).ShouldBe(7);
        (await SizeAsync(context, prefix, "tenant-b", "/" + Directory + "/drafter/plain.md")).ShouldBeNull("another tenant is not sized");
        (await SizeAsync(context, prefix, "tenant-a", "/tenant-a/drafter/memory.md")).ShouldBeNull("a file outside the directory is not sized");

        (await store.MeasureAsync("tenant-a", Directory, CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(2, 18));
    }

    [Fact]
    public async Task A_size_read_before_a_newer_write_leaves_the_size_of_the_newer_content()
    {
        var schemaName = SqlServerTestContext.NewSchemaName();
        await using var context = SqlServerTestContext.Create(fixture, schemaName);
        var prefix = schemaName + ".";
        await context.ExecuteAsync($"IF SCHEMA_ID(N'{schemaName}') IS NULL EXEC(N'CREATE SCHEMA {schemaName}');");
        await ApplyThroughAsync(context, prefix, ContentBytesMigrationId - 1);
        var path = "/" + Directory + "/drafter/notes.md";
        await SeedFileAsync(context, prefix, "tenant-a", path, "old");
        await SeedFileAsync(context, prefix, "tenant-a", "/" + Directory + "/drafter/other.md", "four");
        (await context.Migrations.ApplyAsync()).ShouldBeGreaterThan(0);
        var store = new SqlAgentFileStore(context.StoreContext, new FixedTenantContext("tenant-a"));

        // A measure read "old" (3 bytes); a write of the new version lands before the measure records the size.
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = "drafter" });
        await store.WriteAsync(path, "the newer content");
        TraconRunContext.SetCurrent(null);

        (await store.RecordSizeAsync("tenant-a", "drafter", path, 3, CancellationToken.None)).ShouldBeFalse();
        (await SizeAsync(context, prefix, "tenant-a", path)).ShouldBe(17);

        (await store.RecordSizeAsync("tenant-a", "drafter", "/" + Directory + "/drafter/other.md", 4, CancellationToken.None)).ShouldBeTrue();
        (await store.MeasureAsync("tenant-a", Directory, CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(2, 17 + 4));
    }

    private static async Task ApplyThroughAsync(SqlServerTestContext context, string prefix, int lastId)
    {
        var migrations = MigrationDescriptor
            .Discover(typeof(MigrationRunner).Assembly, "Tracon.SqlServer.Migrations.")
            .Where(migration => migration.Id <= lastId)
            .OrderBy(migration => migration.Id)
            .ToArray();

        migrations.ShouldNotBeEmpty();

        await context.ExecuteAsync(context.StoreContext.Sql.CreateMigrationsTable);

        foreach (var migration in migrations)
        {
            await context.ExecuteRetryingDeadlockAsync(context.StoreContext.Sql.ApplySchema(migration.Sql));
            await context.ExecuteRetryingDeadlockAsync(
                $"INSERT INTO {prefix}__migrations (set_name, id, name, checksum, applied_at) " +
                $"VALUES ('core', {migration.Id}, '{migration.Name}', '{migration.Checksum}', SYSDATETIMEOFFSET());");
        }
    }

    /// <summary>Writes a file the way the store wrote it before the upgrade: no size.</summary>
    private static ValueTask<int> SeedFileAsync(SqlServerTestContext context, string prefix, string tenant, string path, string content)
        => context.ExecuteAsync(
            $"INSERT INTO {prefix}agent_files (id, tenant_id, agent_name, path, content, created_at, updated_at) " +
            $"VALUES (NEWID(), N'{tenant}', N'drafter', N'{path}', " +
            $"N'{content.Replace("'", "''", StringComparison.Ordinal)}', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());");

    private static async Task<long?> SizeAsync(SqlServerTestContext context, string prefix, string tenant, string path)
        => await context.ScalarAsync<long?>($"SELECT content_bytes FROM {prefix}agent_files WHERE tenant_id = N'{tenant}' AND path = N'{path}';");
}
#pragma warning restore MAAI001
