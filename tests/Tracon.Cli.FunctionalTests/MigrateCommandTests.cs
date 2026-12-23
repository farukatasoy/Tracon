using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Tracon.Cli.FunctionalTests.Infrastructure;

namespace Tracon.Cli.FunctionalTests;

/// <summary>
/// <c>tracon migrate</c> / <c>migrate status</c> against a real SQLite
/// file, without an application ever starting, and the refusals the command makes
/// before it opens a connection to any provider.
/// </summary>
/// <remarks>
/// The same commands against PostgreSQL and SQL Server run in the integration
/// projects of those providers, where a database server is available.
/// </remarks>
[Collection(nameof(CliTestGroup))]
public sealed class MigrateCommandTests
{
    [Fact]
    public async Task Migrate_applies_pending_migrations_to_an_empty_database()
    {
        var connectionString = NewSqliteConnectionString();

        var result = await CliRunner.RunAsync("migrate", "--provider", "sqlite", "--connection", connectionString);

        result.ExitCode.ShouldBe(0);
        CountOf(result.StandardOutput, "applied").ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Migrate_run_a_second_time_is_idempotent()
    {
        var connectionString = NewSqliteConnectionString();

        (await CliRunner.RunAsync("migrate", "--provider", "sqlite", "--connection", connectionString))
            .ExitCode.ShouldBe(0);

        var second = await CliRunner.RunAsync("migrate", "--provider", "sqlite", "--connection", connectionString);

        second.ExitCode.ShouldBe(0);
        CountOf(second.StandardOutput, "applied").ShouldBe(0);
    }

    [Fact]
    public async Task Status_reports_no_pending_migrations_and_writes_nothing()
    {
        var connectionString = NewSqliteConnectionString();
        var databasePath = ExtractDataSource(connectionString);

        (await CliRunner.RunAsync("migrate", "--provider", "sqlite", "--connection", connectionString))
            .ExitCode.ShouldBe(0);

        var beforeStatus = new FileInfo(databasePath).LastWriteTimeUtc;

        var status = await CliRunner.RunAsync("migrate", "status", "--provider", "sqlite", "--connection", connectionString);

        status.ExitCode.ShouldBe(0);
        CountOf(status.StandardOutput, "pending").ShouldBe(0);
        new FileInfo(databasePath).LastWriteTimeUtc.ShouldBe(beforeStatus);
    }

    [Fact]
    public async Task Status_before_any_migrate_lists_pending_names()
    {
        var connectionString = NewSqliteConnectionString();

        var status = await CliRunner.RunAsync("migrate", "status", "--provider", "sqlite", "--connection", connectionString);

        status.ExitCode.ShouldBe(0);
        CountOf(status.StandardOutput, "pending").ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task An_unknown_provider_name_fails_with_a_readable_error_and_writes_nothing()
    {
        var connectionString = NewSqliteConnectionString();

        var result = await CliRunner.RunAsync("migrate", "--provider", "no-such-provider", "--connection", connectionString);

        result.ExitCode.ShouldNotBe(0);
        result.Combined.ShouldContain("no-such-provider");
        File.Exists(ExtractDataSource(connectionString)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_missing_connection_string_fails_with_a_readable_error()
    {
        var result = await CliRunner.RunAsync("migrate", "--provider", "sqlite");

        result.ExitCode.ShouldBe(1);
        result.Combined.ShouldContain("--connection");
    }

    [Fact]
    public async Task A_table_prefix_names_every_object_the_command_creates()
    {
        var connectionString = NewSqliteConnectionString();

        var result = await CliRunner.RunAsync(
            "migrate", "--provider", "sqlite", "--connection", connectionString, "--table-prefix", "acme_", "--read-views");

        result.ExitCode.ShouldBe(0, result.Combined);

        var names = await ColumnAsync(connectionString, "SELECT name FROM sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite_%';");

        names.ShouldContain("acme___migrations", StringComparer.Ordinal);
        names.ShouldContain("acme_runs_v1", StringComparer.Ordinal);
        names.Where(static name => !name.StartsWith("acme_", StringComparison.Ordinal)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Read_views_are_listed_until_applied_and_applied_once()
    {
        var connectionString = NewSqliteConnectionString();

        (await CliRunner.RunAsync("migrate", "--provider", "sqlite", "--connection", connectionString))
            .ExitCode.ShouldBe(0);

        var status = await CliRunner.RunAsync(
            "migrate", "status", "--provider", "sqlite", "--connection", connectionString, "--read-views");

        status.ExitCode.ShouldBe(0, status.Combined);
        status.StandardOutput.ShouldContain("views:0001_read_views");

        var applied = await CliRunner.RunAsync(
            "migrate", "--provider", "sqlite", "--connection", connectionString, "--read-views");

        applied.ExitCode.ShouldBe(0, applied.Combined);
        CountOf(applied.StandardOutput, "applied").ShouldBe(CountOf(status.StandardOutput, "pending"));

        var again = await CliRunner.RunAsync(
            "migrate", "--provider", "sqlite", "--connection", connectionString, "--read-views");

        CountOf(again.StandardOutput, "applied").ShouldBe(0);
        again.StandardError.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("migrate")]
    [InlineData("migrate status")]
    public async Task An_applied_optional_set_without_its_option_is_named_in_one_warning_line(string command)
    {
        var connectionString = NewSqliteConnectionString();
        string[] args = [.. command.Split(' '), "--provider", "sqlite", "--connection", connectionString];

        (await CliRunner.RunAsync("migrate", "--provider", "sqlite", "--connection", connectionString))
            .ExitCode.ShouldBe(0);

        // Nothing optional was ever applied: there is nothing to say.
        (await CliRunner.RunAsync(args)).StandardError.ShouldBeEmpty();

        (await CliRunner.RunAsync("migrate", "--provider", "sqlite", "--connection", connectionString, "--read-views"))
            .ExitCode.ShouldBe(0);

        var result = await CliRunner.RunAsync(args);

        result.ExitCode.ShouldBe(0, result.Combined);

        var warning = result.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldHaveSingleItem();

        warning.ShouldContain("views");
        warning.ShouldContain("--read-views");
        warning.ShouldNotContain("--knowledge", Case.Sensitive);
    }

    [Theory]
    [InlineData("migrate", "postgres", "--knowledge", "--dimensions")]
    [InlineData("migrate status", "postgres", "--knowledge", "--dimensions")]
    [InlineData("migrate", "sqlserver", "--knowledge --dimensions 8", "--knowledge")]
    [InlineData("migrate", "sqlite", "--knowledge --dimensions 8", "--knowledge")]
    [InlineData("migrate status", "sqlite", "--knowledge", "--knowledge")]
    [InlineData("migrate", "postgres", "--dimensions 8", "--knowledge")]
    [InlineData("migrate", "postgres", "--knowledge --dimensions 0", "at least 1")]
    [InlineData("migrate", "postgres", "--knowledge --dimensions -8", "at least 1")]
    [InlineData("migrate", "postgres", "--knowledge --dimensions 3072", "at most 2000")]
    [InlineData("migrate status", "postgres", "--knowledge --dimensions 2001", "at most 2000")]
    [InlineData("migrate", "postgres", "--knowledge --dimensions many", "whole number")]
    [InlineData("migrate", "postgres", "--knowledge --dimensions", "--dimensions needs a value")]
    [InlineData("migrate", "postgres", "--schema Acme-1", "SchemaName")]
    [InlineData("migrate", "postgres", "--schema public", "'public'")]
    [InlineData("migrate", "sqlserver", "--schema dbo", "'dbo'")]
    [InlineData("migrate", "sqlserver", "--schema 1acme", "SchemaName")]
    [InlineData("migrate", "postgres", "--schema", "--schema needs a value")]
    [InlineData("migrate", "postgres", "--schema --read-views", "--schema needs a value")]
    [InlineData("migrate", "postgres", "--schema=acme", "--schema <value>")]
    [InlineData("migrate", "sqlite", "--schema acme", "--table-prefix")]
    [InlineData("migrate", "postgres", "--table-prefix acme_", "--table-prefix")]
    [InlineData("migrate", "sqlserver", "--table-prefix acme_", "--table-prefix")]
    [InlineData("migrate", "sqlite", "--table-prefix Bad-", "TablePrefix")]
    [InlineData("migrate", "sqlite", "--table-prefix", "--table-prefix needs a value")]
    [InlineData("state-check", "postgres", "--schema Acme-1", "SchemaName")]
    [InlineData("state-check", "sqlite", "--schema acme", "--table-prefix")]
    [InlineData("state-check", "sqlserver", "--table-prefix acme_", "--table-prefix")]
    [InlineData("migrate", "sqlite", "--table-prefx acme_", "Unknown option '--table-prefx'")]
    [InlineData("migrate", "sqlite", "--Table-Prefix acme_", "Unknown option '--Table-Prefix'")]
    [InlineData("migrate", "sqlite", "--readviews", "Unknown option '--readviews'")]
    [InlineData("migrate", "sqlite", "--table-prefix a_ --table-prefix b_", "'--table-prefix' is given more than once")]
    [InlineData("migrate", "postgres", "--provider postgres", "'--provider' is given more than once")]
    [InlineData("state-check", "sqlite", "--sample 1 --sample 2", "'--sample' is given more than once")]
    [InlineData("migrate", "sqlite", "--read-views --read-views", "'--read-views' is given more than once")]
    [InlineData("migrate --table-prefix acme_ status", "sqlite", "", "'status' goes right after 'migrate'")]
    [InlineData("migrate statu", "sqlite", "", "belongs to no option")]
    [InlineData("migrate", "sqlite", "--table-prefix acme_ extra", "belongs to no option")]
    [InlineData("migrate", "sqlite", "--read-views true", "--read-views takes no value")]
    [InlineData("migrate", "sqlite", "--read-views=true", "--read-views takes no value")]
    [InlineData("migrate", "postgres", "--json", "Unknown option '--json'")]
    [InlineData("migrate status", "sqlite", "--json", "Unknown option '--json'")]
    [InlineData("migrate", "sqlite", "--sample 1", "Unknown option '--sample'")]
    [InlineData("state-check", "sqlite", "--knowledge", "Unknown option '--knowledge'")]
    [InlineData("state-check", "postgres", "--read-views", "Unknown option '--read-views'")]
    [InlineData("state-check", "postgres", "--dimensions 8", "Unknown option '--dimensions'")]
    public async Task A_usage_error_is_reported_before_any_connection(string command, string provider, string options, string expected)
    {
        // A port that accepts: a command that tried to connect would leave a pending client behind.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var sqliteConnection = NewSqliteConnectionString();
        var connectionString = Unanswered(provider, listener) ?? sqliteConnection;

        var result = await CliRunner.RunAsync(
            [
                .. command.Split(' '), "--provider", provider, "--connection", connectionString,
                .. options.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            ]);

        result.ExitCode.ShouldBe(1, result.Combined);
        result.StandardError.ShouldContain(expected, Case.Sensitive);
        result.StandardOutput.ShouldBeEmpty();
        listener.Pending().ShouldBeFalse("the command opened a connection before it refused its arguments");
        File.Exists(ExtractDataSource(sqliteConnection)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task The_listener_that_proves_no_connection_does_see_a_command_that_connects(string provider)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var result = await CliRunner.RunAsync(
            "migrate", "status", "--provider", provider, "--connection", Unanswered(provider, listener)!);

        result.ExitCode.ShouldBe(2, result.Combined);
        listener.Pending().ShouldBeTrue();
    }

    /// <summary>
    /// The advice about optional sets read the ledger over a connection of its own and swallowed its failure, so a server that
    /// does not answer cost its connect timeout twice before the command said so. SQL Server is not a case: after a failed
    /// connection its driver refuses the next ones at once for a few seconds.
    /// </summary>
    [Fact]
    public async Task Migrate_against_a_server_that_does_not_answer_waits_for_one_connection_and_not_two()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var result = await CliRunner.RunAsync(
            "migrate", "--provider", "postgres", "--connection", Unanswered("postgres", listener)!);

        result.ExitCode.ShouldBe(2, result.Combined);
        result.StandardError.ShouldStartWith("Migration failed: ");

        var connections = 0;

        while (listener.Pending())
        {
            (await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken)).Dispose();
            connections++;
        }

        connections.ShouldBe(1);
    }

    [Theory]
    [InlineData("migrate", "--schema", "postgres", "Host=127.0.0.1;Password=canary-swapped-password")] // SYNTHETIC-CREDENTIAL: a canary that must not be echoed
    [InlineData("migrate", "--table-prefix", "sqlite", "Host=127.0.0.1;Password=canary-swapped-password")] // SYNTHETIC-CREDENTIAL: a canary that must not be echoed
    [InlineData("migrate", "--provider", null, "Host=127.0.0.1;Password=canary-swapped-password")] // SYNTHETIC-CREDENTIAL: a canary that must not be echoed
    [InlineData("migrate", "--provider", null, "postgres://canary:canary-swapped-password@127.0.0.1/canary")] // SYNTHETIC-CREDENTIAL: a canary that must not be echoed
    [InlineData("state-check", "--sample", "sqlite", "Host=127.0.0.1;Password=canary-swapped-password")] // SYNTHETIC-CREDENTIAL: a canary that must not be echoed
    public async Task A_connection_string_given_as_a_name_is_not_echoed(string command, string option, string? provider, string value)
    {
        // Two variables of a script, swapped. With no provider of its own, the case gives the string as the provider.
        string[] args = provider is null
            ? [command, option, value, "--connection", "acme"]
            : [command, "--provider", provider, "--connection", "acme", option, value];

        var result = await CliRunner.RunAsync(args);

        result.ExitCode.ShouldBe(1, result.Combined);
        result.Combined.ShouldNotContain("canary-swapped-password");
    }

    [Theory]
    [InlineData("--tabel-prefix=canary-argument-value")]
    [InlineData("--tabel-prefix canary-argument-value")]
    [InlineData("canary-argument-value")]
    [InlineData("-canary-argument-value")]
    [InlineData("--schema=canary-argument-value")]
    [InlineData("--read-views=canary-argument-value")]
    [InlineData("--read-views canary-argument-value")]
    public async Task A_refusal_names_the_option_and_never_its_value(string arguments)
    {
        var connectionString = NewSqliteConnectionString();

        var result = await CliRunner.RunAsync(
            ["migrate", "--provider", "sqlite", "--connection", connectionString, .. arguments.Split(' ')]);

        result.ExitCode.ShouldBe(1, result.Combined);
        result.Combined.ShouldNotContain("canary-argument-value");
        File.Exists(ExtractDataSource(connectionString)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("migrate", "--help")]
    [InlineData("migrate", "-h")]
    [InlineData("migrate status", "--help")]
    [InlineData("state-check", "--help")]
    public async Task Help_after_a_database_command_prints_the_usage_and_does_nothing(string command, string help)
    {
        var connectionString = NewSqliteConnectionString();

        var result = await CliRunner.RunAsync(
            [.. command.Split(' '), "--provider", "sqlite", "--connection", connectionString, help]);

        result.ExitCode.ShouldBe(0, result.Combined);
        result.StandardOutput.ShouldContain("Usage:");
        result.StandardError.ShouldBeEmpty();
        File.Exists(ExtractDataSource(connectionString)).ShouldBeFalse();
    }

    private static string? Unanswered(string provider, TcpListener listener)
    {
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);

        return provider switch
        {
            "postgres" => $"Host=127.0.0.1;Port={port};Database=none;Username=none;Timeout=1",
            "sqlserver" => $"Server=127.0.0.1,{port};Database=none;User Id=none;Password=none;TrustServerCertificate=true;Connect Timeout=1", // SYNTHETIC-CREDENTIAL: a port that never answers
            _ => null,
        };
    }

    private static async Task<List<string>> ColumnAsync(string connectionString, string sql)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        var values = new List<string>();

        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private static string NewSqliteConnectionString()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tracon-cli-tests-{Guid.NewGuid():N}.db");
        return $"Data Source={path}";
    }

    private static string ExtractDataSource(string connectionString) =>
        connectionString["Data Source=".Length..];

    /// <summary>
    /// Reads the <c>&lt;n&gt; applied</c> / <c>&lt;n&gt; pending</c> count out
    /// of the command's first line.
    /// </summary>
    /// <param name="output">The command's standard output.</param>
    /// <param name="noun">Either <c>applied</c> or <c>pending</c>.</param>
    /// <returns>The number reported.</returns>
    /// <remarks>
    /// 🚨 The number is PARSED, not string-matched. These assertions used to
    /// read <c>ShouldNotContain("0 applied")</c>, which passes only while the
    /// real count has no trailing zero: the migration set reaching 30 turned
    /// <c>"30 applied"</c> into a match for <c>"0 applied"</c> and failed a
    /// test that was describing correct behaviour. Any assertion about a
    /// COUNT compares numbers.
    /// </remarks>
    private static int CountOf(string output, string noun)
    {
        var match = Regex.Match(
            output,
            $@"(?m)^(?<count>\d+) {Regex.Escape(noun)}\b",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        match.Success.ShouldBeTrue($"the output has no '<n> {noun}' line: {output}");

        return int.Parse(match.Groups["count"].Value, CultureInfo.InvariantCulture);
    }

}
