using System.Net;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A remote skill is read only from the running tenant's own server: two tenants name the same server and skill,
/// each registered to another MCP server, and a tenant without one gets nothing.
/// </summary>
public sealed class McpSkillTenantIsolationTests
{
    [Fact]
    public async Task Each_tenant_reads_the_skill_from_its_own_server_and_a_tenant_without_one_reads_none()
    {
        await using var serverA = await SkillMcpServer.StartAsync();
        await using var serverB = await SkillMcpServer.StartAsync();
        var markdownA = serverA.Publish("refunds", "Tenant A pays within 7 days.");
        var markdownB = serverB.Publish("refunds", "Tenant B pays within 30 days.");
        var modelA = McpSkillClientHost.Loads("model-a", "refunds");
        var modelB = McpSkillClientHost.Loads("model-b", "refunds");
        var modelC = new FakeModelProvider("model-c").RespondsWith("done");

        await using var host = await McpSkillClientHost.StartAsync(
            [("tenant-a", serverA.Endpoint), ("tenant-b", serverB.Endpoint)],
            builder => builder
                .UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                })
                .AddModelProvider(modelA)
                .AddModelProvider(modelB)
                .AddModelProvider(modelC));

        foreach (var (tenant, model) in new[] { ("tenant-a", "model-a"), ("tenant-b", "model-b"), ("tenant-c", "model-c") })
        {
            (await McpSkillClientHost.SaveAsync(
                    host,
                    McpSkillClientHost.Agent($"{tenant}-agent", model, McpSkillClientHost.Reference("refunds")),
                    tenant))
                .Status.ShouldBe(HttpStatusCode.Created);
        }

        await McpSkillClientHost.RunAndApproveAsync(host, "tenant-a-agent", "session-a", "tenant-a");
        serverB.Reads.ShouldBeEmpty("tenant A's run never reads tenant B's server");

        await McpSkillClientHost.RunAndApproveAsync(host, "tenant-b-agent", "session-b", "tenant-b");
        await McpSkillClientHost.RunAsync(host, "tenant-c-agent", new AgentRunRequest { Message = "go", SessionId = "session-c" }, "tenant-c");

        McpSkillClientHost.ToolResult(modelA).ShouldBe(markdownA);
        McpSkillClientHost.ToolResult(modelB).ShouldBe(markdownB);
        serverA.Reads.Count.ShouldBe(1);
        serverB.Reads.Count.ShouldBe(1);
        string.Join('\n', modelC.Requests.Select(static request => request.Options?.Instructions))
            .ShouldNotContain("refunds", Case.Sensitive);
    }
}
