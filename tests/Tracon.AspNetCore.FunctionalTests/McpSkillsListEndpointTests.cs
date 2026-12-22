using System.Net;
using System.Text.Json;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary><c>GET /api/mcp-servers/{name}/skills</c>: the skills a registered server publishes.</summary>
public sealed class McpSkillsListEndpointTests
{
    [Fact]
    public async Task The_skills_of_the_server_are_listed_with_their_pin_value()
    {
        await using var server = await SkillMcpServer.StartAsync();
        var markdown = server.Publish("refunds", "Rules.");
        await using var host = await McpSkillClientHost.StartAsync([("default", server.Endpoint)], static _ => { });

        var (status, body) = await ListAsync(host, McpSkillClientHost.Server);

        status.ShouldBe(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var skill = document.RootElement.EnumerateArray().ShouldHaveSingleItem();
        skill.GetProperty("name").GetString().ShouldBe("refunds");
        skill.GetProperty("description").GetString().ShouldBe(SkillMcpServer.Description("refunds"));
        skill.GetProperty("uri").GetString().ShouldBe("skill://remote/refunds/SKILL.md");
        skill.GetProperty("contentSha256").GetString().ShouldBe(SkillMcpServer.Sha256(markdown));
    }

    /// <summary>
    /// The SDK refuses the whole page for one entry it cannot read, so one broken skill took the server's other skills with it
    /// and the endpoint answered <c>502</c> without a reason.
    /// </summary>
    [Fact]
    public async Task One_entry_that_cannot_be_read_does_not_take_the_other_skills_with_it()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Rules.");
        server.ListAlso(
            "null",
            "{\"uri\":null,\"frontmatter\":{\"name\":\"a\",\"description\":\"b\"},\"resources\":\"dynamic\"}",
            "{\"uri\":\"skill://remote/x/SKILL.md\",\"frontmatter\":null,\"resources\":\"dynamic\"}",
            "{\"uri\":\"skill://remote/y/SKILL.md\",\"frontmatter\":{\"name\":\"y\",\"description\":\"b\"},\"resources\":null}",
            "{\"uri\":\"skill://remote/z/SKILL.md\",\"frontmatter\":{\"name\":\"z\",\"description\":\"b\"},\"resources\":[{\"uri\":\"skill://remote/z/SKILL.md\",\"digest\":7,\"size\":1}]}");
        await using var host = await McpSkillClientHost.StartAsync([("default", server.Endpoint)], static _ => { });

        var (status, body) = await ListAsync(host, McpSkillClientHost.Server);

        status.ShouldBe(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.EnumerateArray().ShouldHaveSingleItem().GetProperty("name").GetString().ShouldBe("refunds");
        host.Logs.Entries.Count(static entry => entry.Contains("lists a skill that cannot be read", StringComparison.Ordinal)).ShouldBe(5);
    }

    [Fact]
    public async Task An_unknown_server_is_not_found_and_another_tenants_server_is_unknown()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Rules.");
        await using var host = await McpSkillClientHost.StartAsync(
            [("tenant-b", server.Endpoint)],
            builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }));

        (await ListAsync(host, "nowhere", "tenant-b")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await ListAsync(host, McpSkillClientHost.Server, "tenant-a")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await ListAsync(host, McpSkillClientHost.Server, "tenant-b")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_server_without_the_extension_answers_conflict()
    {
        await using var origin = await TraconMcpOrigin.StartAsync(
            builder => builder.AddModelProvider(new FakeModelProvider("unused")),
            static _ => { });
        await using var host = await McpSkillClientHost.StartAsync([("default", origin.Endpoint)], static _ => { });

        var (status, body) = await ListAsync(host, McpSkillClientHost.Server);

        status.ShouldBe(HttpStatusCode.Conflict, body);
        origin.Sent("skills/list").ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unreachable_server_answers_bad_gateway()
    {
        await using var host = await McpSkillClientHost.StartAsync([("default", new Uri("http://127.0.0.1:9/mcp"))], static _ => { });

        (await ListAsync(host, McpSkillClientHost.Server)).Status.ShouldBe(HttpStatusCode.BadGateway);
    }

    [Fact]
    public async Task Without_UseMcp_the_endpoint_answers_not_implemented()
    {
        await using var host = await TraconTestHost.StartAsync();

        (await ListAsync(host, McpSkillClientHost.Server)).Status.ShouldBe(HttpStatusCode.NotImplemented);
    }

    private static async Task<(HttpStatusCode Status, string Body)> ListAsync(TraconTestHost host, string server, string? tenant = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"/tracon/api/mcp-servers/{server}/skills", UriKind.Relative));

        if (tenant is not null)
        {
            message.Headers.Add("X-Tracon-Tenant", tenant);
        }

        using var response = await host.Client.SendAsync(message, TestContext.Current.CancellationToken);

        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
