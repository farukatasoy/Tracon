using System.Net;
using System.Net.Http.Json;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An agent loads a skill of a remote MCP server (<c>mcpSkills</c>): the whole path from the run endpoint over
/// the model, the skill chain and the MCP client to the other server.
/// </summary>
public sealed class McpSkillSourceTests
{
    private const string Model = "skill-client-model";
    private const string Agent = "support";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_referenced_remote_skill_is_loaded_byte_for_byte_after_approval(bool harness)
    {
        await using var server = await SkillMcpServer.StartAsync();
        var markdown = server.Publish("refunds", "Refunds are paid within 14 days.");
        server.Publish("shipping", "Remote shipping rules.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server.Endpoint, model);
        var request = McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds")) with
        {
            Harness = harness ? new HarnessSettings() : null,
        };
        (await McpSkillClientHost.SaveAsync(host, request)).Status.ShouldBe(HttpStatusCode.Created);

        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "load");

        McpSkillClientHost.ToolResult(model).ShouldBe(markdown);
        var prompt = Prompt(model);
        prompt.ShouldContain(SkillMcpServer.Description("refunds"), Case.Sensitive);
        prompt.ShouldNotContain(SkillMcpServer.Description("shipping"), Case.Sensitive, "only referenced skills are offered");
        (await McpSkillClientHost.RunsAsync(host, "load")).Select(static run => run.Status)
            .ShouldContain(RunStatus.Completed);
    }

    // The compiled agent is cached; the remote content must not be part of it.
    [Fact]
    public async Task A_change_on_the_server_reaches_the_next_run_of_the_same_agent()
    {
        await using var server = await SkillMcpServer.StartAsync();
        var first = server.Publish("refunds", "Refunds are paid within 14 days.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server.Endpoint, model);
        (await McpSkillClientHost.SaveAsync(host, McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds"))))
            .Status.ShouldBe(HttpStatusCode.Created);

        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "before");
        McpSkillClientHost.ToolResult(model).ShouldBe(first);

        var second = server.Publish("refunds", "Refunds are paid within 30 days.");
        model.CallsTool("load_skill", new { skillName = "refunds" });
        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "after");

        McpSkillClientHost.ToolResult(model).ShouldBe(second);
    }

    [Fact]
    public async Task A_skill_published_by_a_Tracon_server_is_loaded()
    {
        await using var origin = await TraconMcpOrigin.StartAsync(
            builder => builder
                .AddModelProvider(new FakeModelProvider("unused"))
                .AddSkill(new AgentSkillDefinition
                {
                    TenantId = "default",
                    Name = "house-style",
                    Description = "The \"house\" style.",
                    Instructions = "Write plainly.\nNo slogans.",
                    Resources = [new AgentSkillResourceDefinition { Name = "words.md", Content = "avoid: synergy" }],
                }),
            options => options.ExposedSkills.Add("house-style"));
        var model = new FakeModelProvider(Model)
            .CallsTool("load_skill", new { skillName = "house-style" })
            .CallsTool("read_skill_resource", new { skillName = "house-style", resourceName = "words.md" })
            .EchoesLastToolResult();

        await using var host = await StartAsync(origin.Endpoint, model);
        (await McpSkillClientHost.SaveAsync(host, McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("house-style"))))
            .Status.ShouldBe(HttpStatusCode.Created);

        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "tracon");

        // load_skill was approved; read_skill_resource asks in turn.
        var pending = await PendingAsync(host, "tracon");
        await McpSkillClientHost.RunAsync(
            host,
            Agent,
            new AgentRunRequest { SessionId = "tracon", Approvals = [new ToolApprovalDecision { RequestId = pending, Approved = true }] });

