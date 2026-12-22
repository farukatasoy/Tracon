using System.Net;
using System.Text.Json;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>Saving an agent refuses the remote skill references that break a rule, with <c>400</c>.</summary>
public sealed class McpSkillDefinitionValidationTests
{
    private const string Model = "skill-client-model";

    [Fact]
    public async Task Read_approval_off_with_a_remote_skill_is_refused()
    {
        var request = McpSkillClientHost.Agent("support", Model, McpSkillClientHost.Reference("refunds")) with
        {
            Skills = new SkillSettings { DisableReadApproval = true },
        };

        var body = await RefusedAsync(request);

        body.ShouldContain("DisableReadApproval", Case.Sensitive);
    }

    [Fact]
    public async Task A_name_in_both_skill_lists_is_refused()
    {
        var request = McpSkillClientHost.Agent("support", Model, McpSkillClientHost.Reference("tone")) with { SkillNames = ["tone"] };

        var body = await RefusedAsync(request);

        body.ShouldContain("'tone' twice", Case.Sensitive);
    }

    [Fact]
    public async Task The_same_remote_name_twice_is_refused()
    {
        var body = await RefusedAsync(McpSkillClientHost.Agent(
            "support",
            Model,
            McpSkillClientHost.Reference("refunds"),
            new McpSkillReference { Server = "other", Name = "refunds" }));

        body.ShouldContain("'refunds' twice", Case.Sensitive);
    }

    [Theory]
    [InlineData("", "refunds", null, "server name is missing")]
    [InlineData("my server", "refunds", null, "is not an MCP server name")]
    [InlineData("remote", "Refund Policy", null, "is not a skill name")]
    [InlineData("remote", "refunds", "sha256:abc", "64 hex characters")]
    public async Task A_malformed_reference_is_refused(string server, string name, string? pin, string expected)
    {
        var request = McpSkillClientHost.Agent("support", Model, new McpSkillReference { Server = server, Name = name, ContentSha256 = pin });

        (await RefusedAsync(request)).ShouldContain(expected, Case.Sensitive);
    }

    [Fact]
    public async Task More_skills_than_the_limit_across_both_lists_is_refused()
    {
        var references = Enumerable.Range(0, 10).Select(static index => McpSkillClientHost.Reference($"remote-{index}")).ToArray();
        var request = McpSkillClientHost.Agent("support", Model, references) with { SkillNames = ["tone"] };

        (await RefusedAsync(request)).ShouldContain("at most 10 skills", Case.Sensitive);
    }

    [Fact]
    public async Task More_local_skills_than_the_limit_is_refused_when_saved()
    {
        var names = Enumerable.Range(0, 11).Select(static index => $"local-{index}").ToArray();
        var request = McpSkillClientHost.Agent("support", Model) with { SkillNames = names };

        (await RefusedAsync(request)).ShouldContain("at most 10 skills", Case.Sensitive);
    }

    [Fact]
    public async Task A_valid_reference_is_saved_and_read_back()
    {
        await using var host = await StartAsync();
        var pin = new string('a', 64);
        var request = McpSkillClientHost.Agent("support", Model, McpSkillClientHost.Reference("refunds", pin));

        (await McpSkillClientHost.SaveAsync(host, request)).Status.ShouldBe(HttpStatusCode.Created);

        using var response = await host.Client.GetAsync(new Uri("/tracon/api/agents/support", UriKind.Relative), TestContext.Current.CancellationToken);
        var detail = await TraconTestHost.ReadJsonAsync(response);
        var saved = detail.GetProperty("definition").GetProperty("mcpSkills")[0];
        saved.GetProperty("server").GetString().ShouldBe("remote");
        saved.GetProperty("name").GetString().ShouldBe("refunds");
        saved.GetProperty("contentSha256").GetString().ShouldBe(pin);
        detail.GetProperty("descriptor").GetProperty("mcpSkills").GetArrayLength().ShouldBe(1);
    }

    private static async Task<string> RefusedAsync(AgentDefinitionRequest request)
    {
        await using var host = await StartAsync();

        var (status, body) = await McpSkillClientHost.SaveAsync(host, request);

        status.ShouldBe(HttpStatusCode.BadRequest, body);

        return JsonDocument.Parse(body).RootElement.ToString().Replace("\\u0027", "'", StringComparison.Ordinal);
    }

    private static Task<TraconTestHost> StartAsync()
        => McpSkillClientHost.StartAsync(
            [],
            builder => builder
                .AddModelProvider(new FakeModelProvider(Model))
                .AddSkill(new AgentSkillDefinition { TenantId = "default", Name = "tone", Description = "Tone.", Instructions = "Calm." }));
}
