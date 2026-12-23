using System.Net;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.TwoNode.IntegrationTests.Infrastructure;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

namespace Tracon.TwoNode.IntegrationTests;

/// <summary>
/// The file memory endpoints on a real database server: they list, read and erase the directory of one agent of one
/// tenant, matched by path prefix in SQL, and nothing whose name only looks like it.
/// </summary>
/// <remarks>
/// The directory is a <c>LIKE</c> prefix, and each server reads wildcards and compares text its own way: a bracket is a
/// character class on SQL Server, an underscore matches any character everywhere, and the store compares by the column's
/// collation. The functional tests run the same scenarios in memory and on SQLite.
/// </remarks>
public abstract class AgentFileMemoryAcceptanceContract
{
    private const string Agent = "acme";

    /// <summary>Gets a schema no other test uses, on the class's server.</summary>
    /// <returns>The database the host connects to.</returns>
    protected abstract TwoNodeDatabase NewDatabase();

    /// <summary>The listing and the read answer the agent's files; the erasure takes exactly its directory in its tenant.</summary>
    /// <returns>A task that completes when the scenario is done.</returns>
    [Fact]
    public async Task The_erasure_takes_exactly_the_directory_of_the_agent_in_its_tenant()
    {
        var database = NewDatabase();
        await using var host = await TraconTestHost.StartAsync(configureTracon: database.Use);

        await SeedAsync(host, "default", Agent, Agent + "/notes.md", "the favourite colour is teal");
        await SeedAsync(host, "default", Agent, Agent + "/memories.md", "- notes.md");
        string[] others = ["acme-2", "acme2", "a_me", "a%e", "a[c]me", "ACME"];

        foreach (var other in others)
        {
            await SeedAsync(host, "default", other, other + "/notes.md", "kept");
        }

        var workspace = SessionWorkspacePaths.AgentRoot("default", "session-1", Agent);
        await SeedPathAsync(host, "default", Agent, workspace + "/draft.md", "a draft");
        await SeedAsync(host, "tenant-b", Agent, Agent + "/notes.md", "the other tenant's");
        var seeded = await database.CountRowsAsync("agent_files");
        seeded.ShouldBe(10);

        var listing = await ReadJsonAsync(host, $"agents/{Agent}/file-memory");
        listing.GetProperty("totalFiles").GetInt32().ShouldBe(2);
        listing.GetProperty("totalBytes").GetInt64().ShouldBe(28 + 10);
        listing.GetProperty("files").EnumerateArray()
            .Select(static file => file.GetProperty("path").GetString())
            .ShouldBe(["memories.md", "notes.md"]);
        listing.GetProperty("files")[0].GetProperty("updatedAt").ValueKind.ShouldBe(JsonValueKind.String);

        using (var file = await host.Client.GetAsync(new Uri($"/tracon/api/agents/{Agent}/file-memory/file?path=notes.md", UriKind.Relative)))
        {
            file.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await file.Content.ReadAsStringAsync()).ShouldBe("the favourite colour is teal");
        }

        (await EraseAsync(host, Agent)).ShouldBe(2);
        (await database.CountRowsAsync("agent_files")).ShouldBe(seeded - 2, "no other agent, workspace or tenant lost a row");

        // A wildcard in a name matches only the name itself: the agent written again stays.
        await SeedAsync(host, "default", Agent, Agent + "/notes.md", "written again");

        foreach (var wildcard in new[] { "a_me", "a%e", "a[c]me" })
        {
            (await EraseAsync(host, wildcard)).ShouldBe(1, wildcard);
        }

        (await ReadJsonAsync(host, $"agents/{Agent}/file-memory")).GetProperty("totalFiles").GetInt32().ShouldBe(1);
        (await EraseAsync(host, Agent)).ShouldBe(1);
        (await database.CountRowsAsync("agent_files")).ShouldBe(seeded - 5, "what is left: acme-2, acme2, ACME, the workspace and tenant-b");

        var audit = await ReadJsonAsync(host, "audit?action=agent.file-memory.erased");
        audit.GetArrayLength().ShouldBe(5);
        audit.GetRawText().ShouldNotContain("notes.md");
    }

    private static async Task<JsonElement> ReadJsonAsync(TraconTestHost host, string path)
    {
        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/{path}", UriKind.Relative));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private static async Task<int> EraseAsync(TraconTestHost host, string agent)
    {
        using var response = await host.Client.DeleteAsync(
            new Uri($"/tracon/api/agents/{Uri.EscapeDataString(agent)}/file-memory", UriKind.Relative));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("deletedFiles").GetInt32();
    }

    private static Task SeedAsync(TraconTestHost host, string tenant, string agent, string relative, string content)
        => SeedPathAsync(host, tenant, agent, tenant + "/" + relative, content);

    /// <summary>Writes a file under a stored path inside a run of one agent of one tenant, as the file tools do.</summary>
    private static async Task SeedPathAsync(TraconTestHost host, string tenant, string agent, string storedPath, string content)
    {
        using var scope = AmbientTenantScope.Begin(tenant);
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = agent, TenantId = tenant });

        try
        {
            await host.Services.GetRequiredService<AgentFileStore>().WriteAsync(storedPath, content);
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }
}
