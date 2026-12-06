using System.Net;
using System.Net.Http.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// What a branch carries besides the conversation: no workspace file, and no attachment of its own. The copied messages
/// refer to the attachments of the source session, so they go when the source goes.
/// </summary>
/// <remarks>
/// Branching needs a SQL provider (in-memory storage answers 501), so these cases run over SQLite: the branch, the
/// workspace listing, the attachment download and the session delete are the endpoints a consumer calls, and the files
/// and the attachments live in the SQL stores.
/// </remarks>
public sealed class SessionBranchWorkspaceTests
{
    private const string Tenant = "default";
    private const string Agent = "kod-agent";

    [Fact]
    public async Task A_branch_starts_with_an_empty_workspace_and_the_source_keeps_its_files()
    {
        using var database = new TempSqliteDatabase("branch-workspace");
        await using var host = await StartAsync(database);

        await RunAsync(host, new AgentRunRequest { Message = "hello", SessionId = "source" });
        await WriteAsync(host, "source", "notes.md", "alpha");

        await BranchAsync(host, "source", "branch");

        var branch = await WorkspaceAsync(host, "branch");
        branch.GetProperty("totalFiles").GetInt32().ShouldBe(0, "a branch copies the conversation, not the files");

        var source = await WorkspaceAsync(host, "source");
        source.GetProperty("totalFiles").GetInt32().ShouldBe(1);
        source.GetProperty("files")[0].GetProperty("path").GetString().ShouldBe("notes.md");
    }

    [Fact]
    public async Task A_branch_refers_to_the_attachments_of_its_source_and_loses_them_with_it()
    {
        using var database = new TempSqliteDatabase("branch-attachments");
        await using var host = await StartAsync(database);

        var attachmentId = await UploadAsync(host, "source");
        await RunAsync(host, new AgentRunRequest { Message = "look at this", SessionId = "source", AttachmentIds = [attachmentId] });

        await BranchAsync(host, "source", "branch");

        (await SessionBodyAsync(host, "branch")).ShouldContain(attachmentId.ToString(), Case.Insensitive, customMessage: "the copied message refers to the attachment");
        (await DownloadStatusAsync(host, attachmentId)).ShouldBe(HttpStatusCode.OK);

        using (var deleted = await host.Client.DeleteAsync(new Uri("/tracon/api/sessions/source", UriKind.Relative)))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        (await DownloadStatusAsync(host, attachmentId)).ShouldBe(HttpStatusCode.NotFound, "the attachment belonged to the source session");
        (await SessionBodyAsync(host, "branch")).ShouldContain(attachmentId.ToString(), Case.Insensitive, customMessage: "the branch keeps the reference, which no longer downloads");
    }

    private static Task<TraconTestHost> StartAsync(TempSqliteDatabase database)
        => TraconTestHost.StartAsync(builder => builder
            .UseSqlite(database.ConnectionString)
            .AddAgent(TestData.Definition()));

    private static async Task RunAsync(TraconTestHost host, AgentRunRequest request)
    {
        using var response = await host.Client.PostAsJsonAsync(new Uri($"/tracon/api/agents/{Agent}/run", UriKind.Relative), request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
    }

    private static async Task BranchAsync(TraconTestHost host, string sessionId, string newSessionId)
    {
        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/sessions/{sessionId}/branch", UriKind.Relative),
            new { newSessionId });

        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    private static async Task WriteAsync(TraconTestHost host, string sessionId, string path, string content)
    {
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = Agent, TenantId = Tenant });

        try
        {
            await host.Services.GetRequiredService<AgentFileStore>()
                .WriteAsync(SessionWorkspacePaths.AgentRoot(Tenant, sessionId, Agent) + "/" + path, content);
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    private static async Task<System.Text.Json.JsonElement> WorkspaceAsync(TraconTestHost host, string sessionId)
    {
        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/{sessionId}/workspace", UriKind.Relative));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private static async Task<string> SessionBodyAsync(TraconTestHost host, string sessionId)
    {
        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/{sessionId}", UriKind.Relative));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        return body;
    }

    private static async Task<Guid> UploadAsync(TraconTestHost host, string sessionId)
    {
        using var content = new MultipartFormDataContent
        {
            { new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01]), "file", "test.png" },
        };

        using var response = await host.Client.PostAsync(
            new Uri($"/tracon/api/attachments?sessionId={Uri.EscapeDataString(sessionId)}", UriKind.Relative),
            content);

        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());

        return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("id").GetGuid();
    }

    private static async Task<HttpStatusCode> DownloadStatusAsync(TraconTestHost host, Guid attachmentId)
    {
        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/attachments/{attachmentId}", UriKind.Relative));

        return response.StatusCode;
    }
}
