using System.Text;
using Npgsql;
using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// The label conditions of the run list are written so that the GIN index on <c>runs.labels</c> answers them: the plan
/// of the statement the store really sends reads <c>runs_labels_idx</c>.
/// </summary>
/// <remarks>
/// <para>
/// 🚨 A result test cannot see this. A condition written as <c>labels-&gt;&gt;'k' IN (...)</c> or as the function
/// <c>jsonb_exists(labels, 'k')</c> returns the same rows and reads the whole table, and the contract tests stay green.
/// Only the plan shows it, so the plan is the test.
/// </para>
/// <para>
/// The table holds 30 000 runs: one label with a different value on every run (<c>contentId</c>), one with 50 values
/// (<c>team</c>), 100 runs that carry a key no other run has (<c>special</c>) and 100 failed runs with an error class. The table
/// is vacuumed and analyzed before the plans are read. Set <c>TRACON_RUN_PLAN_DIR</c> to write each plan to a file in that directory.
/// </para>
/// </remarks>
public sealed class PostgresRunQueryPlanTests(PostgresRunQueryPlanTests.PlanData data) : IClassFixture<PostgresRunQueryPlanTests.PlanData>
{
    private const string Tenant = "tenant-plan";
    private const string PlanDirectoryVariable = "TRACON_RUN_PLAN_DIR";
    private const string Index = "runs_labels_idx";

    private PostgresTestContext Context => data.Context;

    [Fact]
    public async Task A_label_key_with_one_value_reads_the_index()
    {
        var plan = await ExplainRunListAsync(
            new RunQuery { TenantId = Tenant, Labels = [new RunLabelFilter { Key = "contentId", Values = ["c-123"] }] },
            "one-value");

        plan.ShouldContain($"Bitmap Index Scan on {Index}", Case.Sensitive, plan);
    }

    [Fact]
    public async Task Several_values_of_one_key_read_the_index_once_for_each_alternative()
    {
        var plan = await ExplainRunListAsync(
            new RunQuery
            {
                TenantId = Tenant,
                Statuses = [RunStatus.Queued, RunStatus.Running, RunStatus.Failed],
                Labels = [new RunLabelFilter { Key = "contentId", Values = ["c-1", "c-2", "c-3", "c-4"] }],
            },
            "four-values");

        plan.ShouldContain($"Bitmap Index Scan on {Index}", Case.Sensitive, plan);
        plan.ShouldContain("BitmapOr", Case.Sensitive, plan);
    }

    [Fact]
    public async Task Two_label_filters_combined_with_and_read_the_index()
    {
        var plan = await ExplainRunListAsync(
            new RunQuery
            {
                TenantId = Tenant,
                Labels =
                [
                    new RunLabelFilter { Key = "contentId", Values = ["c-77", "c-78"] },
                    new RunLabelFilter { Key = "team", Values = ["team-27", "team-28"] },
                ],
            },
            "two-filters");

        plan.ShouldContain($"Bitmap Index Scan on {Index}", Case.Sensitive, plan);
    }

    [Fact]
    public async Task A_key_on_its_own_reads_the_index_when_few_runs_carry_it()
    {
        var plan = await ExplainRunListAsync(
            new RunQuery { TenantId = Tenant, Labels = [new RunLabelFilter { Key = "special" }] },
            "key-only");

        plan.ShouldContain($"Bitmap Index Scan on {Index}", Case.Sensitive, plan);
    }

    [Fact]
    public async Task The_newest_run_of_each_value_narrows_the_rows_with_the_index_before_it_sorts()
    {
        var plan = await ExplainLatestAsync(
            new LatestRunQuery
            {
                TenantId = Tenant,
                LabelKey = "contentId",
                LabelValues = ["c-1", "c-2", "c-3", "c-4"],
                LatestStatuses = [RunStatus.Failed],
            },
            "latest-values");

        plan.ShouldContain($"Bitmap Index Scan on {Index}", Case.Sensitive, plan);
    }

    [Fact]
    public async Task The_newest_run_of_every_value_of_a_rare_key_reads_the_index()
    {
        var plan = await ExplainLatestAsync(new LatestRunQuery { TenantId = Tenant, LabelKey = "special" }, "latest-key-only");

        plan.ShouldContain($"Bitmap Index Scan on {Index}", Case.Sensitive, plan);
    }

    [Fact]
    public async Task A_named_error_class_reads_the_partial_index_on_the_class()
    {
        var plan = await ExplainRunListAsync(
            new RunQuery { TenantId = Tenant, ErrorClass = RunErrorClass.ProviderError },
            "error-class");

        plan.ShouldContain("runs_error_class_idx", Case.Sensitive, plan);
    }

