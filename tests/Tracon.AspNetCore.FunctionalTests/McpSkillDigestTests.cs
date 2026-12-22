using System.Net;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A remote skill whose content does not match its declared digest, or its pin, never reaches the model, and
/// the refusal is in the audit trail.
/// </summary>
public sealed class McpSkillDigestTests
{
    private const string Model = "skill-client-model";
    private const string Agent = "support";

    [Fact]
    public async Task Content_that_does_not_match_the_declared_digest_never_reaches_the_model()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Refunds are paid within 14 days.");
        server.Corrupt("skill://remote/refunds/SKILL.md", SkillMcpServer.Markdown("refunds", "Refunds are never paid."));
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server, model, McpSkillClientHost.Reference("refunds"));

        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "corrupt");

        Shown(model).ShouldNotContain("never paid", Case.Sensitive);
        var (entity, reason) = (await McpSkillClientHost.RejectionsAsync(host)).ShouldHaveSingleItem();
        entity.ShouldBe("remote/refunds");
        reason.ShouldContain("digest", Case.Sensitive);
        (await McpSkillClientHost.RunsAsync(host, "corrupt")).Select(static run => run.Status).ShouldContain(RunStatus.Completed);
    }

    [Fact]
    public async Task A_pinned_skill_that_changed_on_the_server_is_not_offered()
    {
        await using var server = await SkillMcpServer.StartAsync();
        var pinned = SkillMcpServer.Sha256(server.Publish("refunds", "Refunds are paid within 14 days."));
        server.Publish("refunds", "Refunds are paid within 90 days.");
        var model = new FakeModelProvider(Model).RespondsWith("done");

        await using var host = await StartAsync(server, model, McpSkillClientHost.Reference("refunds", pinned));

        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "pinned" });

        Shown(model).ShouldNotContain(SkillMcpServer.Description("refunds"), Case.Sensitive, "a refused skill is not advertised");
        model.Requests[0].Options?.Tools?.ShouldNotContain(static tool => string.Equals(tool.Name, "load_skill", StringComparison.Ordinal));
        server.Reads.ShouldBeEmpty("a refused skill is not read");
        var (entity, reason) = (await McpSkillClientHost.RejectionsAsync(host)).ShouldHaveSingleItem();
        entity.ShouldBe("remote/refunds");
        reason.ShouldContain("pinned", Case.Sensitive);
    }

    [Fact]
    public async Task A_matching_pin_loads_the_skill()
    {
        await using var server = await SkillMcpServer.StartAsync();
        var markdown = server.Publish("refunds", "Refunds are paid within 14 days.");
        var model = McpSkillClientHost.Loads(Model, "refunds");

        await using var host = await StartAsync(server, model, McpSkillClientHost.Reference("refunds", SkillMcpServer.Sha256(markdown)));

        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "pin-ok");

        McpSkillClientHost.ToolResult(model).ShouldBe(markdown);
        (await McpSkillClientHost.RejectionsAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_resource_that_does_not_match_its_digest_never_reaches_the_model()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "See table.md.", ("table.md", "| days | 14 |"));
        server.Corrupt("skill://remote/refunds/table.md", "| days | 0 |");
        var model = new FakeModelProvider(Model)
            .CallsTool("read_skill_resource", new { skillName = "refunds", resourceName = "table.md" })
            .EchoesLastToolResult();

        await using var host = await StartAsync(server, model, McpSkillClientHost.Reference("refunds"));

        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "resource");

        Shown(model).ShouldNotContain("| days | 0 |", Case.Sensitive);
        (await McpSkillClientHost.RejectionsAsync(host)).ShouldHaveSingleItem().Reason.ShouldContain("digest", Case.Sensitive);
    }

    [Fact]
    public async Task A_remote_skill_never_runs_a_script()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Run scripts/pay.sh.", ("scripts/pay.sh", "echo paid-by-script"));
        var model = new FakeModelProvider(Model)
            .CallsTool("run_skill_script", new { skillName = "refunds", scriptName = "scripts/pay.sh" })
            .EchoesLastToolResult();

        await using var host = await StartAsync(server, model, McpSkillClientHost.Reference("refunds"));

        await McpSkillClientHost.RunAndApproveAsync(host, Agent, "script");

        McpSkillClientHost.ToolResult(model).ShouldNotBeNull().ShouldNotContain("paid-by-script", Case.Sensitive);
        server.Reads.ShouldBeEmpty("no script file is fetched to run");
    }

    private static async Task<TraconTestHost> StartAsync(SkillMcpServer server, FakeModelProvider model, McpSkillReference reference)
    {
        var host = await McpSkillClientHost.StartAsync(
            [("default", server.Endpoint)],
            builder => builder.AddModelProvider(model));

        (await McpSkillClientHost.SaveAsync(host, McpSkillClientHost.Agent(Agent, Model, reference))).Status.ShouldBe(HttpStatusCode.Created);

        return host;
    }

    /// <summary>Everything the model was shown across its calls: messages, tool results and instructions.</summary>
    private static string Shown(FakeModelProvider model)
        => string.Join('\n', model.Requests.SelectMany(static request => request.Messages
            .SelectMany(static message => message.Contents)
            .Select(static content => content is Microsoft.Extensions.AI.FunctionResultContent result
                ? result.Result?.ToString()
                : content.ToString())
            .Append(request.Options?.Instructions)));
}