        McpSkillClientHost.ToolResult(model).ShouldBe("avoid: synergy");
        origin.Sent("skills/list").ShouldNotBeEmpty();
        origin.Sent("skills/get").ShouldNotBeEmpty();
    }

    [Fact]
    public async Task A_local_skill_of_the_same_name_that_the_agent_does_not_name_is_not_offered()
    {
        await using var server = await SkillMcpServer.StartAsync();
        var markdown = server.Publish("refunds", "The remote rules.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server.Endpoint, model, builder => builder
            .AddSkill(LocalSkill("refunds", "The local rules, not bound to the agent."))
            .AddSkill(LocalSkill("tone", "The tone of replies.")));
        var request = McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds")) with { SkillNames = ["tone"] };
        (await McpSkillClientHost.SaveAsync(host, request)).Status.ShouldBe(HttpStatusCode.Created);

        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "collide");

        McpSkillClientHost.ToolResult(model).ShouldBe(markdown);
        var prompt = Prompt(model);
        prompt.ShouldContain("The tone of replies.", Case.Sensitive);
        prompt.ShouldNotContain("The local rules, not bound to the agent.", Case.Sensitive);
    }

    [Fact]
    public async Task An_unreachable_server_leaves_the_skill_out_and_the_run_completes()
    {
        var model = new FakeModelProvider(Model).RespondsWith("done");

        // Nothing listens on the port: the server is never connected.
        await using var host = await StartAsync(new Uri("http://127.0.0.1:9/mcp"), model);
        (await McpSkillClientHost.SaveAsync(host, McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds"))))
            .Status.ShouldBe(HttpStatusCode.Created);

        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "offline" });

        (await McpSkillClientHost.RunsAsync(host, "offline")).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Completed);
        Prompt(model).ShouldNotContain("refunds", Case.Sensitive);
    }

    [Fact]
    public async Task A_server_without_the_skills_extension_offers_nothing_and_the_run_completes()
    {
        await using var origin = await TraconMcpOrigin.StartAsync(
            builder => builder.AddModelProvider(new FakeModelProvider("unused")),
            static _ => { });
        var model = new FakeModelProvider(Model).RespondsWith("done");

        await using var host = await StartAsync(origin.Endpoint, model);
        (await McpSkillClientHost.SaveAsync(host, McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds"))))
            .Status.ShouldBe(HttpStatusCode.Created);

        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "plain" });

        (await McpSkillClientHost.RunsAsync(host, "plain")).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Completed);
        origin.Sent("skills/list").ShouldBeEmpty("the server did not declare the extension");
    }

    [Fact]
    public async Task A_read_that_fails_during_load_is_a_tool_error_and_the_run_completes()
    {
        var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Rules.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server.Endpoint, model);
        (await McpSkillClientHost.SaveAsync(host, McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds"))))
            .Status.ShouldBe(HttpStatusCode.Created);

        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "gone" });
        var pending = await PendingAsync(host, "gone");
        await server.DisposeAsync();

        await McpSkillClientHost.RunAsync(
            host,
            Agent,
            new AgentRunRequest { SessionId = "gone", Approvals = [new ToolApprovalDecision { RequestId = pending, Approved = true }] });

        McpSkillClientHost.ToolResult(model).ShouldNotBeNull().ShouldNotContain("Rules.", Case.Sensitive);
        (await McpSkillClientHost.RunsAsync(host, "gone")).Select(static run => run.Status).ShouldContain(RunStatus.Completed);
    }

    [Fact]
    public async Task A_run_cancelled_while_the_skill_is_read_ends_as_cancelled()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Rules.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server.Endpoint, model);
        (await McpSkillClientHost.SaveAsync(host, McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds"))))
            .Status.ShouldBe(HttpStatusCode.Created);
        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "stop" });
        var pending = await PendingAsync(host, "stop");
        server.HoldReads();
        using var leaving = new CancellationTokenSource();
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{Agent}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest
            {
                SessionId = "stop",
                Approvals = [new ToolApprovalDecision { RequestId = pending, Approved = true }],
            }),
        };

        var sending = host.Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, leaving.Token);
        await WaitUntil.TrueAsync(() => server.Reads.Count > 0, "load_skill to reach the server");
        using var response = await sending;
        await leaving.CancelAsync();
        response.Dispose();

        await WaitUntil.TrueAsync(
            async () => (await McpSkillClientHost.RunsAsync(host, "stop")).Any(static run => run.Status == RunStatus.Canceled),
            "the run to close as cancelled");
    }

    // A replay that runs no live tool must not reach for the remote skill either.
    [Fact]
    public async Task A_replay_without_live_tools_leaves_the_remote_skill_out()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Rules.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server.Endpoint, model);
        (await McpSkillClientHost.SaveAsync(host, McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds"))))
            .Status.ShouldBe(HttpStatusCode.Created);
        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "source");
        var source = (await McpSkillClientHost.RunsAsync(host, "source")).First(static run => run.Status == RunStatus.Completed);
        var asked = model.Requests.Count;

        using var replayed = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/runs/{source.Id}/replay", UriKind.Relative),
            new { toolMode = "ReplayTools" },
            TestContext.Current.CancellationToken);

        replayed.StatusCode.ShouldBe(HttpStatusCode.OK, await replayed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        model.Requests.Count.ShouldBeGreaterThan(asked);
        (model.Requests[^1].Options?.Instructions ?? string.Empty).ShouldNotContain(SkillMcpServer.Description("refunds"), Case.Sensitive);
    }

    private static Task<TraconTestHost> StartAsync(Uri endpoint, FakeModelProvider model, Action<ITraconBuilder>? configure = null)
        => McpSkillClientHost.StartAsync(
            [("default", endpoint)],
            builder =>
            {
                builder.AddModelProvider(model);
                configure?.Invoke(builder);
            });

    private static AgentSkillDefinition LocalSkill(string name, string description)
        => new() { TenantId = "default", Name = name, Description = description, Instructions = "Local." };

    private static async Task<string> PendingAsync(TraconTestHost host, string session)
    {
        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/{session}", UriKind.Relative), TestContext.Current.CancellationToken);
        var detail = await TraconTestHost.ReadJsonAsync(response);

        return detail.GetProperty("pendingRequestIds").EnumerateArray().Select(static id => id.GetString()!).ShouldHaveSingleItem();
    }

    /// <summary>Everything the model was shown on its first call: messages and instructions.</summary>
    private static string Prompt(FakeModelProvider model)
        => string.Join('\n', model.Requests[0].Messages.Select(static message => message.Text)) + '\n' + model.Requests[0].Options?.Instructions;
}
