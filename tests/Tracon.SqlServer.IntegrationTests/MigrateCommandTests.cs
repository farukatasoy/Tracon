using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tracon.Cli.FunctionalTests.Infrastructure;
using Tracon.SqlServer.IntegrationTests.Infrastructure;
using Tracon.Tests.Common;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// <c>tracon migrate</c>, <c>migrate status</c> and <c>state-check</c> with the settings a host gives
/// <c>UseSqlServer</c>: the schema name and the read views.
/// </summary>
/// <remarks>
/// Every case has a database of its own, so that "no <c>tracon</c> schema" says something about the command and not
/// about the cases that ran before it.
/// </remarks>
[Collection(nameof(CliTestGroup))]
public sealed class MigrateCommandTests(SqlServerFixture fixture)
{
    [Fact]
    public async Task A_custom_schema_with_read_views_is_what_a_host_with_the_same_settings_reads()
    {
        var connectionString = await NewDatabaseAsync();
        string[] args = ["migrate", "--provider", "sqlserver", "--connection", connectionString, "--schema", "acme", "--read-views"];

        var first = await CliRunner.RunAsync(args);

        first.ExitCode.ShouldBe(0, first.Combined);
        first.StandardOutput.ShouldContain("applied");
        (await ScalarAsync(connectionString, "SELECT CASE WHEN OBJECT_ID(N'acme.runs_v1', N'V') IS NULL THEN 0 ELSE 1 END;"))
            .ShouldBe(1);
        (await ScalarAsync(connectionString, "SELECT COUNT(*) FROM sys.schemas WHERE name = N'tracon';")).ShouldBe(0);

        var second = await CliRunner.RunAsync(args);

        second.StandardOutput.Trim().ShouldBe("0 applied");
        second.StandardError.ShouldBeEmpty();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTracon().UseSqlServer(options =>
        {
            options.ConnectionString = connectionString;
            options.SchemaName = "acme";
            options.EnableReadViews = true;
            options.AutoApplyMigrations = false;
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetServices<IHostedService>().OfType<MigrationHostedService>().Single()
            .StartAsync(TestContext.Current.CancellationToken);

        var snapshot = await provider.GetRequiredService<ISqlPersistenceDiagnostics>().GetSnapshotAsync();

        snapshot.CanConnect.ShouldBeTrue();
        snapshot.PendingMigrations.ShouldBeEmpty();
    }

    [Fact]
    public async Task Status_without_the_option_warns_about_the_applied_views_and_writes_nothing()
    {
        var connectionString = await NewDatabaseAsync();
        string[] target = ["--provider", "sqlserver", "--connection", connectionString, "--schema", "acme"];

        var before = await CliRunner.RunAsync(["migrate", "status", .. target, "--read-views"]);

        before.ExitCode.ShouldBe(0, before.Combined);
        before.StandardOutput.ShouldContain("views:0001_read_views");
        (await ScalarAsync(connectionString, "SELECT COUNT(*) FROM sys.schemas WHERE name = N'acme';")).ShouldBe(0);

        (await CliRunner.RunAsync(["migrate", .. target, "--read-views"])).ExitCode.ShouldBe(0);

        var without = await CliRunner.RunAsync(["migrate", "status", .. target]);

        without.ExitCode.ShouldBe(0, without.Combined);
        without.StandardError.ShouldContain("'views'");
        without.StandardError.ShouldContain("--read-views");
    }

    [Fact]
    public async Task State_check_reads_the_rows_of_the_schema_it_is_given()
    {
        var connectionString = await NewDatabaseAsync();
        string[] target = ["--provider", "sqlserver", "--connection", connectionString];

        // Two installations in one database: the default schema holds a row this build cannot read, "acme" holds two it can.
        (await CliRunner.RunAsync(["migrate", .. target])).ExitCode.ShouldBe(0);
        (await CliRunner.RunAsync(["migrate", .. target, "--schema", "acme"])).ExitCode.ShouldBe(0);
        await InsertSessionAsync(connectionString, "tracon", "future", generation: 99);
        await InsertSessionAsync(connectionString, "acme", "a", generation: 1);
        await InsertSessionAsync(connectionString, "acme", "b", generation: 1);

        var result = await CliRunner.RunAsync(["state-check", .. target, "--schema", "acme"]);

        result.ExitCode.ShouldBe(0, result.Combined);
        result.StandardOutput.ShouldContain("generation 1: 2 row(s), readable by this build");
        result.StandardOutput.ShouldNotContain("generation 99");

        (await CliRunner.RunAsync(["state-check", .. target])).ExitCode.ShouldBe(3);
    }

    private Task<string> NewDatabaseAsync()
        => NonDurableSqlServerDatabase.CreateAsync(fixture.ServerConnectionString, $"cli_{Guid.NewGuid():N}");

    private static Task InsertSessionAsync(string connectionString, string schema, string id, int generation)
        => ExecuteAsync(connectionString, $$"""
            INSERT INTO {{schema}}.sessions (id, tenant_id, agent_name, state, state_schema_version, state_maf_version, created_at, updated_at, version)
            VALUES (N'{{id}}', N'default', N'test-agent', N'{}', {{generation}}, N'1.18.0', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), 1);
            """);

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        return (int)(await command.ExecuteScalarAsync())!;
    }
}
