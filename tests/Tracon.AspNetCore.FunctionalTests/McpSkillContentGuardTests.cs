using System.Net;
using System.Net.Http.Json;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The name and the description of a remote MCP skill are written into the agent's instructions, so the content guards
/// read them when the skill is offered: a skill a guard does not leave as it is, is not offered.
/// </summary>
public sealed class McpSkillContentGuardTests
{
    private const string Model = "guarded-skill-model";
    private const string Agent = "support";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_skill_whose_description_a_guard_blocks_or_masks_is_not_offered(bool mask, bool pinned)
    {
        await using var server = await SkillMcpServer.StartAsync();
        var markdown = server.Publish("refunds", "Refunds are paid within 14 days.");
        server.Publish("shipping", "Remote shipping rules.");
        var described = SkillMcpServer.Description("refunds");
        var guard = new ScriptedContentGuard { AlsoMasked = mask ? described : null, AlsoBlocked = mask ? null : described };
        var model = McpSkillClientHost.Loads(Model, "shipping");

        await using var host = await StartAsync(server.Endpoint, model, guard);
        var pin = pinned ? SkillMcpServer.Sha256(markdown) : null;
        (await McpSkillClientHost.SaveAsync(
                host,
                McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds", pin), McpSkillClientHost.Reference("shipping"))))
            .Status.ShouldBe(HttpStatusCode.Created);

        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "guarded");

        var instructions = model.Requests[0].Options.ShouldNotBeNull().Instructions.ShouldNotBeNull();
        instructions.ShouldContain(SkillMcpServer.Description("shipping"), Case.Sensitive);
        instructions.ShouldNotContain("refunds", Case.Sensitive);

        var rejection = (await McpSkillClientHost.RejectionsAsync(host))
            .Where(static entry => string.Equals(entry.Entity, $"{McpSkillClientHost.Server}/refunds", StringComparison.Ordinal))
            .ToList();
        rejection.ShouldNotBeEmpty();
        rejection[0].Reason.ShouldContain("scripted", Case.Sensitive);
        rejection[0].Reason.ShouldContain("description", Case.Sensitive);
        rejection[0].Reason.ShouldNotContain(SkillMcpServer.Description("refunds"), Case.Sensitive);

        guard.Readings.Where(static reading => string.Equals(reading.Text, SkillMcpServer.Description("refunds"), StringComparison.Ordinal))
            .Select(static reading => reading.Source)
            .Distinct()
            .ShouldBe([ContentGuardSource.Document]);
    }

    [Fact]
    public async Task A_guard_that_throws_on_a_skills_description_fails_the_run_before_the_model()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish(ScriptedContentGuard.ExplodingTerm, "Anything.");
        var model = McpSkillClientHost.Loads(Model, ScriptedContentGuard.ExplodingTerm);

        await using var host = await StartAsync(server.Endpoint, model, new ScriptedContentGuard());
        (await McpSkillClientHost.SaveAsync(
                host,
                McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference(ScriptedContentGuard.ExplodingTerm))))
            .Status.ShouldBe(HttpStatusCode.Created);

        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/agents/{Agent}/run", UriKind.Relative),
            new AgentRunRequest { Message = "go", SessionId = "exploding" },
            TestContext.Current.CancellationToken);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain("event: error", Case.Sensitive);

        model.Requests.ShouldBeEmpty();
        (await McpSkillClientHost.RunsAsync(host, "exploding")).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Failed);
    }

    private static Task<TraconTestHost> StartAsync(
        Uri endpoint,
        Tracon.Testing.FakeModelProvider model,
        ScriptedContentGuard guard)
        => McpSkillClientHost.StartAsync(
            [("default", endpoint)],
            builder =>
            {
                builder.AddModelProvider(model);
                builder.AddContentGuard(guard);
            });
}
