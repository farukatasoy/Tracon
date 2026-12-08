using Tracon.SqlServer.IntegrationTests.Infrastructure;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// The limit the SQL Server store refuses a longer id at, and the limit the workflow engine refuses a longer port name at,
/// are the width of the columns that hold the ids.
/// </summary>
/// <remarks>
/// The ids are handed back to Microsoft Agent Framework (an approval decision, a workflow answer, a resume from a
/// checkpoint), so the store refuses one over the width and never shortens it. The width lives in a migration, the limit in
/// one constant that the dialect and the port check both read; this reads the migrated schema, so a migration that changes
/// the width without the constant fails here and not in a production write that is refused below the real width or fails
/// above it.
/// </remarks>
public sealed class ExternalKeyWidthTests(SqlServerSchemaFixture schema) : IClassFixture<SqlServerSchemaFixture>
{
    [Fact]
    public async Task The_dialects_limit_is_the_width_of_every_column_that_holds_an_id_handed_back_to_the_framework()
    {
        var context = await schema.ResetAsync(tenantId: "default");

        var widths = await context.CatalogScalarAsync<string>(
            "SELECT STRING_AGG(CAST(t.name + N'.' + c.name + N'=' + CAST(c.max_length / 2 AS nvarchar(10)) AS nvarchar(max)), N';') " +
            "FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id " +
            $"WHERE SCHEMA_NAME(t.schema_id) = N'{context.SchemaName}' AND (" +
            "(t.name IN (N'pending_approvals', N'workflow_requests', N'workflow_responses') AND c.name = N'request_id') " +
            "OR (t.name = N'workflow_requests' AND c.name = N'port_id') " +
            "OR (t.name = N'workflow_checkpoints' AND c.name IN (N'checkpoint_id', N'parent_id')));");

        var limit = new SqlServerDialect("dbo").ExternalKeyLimit;

        (widths ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Order(StringComparer.Ordinal)
            .ShouldBe(
            [
                $"pending_approvals.request_id={limit}",
                $"workflow_checkpoints.checkpoint_id={limit}",
                $"workflow_checkpoints.parent_id={limit}",
                $"workflow_requests.port_id={limit}",
                $"workflow_requests.request_id={limit}",
                $"workflow_responses.request_id={limit}",
            ]);
    }

    [Fact]
    public void The_port_name_limit_of_the_workflow_engine_is_the_limit_of_the_store()
        => ExternalKeyWidth.MaxLength.ShouldBe(new SqlServerDialect("dbo").ExternalKeyLimit);

    [Fact]
    public async Task An_approval_of_the_width_is_written_and_one_character_more_is_refused_without_a_row()
    {
        var context = await schema.ResetAsync(tenantId: "default");
        var limit = new SqlServerDialect("dbo").ExternalKeyLimit;
        var runId = Guid.NewGuid();

        await context.Runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "agent", StartedAt = DateTimeOffset.UtcNow });

        var fits = Approval(runId, "ficc_" + new string('f', limit - 5));
        var over = Approval(runId, "ficc_" + new string('o', limit - 4));

        await context.PendingApprovals.CreateAsync(fits);

        var refusal = await Should.ThrowAsync<ArgumentException>(async () => await context.PendingApprovals.CreateAsync(over));

        refusal.ParamName.ShouldBe("approval");
        refusal.Message.ShouldContain("pending_approvals.request_id", Case.Sensitive);
        (await context.PendingApprovals.ListPendingAsync()).ShouldHaveSingleItem().RequestId.ShouldBe(fits.RequestId);
    }

    private static PendingApproval Approval(Guid runId, string requestId)
        => new()
        {
            Id = Guid.NewGuid(),
            TenantId = "default",
            RunId = runId,
            SessionId = "session",
            RequestId = requestId,
            ToolName = "tool",
            Status = ApprovalStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };
}
