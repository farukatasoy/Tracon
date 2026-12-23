using System.Net;
using System.Net.Http.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
// Same rationale as AgentExtensionRunTests.cs: the package's Tracon.Testing.TraconTestHost and
// this project's own TraconTestHost share a name.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The file memory of an agent belongs to its name, not to a session or a data subject: deleting a session, a data
/// subject or the agent does not reach it. Only the explicit erasure of the agent's file memory does.
/// </summary>
/// <remarks>
/// The claim crosses the HTTP boundary (the erasure and the agent delete are the endpoints a consumer calls), the DI
/// boundary (the file store is the host's registration) and the store (the directory of the tenant and the name). It
/// runs over SQLite, where an erasure deletes the session rows of the subject too. A store unit test answers none of
/// them.
/// </remarks>
public sealed class AgentFileMemoryTests
{
    private const string ProviderName = "file-memory-model";
    private const string AgentName = "noter";
    private const string Kept = "colour.md: the favourite colour is teal";

    [Fact]
    public async Task File_memory_outlives_a_data_subject_deletion_and_an_agent_created_again_under_the_same_name_reads_it()
    {
        var provider = new FakeModelProvider(ProviderName).ForModel("notes-1", static cfg => cfg.EchoesUserMessage());

        using var database = new TempSqliteDatabase("file-memory-outlives");
        await using var host = await TraconTestHost.StartAsync(
            builder => builder
                .UseSqlite(database.ConnectionString)
                .AddModelProvider(provider),
            configureServices: static services =>
                services.AddSingleton<IDataSubjectResolver>(new SessionOfTheSubjectResolver()));

        await CreateAsync(host);
        await RunAsync(host, "ada-session");

        // What the agent wrote to its file memory in that session, under the directory of the tenant and the name.
        await WriteMemoryAsync(host);

        using (var erased = await host.Client.DeleteAsync(new Uri("/tracon/api/data-subjects/ada?dryRun=false", UriKind.Relative)))
        {
            erased.StatusCode.ShouldBe(HttpStatusCode.OK, await erased.Content.ReadAsStringAsync());
        }

        (await host.Services.GetRequiredService<ISessionStore>().GetAsync("ada-session"))
            .ShouldBeNull("the erasure took the session of the subject");
        (await ReadMemoryAsync(host)).ShouldBe(Kept, "an erasure does not reach the file memory");

        using (var deleted = await host.Client.DeleteAsync(new Uri($"/tracon/api/agents/{AgentName}", UriKind.Relative)))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        (await ReadMemoryAsync(host)).ShouldBe(Kept, "deleting the agent does not reach the file memory");

        await CreateAsync(host);
        await RunAsync(host, "another-session");

        string.Join("\n", provider.Requests[^1].Messages.Select(static message => message.Text))
            .ShouldContain(Kept, Case.Sensitive, "the agent created again under the name reads the file memory of the name");
    }

    private const string MemoryPath = "default/" + AgentName + "/memories.md";

    private static async Task WriteMemoryAsync(TraconTestHost host)
    {
        using var run = InRun();
        await host.Services.GetRequiredService<AgentFileStore>().WriteAsync(MemoryPath, Kept);
    }

    private static async Task<string?> ReadMemoryAsync(TraconTestHost host)
    {
        using var run = InRun();
        return await host.Services.GetRequiredService<AgentFileStore>().ReadAsync(MemoryPath);
    }

    /// <summary>The SQL file store reads the agent from the run in scope, as it does inside a run of the agent.</summary>
    private static RunInScope InRun()
    {
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = AgentName, TenantId = "default" });

        return new RunInScope();
    }

    private static async Task CreateAsync(TraconTestHost host)
    {
        using var created = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents", UriKind.Relative),
            new AgentDefinitionRequest
            {
                Name = AgentName,
                Instructions = "Keep notes.",
                Model = new ModelBinding { Provider = ProviderName, Model = "notes-1" },
                Memory = new MemorySettings { EnableFileMemory = true },
            });

        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
    }

    private static async Task RunAsync(TraconTestHost host, string sessionId)
    {
        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative),
            new AgentRunRequest { Message = "hello", SessionId = sessionId });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
    }

    private readonly struct RunInScope : IDisposable
    {
        public void Dispose() => TraconRunContext.SetCurrent(null);
    }

    /// <summary>The subject "ada" owns the session "ada-session".</summary>
    private sealed class SessionOfTheSubjectResolver : IDataSubjectResolver
    {
        public ValueTask<DataSubjectScope> ResolveAsync(string subjectId, string tenantId, CancellationToken cancellationToken = default)
            => new(new DataSubjectScope { SessionIds = [$"{subjectId}-session"], RunIds = [], ConversationIds = [] });
    }
}
