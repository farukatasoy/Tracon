using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Skills;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

#pragma warning disable MCPEXP005 // ModelContextProtocol.Extensions.Skills marks its types experimental in 2.5.0.

/// <summary>
/// MCP Skills extension publication over <c>MapTraconMcpServer</c>.
/// </summary>
public sealed class McpSkillsEndpointTests
{
    [Fact]
    public async Task Empty_skill_allowlist_does_not_enable_skills_endpoint()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .AddSkill(CreateSkill("invoice-review"))
                .UseMcpServer(),
            configureAfterMap: app => app.MapTraconMcpServer());

        var (_, body) = await McpTestClient.SendAsync(host.Client, "/tracon/mcp", "skills/list");

        body!.Value.TryGetProperty("error", out var error).ShouldBeTrue("skills/list must not be advertised or served when no skills are exposed");
        error.GetProperty("code").GetInt32().ShouldBe(-32601);
    }

    [Fact]
    public async Task Exposed_skill_lists_gets_reads_and_verifies_digests_without_scripts()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .AddSkill(CreateSkill("invoice-review"))
                .AddSkill(CreateSkill("internal-only"))
                .UseMcpServer(o => o.ExposedSkills.Add("invoice-review")),
            configureAfterMap: app => app.MapTraconMcpServer());

        var (listResponse, listBody) = await McpTestClient.SendAsync(host.Client, "/tracon/mcp", "skills/list");
        listResponse.StatusCode.ShouldBe(HttpStatusCode.OK);

        var skills = listBody!.Value.GetProperty("result").GetProperty("skills");
        skills.GetArrayLength().ShouldBe(1);

        var skill = skills[0];
        var skillUri = skill.GetProperty("uri").GetString().ShouldNotBeNull();
        skillUri.ShouldBe("skill://tracon/invoice-review/SKILL.md");
        skill.GetProperty("frontmatter").GetProperty("name").GetString().ShouldBe("invoice-review");
        skill.GetProperty("frontmatter").GetProperty("description").GetString().ShouldBe("Review invoices.");

        var resources = skill.GetProperty("resources");
        resources.GetArrayLength().ShouldBe(2, "SKILL.md + checklist.md only; scripts must never be published");

        var skillFileResource = resources[0];
        var checklistResource = resources[1];
        checklistResource.GetProperty("uri").GetString().ShouldBe("skill://tracon/invoice-review/checklist.md");

        // skills/get returns the same skill
        var (getResponse, getBody) = await McpTestClient.SendAsync(
            host.Client,
            "/tracon/mcp",
            "skills/get",
            new { uri = skillUri });

        getResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        getBody!.Value.GetProperty("result").GetProperty("skill").GetProperty("uri").GetString().ShouldBe(skillUri);

        // resources/read returns SKILL.md and matches the advertised SHA-256 digest
        var (readSkillResponse, readSkillBody) = await McpTestClient.SendAsync(
            host.Client,
            "/tracon/mcp",
            "resources/read",
            new { uri = skillUri });

        readSkillResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        var skillMarkdown = readSkillBody!.Value.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString().ShouldNotBeNull();
        skillMarkdown.ShouldContain("Check totals and tax.");
        SkillVerifier.ComputeDigest(Encoding.UTF8.GetBytes(skillMarkdown))
            .ShouldBe(skillFileResource.GetProperty("digest").GetString());

        // resources/read returns the resource and matches its digest
        var (readResResponse, readResBody) = await McpTestClient.SendAsync(
            host.Client,
            "/tracon/mcp",
            "resources/read",
            new { uri = "skill://tracon/invoice-review/checklist.md" });

        readResResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        var checklistText = readResBody!.Value.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString().ShouldNotBeNull();
        checklistText.ShouldBe("- verify VAT\n- verify currency");
        SkillVerifier.ComputeDigest(Encoding.UTF8.GetBytes(checklistText))
            .ShouldBe(checklistResource.GetProperty("digest").GetString());

        // Non-exposed skill is refused on skills/get
        var (_, hiddenBody) = await McpTestClient.SendAsync(
            host.Client,
            "/tracon/mcp",
            "skills/get",
            new { uri = "skill://tracon/internal-only/SKILL.md" });

        hiddenBody!.Value.TryGetProperty("error", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task ExposeAllSkills_omits_disabled_skills_and_respects_tenant_isolation()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .UseMcpServer(o => o.ExposeAllSkills = true),
            configureAfterMap: app => app.MapTraconMcpServer());

        var store = host.Services.GetRequiredService<IAgentSkillStore>();
        await store.SaveAsync(CreateSkill("enabled-skill", tenantId: "default", enabled: true), TestContext.Current.CancellationToken);
        await store.SaveAsync(CreateSkill("disabled-skill", tenantId: "default", enabled: false), TestContext.Current.CancellationToken);
        await store.SaveAsync(CreateSkill("other-tenant-skill", tenantId: "tenant-b", enabled: true), TestContext.Current.CancellationToken);

        var (response, body) = await McpTestClient.SendAsync(host.Client, "/tracon/mcp", "skills/list");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var skills = body!.Value.GetProperty("result").GetProperty("skills");
        skills.GetArrayLength().ShouldBe(1);
        skills[0].GetProperty("frontmatter").GetProperty("name").GetString().ShouldBe("enabled-skill");
    }

    private static AgentSkillDefinition CreateSkill(string name, string tenantId = "default", bool enabled = true)
        => new()
        {
            TenantId = tenantId,
            Name = name,
            Description = "Review invoices.",
            Instructions = "Check totals and tax.",
            Enabled = enabled,
            Resources =
            [
                new AgentSkillResourceDefinition
                {
                    Name = "checklist.md",
                    MediaType = "text/markdown",
                    Content = "- verify VAT\n- verify currency",
                },
            ],
            Scripts =
            [
                new AgentSkillScriptDefinition
                {
                    Name = "run-audit",
                    Extension = "py",
                    Content = "print('secret server script')",
                },
            ],
        };
}
#pragma warning restore MCPEXP005
