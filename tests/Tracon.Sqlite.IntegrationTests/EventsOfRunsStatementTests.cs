using Tracon.Sqlite.IntegrationTests.Infrastructure;

namespace Tracon.Sqlite.IntegrationTests;

/// <summary>
/// The events of several runs are one statement: every run, type and custom type is a parameter of a single text, so a page of
/// runs costs one round trip and not one for each run.
/// </summary>
/// <remarks>The contract tests prove the answer; a store that read run by run would give the same answer, so the text is the test.</remarks>
public sealed class EventsOfRunsStatementTests(SqliteSchemaFixture schema) : IClassFixture<SqliteSchemaFixture>
{
    [Fact]
    public void Three_runs_and_both_filters_are_one_statement_with_a_parameter_for_each_value()
    {
        var runIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        var (sql, bind) = schema.Context.Runs.PrepareEventsOfRuns(new RunEventsQuery
        {
            RunIds = runIds,
            Types = [RunEventType.Custom],
            CustomTypes = ["contoso.summary", "contoso.other"],
        });

        sql.ShouldContain("e.run_id IN (@run_0, @run_1, @run_2)", Case.Sensitive);
        sql.ShouldContain("AND e.type IN (@type_0)", Case.Sensitive);
        sql.ShouldContain("AND e.custom_type IN (@custom_type_0, @custom_type_1)", Case.Sensitive);
        sql.ShouldNotContain("{{", Case.Sensitive, "every marker is replaced");
        sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length.ShouldBe(1);

        using var command = new Microsoft.Data.Sqlite.SqliteCommand();
        bind(command);

        command.Parameters.Count.ShouldBe(1 + runIds.Length + 1 + 2, "the tenant, the runs, the type and the custom types");
    }

    [Fact]
    public void Without_filters_the_statement_has_no_type_condition()
    {
        var (sql, _) = schema.Context.Runs.PrepareEventsOfRuns(new RunEventsQuery { RunIds = [Guid.NewGuid()] });

        sql.ShouldContain("e.run_id IN (@run_0)", Case.Sensitive);
        sql.ShouldNotContain("e.type IN", Case.Sensitive);
        sql.ShouldNotContain("e.custom_type IN", Case.Sensitive);
        sql.ShouldNotContain("{{", Case.Sensitive);
    }

    [Fact]
    public void The_sql_store_reads_with_its_own_statement_and_not_with_the_default_one_read_per_run()
    {
        // Without its own method the store would fall back on the interface's default, one ReadEventsAsync per run, and every
        // answer would still be right; only the declaring type tells the two apart.
        var method = typeof(SqlRunStore).GetMethod(
            nameof(IRunStore.ReadEventsOfRunsAsync),
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
            [typeof(RunEventsQuery), typeof(CancellationToken)]);

        method.ShouldNotBeNull().DeclaringType.ShouldBe(typeof(SqlRunStore));
    }
}
