using System.Globalization;
using System.Text.Json;
using Tracon.SqlServer.IntegrationTests.Infrastructure;
using Tracon.Testing.Contracts.Storage;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// A read, a write and a data subject request of one tenant never reach the rows of a tenant whose name only looks the same
/// to the database.
/// </summary>
/// <remarks>
/// <para>
/// The default collation of a SQL Server database ignores case and width, so <c>tenant_id = @tenant_id</c> is true for
/// <c>acme</c> and for the same name written with a full-width <c>a</c>. The parameter is always canonical; the danger is the
/// stored row. No store writes such a name (the tenant alphabet is closed), but a row from an earlier release, from a hand-run
/// script or from a consumer's own store can hold one, and the start-up guard only sees the rows that exist when the host
/// starts. The rows are written here with raw SQL for that reason.
/// </para>
/// <para>
/// Each case stands for a class of statement: a keyed read, a list and an aggregate, a two-statement upsert, a write guarded
/// by <c>(@tenant_id IS NULL OR …)</c>, and the export and erasure of a data subject with their subquery targets.
/// </para>
/// </remarks>
public sealed class LookAlikeTenantIsolationTests(SqlServerSchemaFixture schema) : IClassFixture<SqlServerSchemaFixture>
{
    // The first letter is U+FF41, the full-width "a". The default collation compares it equal to the ASCII "a".
    private const string LookAlike = "ａcme";

    private const string Tenant = "acme";

    private const string EmptyJson = "{}";

    [Fact]
    public async Task A_session_of_a_look_alike_tenant_is_not_read()
    {
        var context = await schema.ResetAsync(tenantId: Tenant);
        await SeedSessionAsync(context, "theirs", LookAlike);

        (await context.Sessions.GetAsync("theirs")).ShouldBeNull("the session belongs to another tenant");
    }

    [Fact]
    public async Task A_row_an_earlier_release_stored_in_capitals_is_still_read_by_its_tenant()
    {
        // A tenant is the same tenant in any letter case. The check that keeps a look-alike out must not also keep out the row
        // of the tenant itself that was written before the identifier was folded to lower case.
        var context = await schema.ResetAsync(tenantId: Tenant);
        await SeedSessionAsync(context, "ours", "ACME");

        (await context.Sessions.GetAsync("ours")).ShouldNotBeNull();
    }

