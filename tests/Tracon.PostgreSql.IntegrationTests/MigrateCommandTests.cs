using Npgsql;
using Tracon.Cli.Commands;
using Tracon.Cli.FunctionalTests.Infrastructure;
using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// <c>tracon migrate</c>, <c>migrate status</c> and <c>state-check</c> with the settings a host gives
/// <c>UsePostgreSql</c>: the optional migration sets, the schema name and the embedding dimensions.
/// </summary>
/// <remarks>
/// Every case has a database of its own, so that "no <c>tracon</c> schema" and "no <c>vector</c> extension" say something
/// about the command and not about the cases that ran before it.
/// </remarks>
[Collection(nameof(CliTestGroup))]
public sealed class MigrateCommandTests(PostgresFixture fixture)
{
    private const string PasswordStem = "canary-restricted-role-password";

    [Fact]
    public async Task Knowledge_and_read_views_apply_the_three_sets_to_an_empty_database_once()
    {
        await using var database = await CliDatabase.CreateAsync(fixture);
        string[] args = ["migrate", .. database.Arguments, "--knowledge", "--dimensions", "8", "--read-views"];

        var first = await CliRunner.RunAsync(args);

        first.ExitCode.ShouldBe(0, first.Combined);
        var applied = await database.LedgerAsync("tracon");
        first.StandardOutput.Trim().ShouldBe($"{applied.Count} applied");
        applied.Select(static row => row.Set).Distinct(StringComparer.Ordinal).ShouldBe(["core", "knowledge", "views"], ignoreOrder: true);
        (await database.ScalarAsync<int>(
            "SELECT atttypmod FROM pg_attribute WHERE attrelid = 'tracon.document_embeddings'::regclass AND attname = 'embedding';"))
            .ShouldBe(8);
        (await database.ExistsAsync("tracon.runs_v1")).ShouldBeTrue();

        var second = await CliRunner.RunAsync(args);

        second.ExitCode.ShouldBe(0, second.Combined);
        second.StandardOutput.Trim().ShouldBe("0 applied");
        second.StandardError.ShouldBeEmpty();
    }

    [Fact]
    public async Task Status_lists_the_knowledge_migrations_of_a_core_only_database_and_writes_nothing()
    {
        await using var database = await CliDatabase.CreateAsync(fixture);
        (await CliRunner.RunAsync(["migrate", .. database.Arguments])).ExitCode.ShouldBe(0);
        var before = await database.LedgerAsync("tracon");

        var status = await CliRunner.RunAsync(
            ["migrate", "status", .. database.Arguments, "--knowledge", "--dimensions", "8"]);

        status.ExitCode.ShouldBe(0, status.Combined);
        status.StandardOutput.ReplaceLineEndings("\n").TrimEnd()
            .ShouldBe("2 pending\nknowledge:0001_vector\nknowledge:0002_keyword_search");
        (await database.LedgerAsync("tracon")).ShouldBe(before);
        (await database.ExistsAsync("tracon.document_embeddings")).ShouldBeFalse();
        (await database.ScalarAsync<long>("SELECT count(*) FROM pg_extension WHERE extname = 'vector';")).ShouldBe(0);
    }

    [Fact]
    public async Task A_custom_schema_is_created_and_the_default_one_is_not()
    {
        await using var database = await CliDatabase.CreateAsync(fixture);

        var result = await CliRunner.RunAsync(
            ["migrate", .. database.Arguments, "--schema", "acme", "--knowledge", "--dimensions", "8", "--read-views"]);

        result.ExitCode.ShouldBe(0, result.Combined);
        (await database.ExistsAsync("acme.document_embeddings")).ShouldBeTrue();
        (await database.ExistsAsync("acme.runs_v1")).ShouldBeTrue();
        (await database.ScalarAsync<long>("SELECT count(*) FROM pg_namespace WHERE nspname = 'tracon';")).ShouldBe(0);
    }

    [Theory]
    [InlineData("migrate")]
    [InlineData("migrate status")]
    public async Task A_column_of_another_dimension_is_refused_before_anything_is_written(string command)
    {
        await using var database = await CliDatabase.CreateAsync(fixture);
        (await CliRunner.RunAsync(["migrate", .. database.Arguments, "--schema", "acme", "--knowledge", "--dimensions", "8"]))
            .ExitCode.ShouldBe(0);
        var before = await database.LedgerAsync("acme");

        // The read views are still pending, so "nothing written" has something that could have been written.
        var result = await CliRunner.RunAsync(
            [.. command.Split(' '), .. database.Arguments, "--schema", "acme", "--knowledge", "--dimensions", "16", "--read-views"]);

        result.ExitCode.ShouldBe(2, result.Combined);
        result.StandardOutput.ShouldBeEmpty();
        result.StandardError.ShouldContain("acme.document_embeddings.embedding has 8 dimensions");
        result.StandardError.ShouldContain("--dimensions is 16");
        (await database.LedgerAsync("acme")).ShouldBe(before);
        (await database.ExistsAsync("acme.runs_v1")).ShouldBeFalse();
    }

    [Fact]
    public async Task A_column_another_run_creates_after_the_check_is_refused_after_the_migrations()
    {
        await using var database = await CliDatabase.CreateAsync(fixture);
        string[] args = [.. database.Arguments, "--knowledge", "--dimensions", "16"];
        CliResult? other = null;

        // The other run gets in after this one found no column and before it takes the migration lock.
        var result = await CliRunner.RunAsync(() => MigrateCommand.RunAsync(
            args,
            TestContext.Current.CancellationToken,
            async _ => other = await CliRunner.RunAsync(["migrate", .. database.Arguments, "--knowledge", "--dimensions", "8"])));

        other.ShouldNotBeNull().ExitCode.ShouldBe(0, other.Combined);
        result.ExitCode.ShouldBe(2, result.Combined);
        result.StandardOutput.Trim().ShouldBe("0 applied");
        result.StandardError.ShouldContain("tracon.document_embeddings.embedding has 8 dimensions");
        result.StandardError.ShouldContain("--dimensions is 16");
        result.StandardError.ShouldNotContain("Nothing was written");
    }

