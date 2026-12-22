using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.ToolApprovalWorkflowHost;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The read of a remote skill asks each time: no standing rule, no code policy and no "do not ask again" answer
/// approves it. A rule holds for a tool name, and the text behind that name is another server's to change.
/// </summary>
public sealed class McpSkillApprovalTests
{
    private const string Model = "skill-client-model";
    private const string Agent = "support";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_remembered_local_skill_read_does_not_approve_a_remote_one(bool harness)
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Remote refund rules.");
        var model = McpSkillClientHost.Loads(Model, "tone");

        await using var host = await StartAsync(server.Endpoint, model);
        await SaveAsync(host, harness);

        await RememberAsync(host, "local");
        (await RulesAsync(host)).ShouldHaveSingleItem("the local read is remembered").ToolName.ShouldBe("load_skill");

        model.CallsTool("load_skill", new { skillName = "refunds" });
        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "remote" });

        (await McpSkillClientHost.PendingRequestIdsAsync(host, "remote"))
            .ShouldHaveSingleItem("the rule written for the local skill must not load the remote one");
    }

    [Theory]
    [InlineData("load_skill")]
    [InlineData("read_skill_resource")]
    public async Task A_standing_rule_an_administrator_wrote_does_not_approve_a_remote_read(string tool)
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Remote refund rules.");
        var model = new FakeModelProvider(Model)
            .CallsTool(tool, new { skillName = "refunds", resourceName = "words.md" })
            .EchoesLastToolResult();

        await using var host = await StartAsync(server.Endpoint, model);
        await SaveAsync(host, harness: false);

        using var written = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/approvals/rules", UriKind.Relative),
            new ToolApprovalRuleRequest { ToolName = tool });
        written.StatusCode.ShouldBe(HttpStatusCode.Created, await written.Content.ReadAsStringAsync());

        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "admin" });

        (await McpSkillClientHost.PendingRequestIdsAsync(host, "admin")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Remembering_a_remote_skill_read_writes_no_rule()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Remote refund rules.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server.Endpoint, model);
        await SaveAsync(host, harness: false);

        await RememberAsync(host, "remembered");

        (await RulesAsync(host)).ShouldBeEmpty("a rule for load_skill would approve every local skill of the agent");
    }

    [Fact]
    public async Task A_code_policy_does_not_approve_a_remote_read()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Remote refund rules.");
        var model = McpSkillClientHost.Loads(Model, "tone");

        await using var host = await StartAsync(server.Endpoint, model, static builder =>
            builder.AddToolApprovalPolicy("load_skill", static _ => ToolApprovalPolicyDecision.NotRequired));
        await SaveAsync(host, harness: false);

        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "policy-local" });
        (await McpSkillClientHost.PendingRequestIdsAsync(host, "policy-local"))
            .ShouldBeEmpty("the policy approves the local read, so it does apply to this tool");

        model.CallsTool("load_skill", new { skillName = "refunds" });
        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "policy-remote" });

        (await McpSkillClientHost.PendingRequestIdsAsync(host, "policy-remote")).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false, "not pinned")]
    [InlineData(true, "pinned to the SHA-256 digest")]
    public async Task The_approval_request_of_a_remote_read_says_which_server_and_whether_it_is_pinned(bool pinned, string said)
    {
        await using var server = await SkillMcpServer.StartAsync();
        var markdown = server.Publish("refunds", "Remote refund rules.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server.Endpoint, model);
        var pin = pinned ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(markdown))) : null;
        (await McpSkillClientHost.SaveAsync(host, McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds", pin))))
            .Status.ShouldBe(HttpStatusCode.Created);

        var asked = await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "card" });

        var announcement = (await ApprovalsAsync(asked)).ShouldHaveSingleItem();
        announcement.GetProperty("entityType").GetString().ShouldBe("mcp-skill");
        announcement.GetProperty("entityId").GetString().ShouldBe($"{McpSkillClientHost.Server}/refunds");
        announcement.GetProperty("message").GetString()!.ShouldContain($"'{McpSkillClientHost.Server}'", Case.Sensitive);
        announcement.GetProperty("message").GetString()!.ShouldContain(said, Case.Sensitive);
    }

    [Fact]
    public async Task A_remembered_answer_to_a_workflow_step_that_reads_a_remote_skill_writes_no_rule()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Remote refund rules.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server.Endpoint, model, static builder => builder.UseWorkflows());
        await SaveAsync(host, harness: false);
        await ToolApprovalWorkflowHost.SaveAsync(host, "skill-chain", WorkflowKind.Sequential, [Agent]);
        var waiting = await RunToApprovalAsync(host, "skill-chain");

        using var listed = await host.Client.GetAsync(new Uri($"/tracon/api/workflows/runs/{waiting.Run.Id}/requests", UriKind.Relative));
        var request = (await TraconTestHost.ReadJsonAsync(listed))[0];
        request.GetProperty("readsRemoteSkill").GetBoolean().ShouldBeTrue("the console offers no rule for it");
        request.GetProperty("prompt").GetString()!.ShouldContain($"'{McpSkillClientHost.Server}'", Case.Sensitive);

        using var answer = await RespondAsync(host, waiting, new { approved = true, remember = true });

        answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync());
        (await RulesAsync(host)).ShouldBeEmpty();
    }

    private static Task<TraconTestHost> StartAsync(Uri endpoint, FakeModelProvider model, Action<ITraconBuilder>? configure = null)
        => McpSkillClientHost.StartAsync(
            [("default", endpoint)],
            builder =>
            {
                builder
                    .AddModelProvider(model)
                    .AddSkill(new AgentSkillDefinition { TenantId = "default", Name = "tone", Description = "The tone of replies.", Instructions = "Be kind." });
                configure?.Invoke(builder);
            });

    private static async Task SaveAsync(TraconTestHost host, bool harness)
    {
        var request = McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds")) with
        {
            SkillNames = ["tone"],
            Harness = harness ? new HarnessSettings() : null,
        };

        (await McpSkillClientHost.SaveAsync(host, request)).Status.ShouldBe(HttpStatusCode.Created);
    }

    /// <summary>Runs once and approves the pending read with "do not ask again".</summary>
    private static async Task RememberAsync(TraconTestHost host, string session)
    {
        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = session });
        var pending = (await McpSkillClientHost.PendingRequestIdsAsync(host, session)).ShouldHaveSingleItem();
        await McpSkillClientHost.RunAsync(
            host,
            Agent,
            new AgentRunRequest
            {
                SessionId = session,
                Approvals = [new ToolApprovalDecision { RequestId = pending, Approved = true, Remember = true }],
            });
    }

    private static async Task<IReadOnlyList<ToolApprovalRule>> RulesAsync(TraconTestHost host)
        => await host.Services.GetRequiredService<IToolApprovalRuleStore>().ListAsync("default", TestContext.Current.CancellationToken);

    /// <summary>The pending approval announcements of a streamed run.</summary>
    private static async Task<List<JsonElement>> ApprovalsAsync(string stream)
    {
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(stream));
        var frames = await SseReader.ReadAllAsync(body);
        var frame = frames.Single(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));

        using var document = JsonDocument.Parse(frame.Data);

        return [.. document.RootElement.EnumerateArray().Select(static item => item.Clone())];
    }
}