    [Fact]
    public async Task The_run_list_and_the_quota_usage_of_a_tenant_leave_out_the_look_alike_rows()
    {
        var context = await schema.ResetAsync(tenantId: Tenant);
        var own = await SeedRunAsync(context, Tenant);
        var other = await SeedRunAsync(context, LookAlike);

        var runs = await context.Runs.QueryRunsAsync(new RunQuery { TenantId = Tenant, Take = 50 });

        runs.Select(static run => run.Id).ShouldBe([own], "the run list holds the tenant's own run only");
        (await context.Runs.GetRunAsync(other)).ShouldBeNull("a run of another tenant is not read");

        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        await context.ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            INSERT INTO [{context.SchemaName}].quota_usage (tenant_id, agent_name, period, period_start, runs, tokens, cost, updated_at)
            VALUES (N'{Tenant}', N'ours', 0, '{day:yyyy-MM-dd}', 1, 10, 0, SYSDATETIMEOFFSET()),
                   (N'{LookAlike}', N'theirs', 0, '{day:yyyy-MM-dd}', 5, 50, 0, SYSDATETIMEOFFSET());
            """));

        var usage = await context.Quotas.GetUsageAsync(new QuotaUsageQuery { TenantId = Tenant });

        usage.Select(static row => row.AgentName).ShouldBe(["ours"], "the usage of another tenant is not counted");
    }

    [Fact]
    public async Task A_save_of_a_session_fails_rather_than_write_over_the_look_alike_row_with_the_same_id()
    {
        // The key of a session is (tenant_id, id) and the collation calls the two keys equal: the update finds no row of the
        // tenant, and the insert that follows meets the other tenant's key. The write fails; it does not change that row.
        var context = await schema.ResetAsync(tenantId: Tenant);
        await SeedSessionAsync(context, "shared", LookAlike, state: """{"owner":"look-alike"}""");

        var failure = await Should.ThrowAsync<TraconException>(
            async () => await context.Sessions.SaveAsync(TestData.Session("shared")));

        failure.InnerException.ShouldNotBeNull();
        context.StoreContext.Dialect.IsUniqueViolation(failure.InnerException).ShouldBeTrue(
            $"the caller sees a TraconException wrapping the duplicate key, not a raw provider error; it saw {failure.InnerException.GetType().Name}: {failure.InnerException.Message}");

        (await SessionStateAsync(context, "shared", LookAlike)).ShouldBe("""{"owner":"look-alike"}""");
    }

    [Fact]
    public async Task A_start_of_a_run_does_not_take_over_the_look_alike_tenant_run_with_the_same_id()
    {
        var context = await schema.ResetAsync(tenantId: Tenant);
        var theirs = await SeedRunAsync(context, LookAlike, status: (int)RunStatus.Running);

        await Should.ThrowAsync<TraconException>(async () => await context.Runs.StartRunAsync(TestData.Run(theirs)));

        (await RunTenantAsync(context, theirs)).ShouldBe(LookAlike, "the row keeps its tenant");
    }

    [Fact]
    public async Task An_event_for_a_run_of_the_look_alike_tenant_is_not_written()
    {
        // The event insert is guarded by EXISTS (… (@tenant_id IS NULL OR r.tenant_id = @tenant_id)).
        var context = await schema.ResetAsync(tenantId: Tenant);
        var theirs = await SeedRunAsync(context, LookAlike, status: (int)RunStatus.Running);

        // The writer is told: the run it expected is not the tenant's.
        await Should.ThrowAsync<TraconException>(
            async () => await context.Runs.AppendEventAsync(TestData.Event(theirs, 0) with { TenantId = Tenant }));
        await Should.ThrowAsync<TraconException>(
            async () => await context.Runs.AppendEventsAsync([TestData.Event(theirs, 1) with { TenantId = Tenant }]));

        (await context.ScalarAsync<int>(string.Create(
            CultureInfo.InvariantCulture,
            $"SELECT COUNT(*) FROM [{context.SchemaName}].run_events WHERE run_id = '{theirs}';"))).ShouldBe(0);
    }

    [Fact]
    public async Task An_export_and_an_erasure_for_a_tenant_leave_out_the_look_alike_rows()
    {
        // Every request names the other tenant's session and run as well as the tenant's own: the tenant predicate is the only
        // thing that keeps them apart. The promoted case and the batch item sit under a suite and a job of the other tenant,
        // reached through a subquery; the stored response is reached through an EXISTS on its session.
        var context = await schema.ResetAsync(tenantId: Tenant);
        await SeedSessionAsync(context, "ours", Tenant);
        var ownRun = await SeedRunAsync(context, Tenant, sessionId: "ours");
        await SeedSessionAsync(context, "theirs", LookAlike);
        var otherRun = await SeedRunAsync(context, LookAlike, sessionId: "theirs");

        var suite = await SeedSuiteAsync(context, LookAlike);
        var promotedCase = await SeedEvalCaseAsync(context, suite, otherRun);
        var job = await SeedJobAsync(context, LookAlike);
        await SeedJobItemAsync(context, job, otherRun);
        var response = await SeedResponseAsync(context, "theirs");

        var scope = new DataSubjectScope
        {
            SessionIds = ["ours", "theirs"],
            RunIds = [ownRun, otherRun],
            ConversationIds = [],
        };

        var export = await context.DataSubjects.ExportAsync(Tenant, scope);

        using (var document = JsonDocument.Parse(export.Json))
        {
            var root = document.RootElement;
            root.GetProperty("sessions").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString().ShouldBe("ours");
            root.GetProperty("runs").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString().ShouldBe(ownRun.ToString(), StringCompareShould.IgnoreCase);
            root.GetProperty("eval_cases").GetArrayLength().ShouldBe(0);
            root.GetProperty("job_items").GetArrayLength().ShouldBe(0);
            root.GetProperty("responses").GetArrayLength().ShouldBe(0);
        }

        await context.DataSubjects.EraseAsync(Tenant, scope, static (_, _) => ValueTask.CompletedTask);

        (await CountAsync(context, "sessions", "id = N'ours'")).ShouldBe(0, "the tenant's own session is erased");
        (await CountAsync(context, "runs", $"id = '{ownRun}'")).ShouldBe(0, "the tenant's own run is erased");
        (await CountAsync(context, "sessions", "id = N'theirs'")).ShouldBe(1, "the other tenant's session stays");
        (await CountAsync(context, "runs", $"id = '{otherRun}'")).ShouldBe(1, "the other tenant's run stays");
        (await CountAsync(context, "eval_cases", $"id = '{promotedCase}'")).ShouldBe(1, "a case under the other tenant's suite stays");
        (await CountAsync(context, "job_items", $"job_id = '{job}'")).ShouldBe(1, "an item of the other tenant's job stays");
        (await CountAsync(context, "responses", $"id = '{response}'")).ShouldBe(1, "a response of the other tenant's session stays");
    }

    private static async Task SeedSessionAsync(SqlServerTestContext context, string id, string tenantId, string state = EmptyJson)
        => await context.ExecuteAsync($"""
            INSERT INTO [{context.SchemaName}].sessions (id, tenant_id, agent_name, state, state_schema_version, created_at, updated_at)
            VALUES (N'{id}', N'{tenantId}', N'support', N'{state}', 1, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());
            """);

    private static async Task<string?> SessionStateAsync(SqlServerTestContext context, string id, string tenantId)
        => await context.ScalarAsync<string>($"""
            SELECT state FROM [{context.SchemaName}].sessions
             WHERE id = N'{id}' AND tenant_id COLLATE Latin1_General_BIN2 = N'{tenantId}' COLLATE Latin1_General_BIN2;
            """);

    private static async Task<Guid> SeedRunAsync(
        SqlServerTestContext context,
        string tenantId,
        int status = (int)RunStatus.Completed,
        string? sessionId = null)
    {
        var id = Guid.NewGuid();
        var session = sessionId is null ? "NULL" : $"N'{sessionId}'";

        await context.ExecuteAsync($"""
            INSERT INTO [{context.SchemaName}].runs (id, tenant_id, agent_name, status, started_at, is_streaming, event_count, session_id)
            VALUES ('{id}', N'{tenantId}', N'support', {status}, SYSDATETIMEOFFSET(), 0, 0, {session});
            """);

        return id;
    }

    private static async Task<string?> RunTenantAsync(SqlServerTestContext context, Guid id)
        => await context.ScalarAsync<string>($"SELECT tenant_id FROM [{context.SchemaName}].runs WHERE id = '{id}';");

    private static async Task<Guid> SeedSuiteAsync(SqlServerTestContext context, string tenantId)
    {
        var id = Guid.NewGuid();

        await context.ExecuteAsync($"""
            INSERT INTO [{context.SchemaName}].eval_suites (id, tenant_id, name, agent_name, checks, created_at, updated_at)
            VALUES ('{id}', N'{tenantId}', N'suite-{id:N}', N'support', N'[]', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());
            """);

        return id;
    }

    private static async Task<Guid> SeedEvalCaseAsync(SqlServerTestContext context, Guid suiteId, Guid sourceRunId)
    {
        var id = Guid.NewGuid();

        await context.ExecuteAsync($"""
            INSERT INTO [{context.SchemaName}].eval_cases (id, suite_id, seq, query, source_run_id)
            VALUES ('{id}', '{suiteId}', 0, N'promoted-words', '{sourceRunId}');
            """);

        return id;
    }

    private static async Task<Guid> SeedJobAsync(SqlServerTestContext context, string tenantId)
    {
        var job = await context.Jobs.EnqueueAsync(TestData.Job(), ["item-words"]);

        await context.ExecuteAsync($"UPDATE [{context.SchemaName}].jobs SET tenant_id = N'{tenantId}' WHERE id = '{job.Id}';");

        return job.Id;
    }

    private static async Task SeedJobItemAsync(SqlServerTestContext context, Guid jobId, Guid runId)
        => await context.ExecuteAsync($"UPDATE [{context.SchemaName}].job_items SET run_id = '{runId}' WHERE job_id = '{jobId}';");

    private static async Task<Guid> SeedResponseAsync(SqlServerTestContext context, string sessionId)
    {
        var id = Guid.NewGuid();

        await context.ExecuteAsync($"""
            INSERT INTO [{context.SchemaName}].responses (id, session_id, payload, created_at)
            VALUES ('{id}', N'{sessionId}', N'{EmptyJson}', SYSDATETIMEOFFSET());
            """);

        return id;
    }

    private static async Task<int> CountAsync(SqlServerTestContext context, string table, string where)
        => await context.ScalarAsync<int>($"SELECT COUNT(*) FROM [{context.SchemaName}].{table} WHERE {where};");
}