    [Fact]
    public async Task The_forms_that_return_the_same_rows_but_leave_the_index_unused()
    {
        // The evidence behind the rule in PostgresDialect.LabelFilterCondition: the extraction and the function form are
        // not operators of the index, so the planner reads the table for them.
        var extraction = await ExplainRawAsync(
            "SELECT id FROM {runs} WHERE tenant_id = '" + Tenant + "' AND labels->>'contentId' IN ('c-1', 'c-2')",
            "extraction-form");

        var function = await ExplainRawAsync(
            "SELECT id FROM {runs} WHERE tenant_id = '" + Tenant + "' AND jsonb_exists(labels, 'special')",
            "function-form");

        extraction.ShouldNotContain(Index, Case.Sensitive, extraction);
        function.ShouldNotContain(Index, Case.Sensitive, function);
    }

    private async Task<string> ExplainRunListAsync(RunQuery query, string name)
    {
        var (sql, bind) = Context.Runs.PrepareRunList(query);

        return await ExplainAsync(sql, bind, name);
    }

    private async Task<string> ExplainLatestAsync(LatestRunQuery query, string name)
    {
        var (sql, bind) = Context.Runs.PrepareLatestRuns(query);

        return await ExplainAsync(sql, bind, name);
    }

    private Task<string> ExplainRawAsync(string sql, string name)
        => ExplainAsync(sql.Replace("{runs}", $"{Context.SchemaName}.runs", StringComparison.Ordinal), static _ => { }, name);

    private async Task<string> ExplainAsync(string sql, Action<System.Data.Common.DbCommand> bind, string name)
    {
        await using var connection = await Context.DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();

        command.CommandText = "EXPLAIN " + sql;
        bind(command);

        var plan = new StringBuilder();

        await using (var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                plan.AppendLine(reader.GetString(0));
            }
        }

        var text = plan.ToString();

        if (Environment.GetEnvironmentVariable(PlanDirectoryVariable) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(
                Path.Combine(directory, name + ".txt"),
                text,
                TestContext.Current.CancellationToken);
        }

        return text;
    }

    /// <summary>The schema and the 30 000 runs every test in the class reads plans of; made once for the class.</summary>
    /// <param name="container">The running PostgreSQL container.</param>
    public sealed class PlanData(PostgresFixture container) : IAsyncLifetime
    {
        /// <summary>Gets the context of the schema the runs are in.</summary>
        internal PostgresTestContext Context { get; private set; } = null!;

        /// <inheritdoc />
        public async ValueTask InitializeAsync()
        {
            Context = await PostgresTestContext.CreateAsync(container);

            var table = $"{Context.SchemaName}.runs";

            await using var connection = await Context.DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);

            await using (var insert = connection.CreateCommand())
            {
                insert.CommandText = $"""
                    INSERT INTO {table} (id, tenant_id, agent_name, status, started_at, is_streaming, labels)
                    SELECT md5(random()::text || clock_timestamp()::text || g)::uuid, '{Tenant}', 'plan-agent', 1, now() - (g || ' seconds')::interval, false,
                           jsonb_build_object('contentId', 'c-' || g, 'team', 'team-' || (g % 50))
                    FROM generate_series(1, 30000) AS g;

                    INSERT INTO {table} (id, tenant_id, agent_name, status, started_at, is_streaming, labels)
                    SELECT md5(random()::text || clock_timestamp()::text || g)::uuid, '{Tenant}', 'plan-agent', 2, now() - (g || ' seconds')::interval, false,
                           jsonb_build_object('special', 'yes')
                    FROM generate_series(1, 100) AS g;

                    INSERT INTO {table} (id, tenant_id, agent_name, status, started_at, is_streaming, error_type, error_class)
                    SELECT md5(random()::text || clock_timestamp()::text || g)::uuid, '{Tenant}', 'plan-agent', 2, now() - (g || ' minutes')::interval, false,
                           'upstream_error', 1
                    FROM generate_series(1, 100) AS g;
                    """;

                await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            // 🚨 VACUUM, not only ANALYZE. A GIN index keeps new entries in a pending list until a vacuum flushes it, and
            // the planner adds the cost of reading that list to every scan: right after a bulk load the index looks about
            // seventy times dearer than the table (measured), and the plan is a sequential scan whatever the condition
            // looks like. A live table is vacuumed by autovacuum; the test has to do what it does.
            await using var vacuum = connection.CreateCommand();
            vacuum.CommandText = $"VACUUM (ANALYZE) {table};";
            await vacuum.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Context is not null)
            {
                await Context.DisposeAsync();
            }
        }
    }
}