    [Fact]
    public async Task An_applied_optional_set_without_its_option_is_named_in_one_warning_line()
    {
        await using var database = await CliDatabase.CreateAsync(fixture);
        (await CliRunner.RunAsync(["migrate", .. database.Arguments, "--knowledge", "--dimensions", "8", "--read-views"]))
            .ExitCode.ShouldBe(0);

        var result = await CliRunner.RunAsync(["migrate", "status", .. database.Arguments]);

        result.ExitCode.ShouldBe(0, result.Combined);
        result.StandardOutput.Trim().ShouldBe("0 pending");

        var warning = result.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldHaveSingleItem();

        warning.ShouldContain("'knowledge'");
        warning.ShouldContain("'views'");
        warning.ShouldContain("--knowledge --dimensions <n>");
        warning.ShouldContain("--read-views");
    }

    [Fact]
    public async Task A_role_that_may_not_create_the_extension_gets_a_readable_error_and_keeps_the_core_set()
    {
        await using var database = await CliDatabase.CreateAsync(fixture);
        var role = $"limited_{Guid.NewGuid():N}";
        var password = $"{PasswordStem}-9c41";

        // The role may create Tracon's schema, and nothing that needs a superuser.
        await database.ExecuteAsync($"CREATE ROLE {role} LOGIN PASSWORD '{password}';");
        await database.ExecuteAsync($"GRANT CREATE ON DATABASE {database.Name} TO {role};");

        var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Username = role,
            Password = password,
        }.ConnectionString;

        var result = await CliRunner.RunAsync(
            "migrate", "--provider", "postgres", "--connection", connectionString, "--knowledge", "--dimensions", "8");

        result.ExitCode.ShouldBe(2, result.Combined);
        result.StandardError.ShouldContain("Migration failed:");
        result.StandardError.ShouldContain("0001_vector");
        result.StandardError.ShouldContain("permission denied");
        result.StandardError.ShouldNotContain("   at ", Case.Sensitive);
        result.Combined.ShouldNotContain(PasswordStem);
        result.Combined.ShouldNotContain("Password=", Case.Insensitive);

        var applied = await database.LedgerAsync("tracon");
        applied.ShouldNotBeEmpty();
        applied.ShouldAllBe(static row => row.Set == "core");
        (await database.ExistsAsync("tracon.runs")).ShouldBeTrue();
    }

    [Fact]
    public async Task A_size_the_vector_index_refuses_is_an_argument_error_and_nothing_is_written()
    {
        // The application's own rule, which the tool reads: the core set used to be applied first, and the vector migration
        // then failed with the database's words. That the database draws the line here is pinned in OptionalMigrationSetTests.
        await using var database = await CliDatabase.CreateAsync(fixture);

        var result = await CliRunner.RunAsync(["migrate", .. database.Arguments, "--knowledge", "--dimensions", "3000"]);

        result.ExitCode.ShouldBe(1, result.Combined);
        result.StandardError.ShouldContain("TraconKnowledgeOptions.Dimensions must be at most 2000", Case.Sensitive);
        (await database.ExistsAsync("tracon.runs")).ShouldBeFalse();
    }

    [Fact]
    public async Task A_migration_that_ends_the_session_fails_with_the_database_reason()
    {
        // Npgsql closes the connection on a fatal error, and on some internal errors too (the refusal of a vector index is
        // one on the oldest server images). The rollback and the lock release that follow must not replace the reason.
        await using var database = await CliDatabase.CreateAsync(fixture);
        await database.ExecuteAsync("""
            CREATE FUNCTION public.end_session() RETURNS event_trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_terminate_backend(pg_backend_pid());
            END $$;
            CREATE EVENT TRIGGER end_session ON ddl_command_start WHEN TAG IN ('CREATE INDEX') EXECUTE PROCEDURE public.end_session();
            """);

        var result = await CliRunner.RunAsync(["migrate", .. database.Arguments]);

        result.ExitCode.ShouldBe(2, result.Combined);
        result.StandardError.ShouldContain("Migration failed:");
        result.StandardError.ShouldContain("0001_initial");
        result.StandardError.ShouldContain("57P01");
    }

    [Fact]
    public async Task State_check_reads_the_rows_of_the_schema_it_is_given()
    {
        // Two installations in one database: the default schema holds a row this build cannot read, "acme" holds two it can.
        await using var database = await CliDatabase.CreateAsync(fixture);
        (await CliRunner.RunAsync(["migrate", .. database.Arguments])).ExitCode.ShouldBe(0);
        (await CliRunner.RunAsync(["migrate", .. database.Arguments, "--schema", "acme"])).ExitCode.ShouldBe(0);
        await database.InsertSessionAsync("tracon", "future", generation: 99);
        await database.InsertSessionAsync("acme", "a", generation: 1);
        await database.InsertSessionAsync("acme", "b", generation: 1);

        var result = await CliRunner.RunAsync(["state-check", .. database.Arguments, "--schema", "acme"]);

        result.ExitCode.ShouldBe(0, result.Combined);
        result.StandardOutput.ShouldContain("generation 1: 2 row(s), readable by this build");
        result.StandardOutput.ShouldNotContain("generation 99");

        (await CliRunner.RunAsync(["state-check", .. database.Arguments])).ExitCode.ShouldBe(3);
    }
}
