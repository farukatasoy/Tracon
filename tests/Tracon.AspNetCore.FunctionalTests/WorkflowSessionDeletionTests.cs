using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
// Same rationale as AgentExtensionRunTests.cs: the package's Tracon.Testing.TraconTestHost and
// this project's own TraconTestHost share a name.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <c>DELETE /api/sessions/{id}</c> on a workflow's session: an id no session record carries, anchored by the root workflow
/// runs that carry it. The delete erases what the workflow's agent steps kept under it (conversation memory, session workspace
/// files) and leaves the runs.
/// </summary>
/// <remarks>
/// Each test crosses the HTTP boundary (the id, the user and the tenant come from the request), the DI boundary (the erasers
/// are the host's registrations) and the store boundary (the vector store, the file store and the run store).
/// </remarks>
public sealed class WorkflowSessionDeletionTests
{
    private const string Collection = "workflow_session_memory";
    private const string UserHeader = "X-Test-User";
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string ProviderName = "workflow-session-model";
    private const string Agent = "memory-agent";
    private const string Workflow = "memory-chain";

    [Fact]
    public async Task Delete_erases_the_memory_and_the_files_a_workflow_step_kept()
    {
        var store = new InMemoryVectorStore();
        await using var host = await StartAsync(store);

        await RunWorkflowAsync(host, "ada", "wf-1", "My favourite colour is teal.");
        await RunWorkflowAsync(host, "ada", "wf-2", "My favourite colour is plum.");
        await WriteFileAsync(host, "default", "wf-1");
        await WriteFileAsync(host, "default", "wf-2");

        SessionsOf(store).Order(StringComparer.Ordinal).ToList().ShouldBe(new List<string?> { "wf-1", "wf-2" }, "the workflow step remembered under its workflow's session");
        (await FilesAsync(host, "default", "wf-1")).ShouldBe(1);

        using (var deleted = await DeleteAsync(host, "wf-1"))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
        }

        SessionsOf(store).ShouldBe(new List<string?> { "wf-2" }, "another workflow session keeps its memory");
        (await FilesAsync(host, "default", "wf-1")).ShouldBe(0);
        (await FilesAsync(host, "default", "wf-2")).ShouldBe(1, "another workflow session keeps its files");

        // The runs stay: they are the run history, and the session is still anchored by them.
        (await WorkflowRunsAsync(host, "wf-1")).ShouldNotBeEmpty();
        (await host.Services.GetRequiredService<ISessionStore>().GetAsync("wf-1")).ShouldBeNull("a workflow step never writes a session record");

        store.Dispose();
    }

    [Theory]
    [InlineData(RunStatus.Running)]
    [InlineData(RunStatus.Queued)]
    [InlineData(RunStatus.AwaitingInput)]
    [InlineData(RunStatus.AwaitingApproval)]
    public async Task A_live_workflow_session_answers_409_and_keeps_its_copies(RunStatus status)
    {
        var store = new InMemoryVectorStore();
        await using var host = await StartAsync(store);

        await WorkflowSessionSeed.RunAsync(host, "wf-live", RunStatus.Completed, userId: "ada");
        var live = await WorkflowSessionSeed.RunAsync(host, "wf-live", status, userId: "ada");
        await SeedMemoryAsync(store, "default", "ada", "wf-live", "kept");
        await WriteFileAsync(host, "default", "wf-live");

        using var response = await DeleteAsync(host, "wf-live");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        var problem = await TraconTestHost.ReadJsonAsync(response);
        problem.GetProperty("activeRunIds").EnumerateArray().Select(static id => id.GetGuid()).ShouldBe([live]);

        SessionsOf(store).ShouldBe(["wf-live"]);
        (await FilesAsync(host, "default", "wf-live")).ShouldBe(1);

        store.Dispose();
    }

    [Fact]
    public async Task An_id_no_run_and_no_session_carries_answers_404_and_erases_nothing()
    {
        var store = new InMemoryVectorStore();
        await using var host = await StartAsync(store);

        // Copies under an id nothing anchors (a store filled by hand): no anchor, nothing is the caller's to delete.
        await SeedMemoryAsync(store, "default", "ada", "no-such", "kept");
        await WriteFileAsync(host, "default", "no-such");

        using var response = await DeleteAsync(host, "no-such");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        SessionsOf(store).ShouldBe(["no-such"]);
        (await FilesAsync(host, "default", "no-such")).ShouldBe(1);

        store.Dispose();
    }

    [Fact]
    public async Task A_delete_never_touches_another_tenant_with_the_same_id()
    {
        var store = new InMemoryVectorStore();
        await using var host = await StartAsync(store);

        await WorkflowSessionSeed.RunAsync(host, "wf-shared", userId: "ada", tenantId: "default");
        await WorkflowSessionSeed.RunAsync(host, "wf-shared", userId: "ada", tenantId: "other");
        await SeedMemoryAsync(store, "default", "ada", "wf-shared", "default copy");
        await SeedMemoryAsync(store, "other", "ada", "wf-shared", "other copy");
        await WriteFileAsync(host, "default", "wf-shared");
        await WriteFileAsync(host, "other", "wf-shared");

        using (var deleted = await DeleteAsync(host, "wf-shared"))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
        }

        store.Records(Collection).Select(static record => (string?)record["ApplicationId"]).ShouldBe(["other"]);
        (await FilesAsync(host, "default", "wf-shared")).ShouldBe(0);
        (await FilesAsync(host, "other", "wf-shared")).ShouldBe(1, "another tenant's session with the same id keeps its files");

        // A tenant whose runs never carried the id has nothing to delete, though other tenants' runs carry it.
        using var foreign = await DeleteAsync(host, "wf-shared", tenant: "third");
        foreign.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await FilesAsync(host, "other", "wf-shared")).ShouldBe(1);

        store.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failing_eraser_fails_the_call_and_a_repeat_finishes(bool cancels)
    {
        var store = new InMemoryVectorStore();
        var eraser = new FailingEraser();
        await using var host = await StartAsync(store, services => services.AddSingleton<ISubjectContentEraser>(eraser));

        await WorkflowSessionSeed.RunAsync(host, "wf-1", userId: "ada");
        await SeedMemoryAsync(store, "default", "ada", "wf-1", "kept");
        await WriteFileAsync(host, "default", "wf-1");

        eraser.Failure = cancels
            ? new OperationCanceledException("The request was canceled during the delete.")
            : new InvalidOperationException("The copy store is down.");

        HttpResponseMessage? failed = null;

        try
        {
            failed = await DeleteAsync(host, "wf-1");
        }
        catch (Exception failure) when (failure is InvalidOperationException or OperationCanceledException)
        {
            // The test server hands an unhandled failure to the client instead of a 500.
        }

        using (failed)
        {
            failed?.IsSuccessStatusCode.ShouldBeFalse("a delete that did not finish must not report success");
        }

        eraser.Failure = null;

        using (var repeated = await DeleteAsync(host, "wf-1"))
        {
            repeated.StatusCode.ShouldBe(HttpStatusCode.NoContent, "the runs still anchor the session, so a repeat finds it and finishes");
        }

        SessionsOf(store).ShouldBeEmpty();
        (await FilesAsync(host, "default", "wf-1")).ShouldBe(0);

        store.Dispose();
    }

    [Fact]
    public async Task A_workflow_started_during_the_delete_keeps_its_anchor()
    {
        var store = new InMemoryVectorStore();
        var racer = new StartingEraser();
        await using var host = await StartAsync(store, services => services.AddSingleton<ISubjectContentEraser>(racer));
        racer.Host = host;

        await WorkflowSessionSeed.RunAsync(host, "wf-race", userId: "ada");

        using (var deleted = await DeleteAsync(host, "wf-race"))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
        }

        // The run that started while the copies were erased is a root workflow run of the session: whatever it keeps is
        // anchored by it, and a later delete finds the session, waits for the run and then erases it.
        racer.Started.ShouldNotBeNull();
        (await WorkflowRunsAsync(host, "wf-race")).Select(static run => run.Id).ShouldContain(racer.Started.Value);

        using var again = await DeleteAsync(host, "wf-race");
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        store.Dispose();
    }

    [Fact]
    public async Task A_live_run_past_the_first_page_of_runs_still_answers_409()
    {
        var store = new InMemoryVectorStore();
        await using var host = await StartAsync(store);
        var start = DateTimeOffset.UtcNow.AddHours(-1);

        // The oldest run is the live one; 205 finished runs started after it fill more than one page of the read.
        var live = await WorkflowSessionSeed.RunAsync(host, "wf-many", RunStatus.AwaitingInput, userId: "ada", startedAt: start);

        for (var index = 1; index <= 205; index++)
        {
            await WorkflowSessionSeed.RunAsync(host, "wf-many", userId: "ada", startedAt: start.AddSeconds(index));
        }

        using var response = await DeleteAsync(host, "wf-many");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        (await TraconTestHost.ReadJsonAsync(response)).GetProperty("activeRunIds").EnumerateArray()
            .Select(static id => id.GetGuid()).ShouldBe([live]);

        store.Dispose();
    }

    [Fact]
    public async Task A_session_with_a_record_still_deletes_its_memory_and_its_files()
    {
        var store = new InMemoryVectorStore();
        await using var host = await StartAsync(store);

        using (var run = await PostAgentRunAsync(host, "ada", "agent-session", "My favourite colour is teal."))
        {
            run.StatusCode.ShouldBe(HttpStatusCode.OK, await run.Content.ReadAsStringAsync());
            _ = await run.Content.ReadAsStringAsync();
        }

        await WriteFileAsync(host, "default", "agent-session");
        SessionsOf(store).ShouldBe(["agent-session"]);

        using (var deleted = await DeleteAsync(host, "agent-session"))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
        }

        SessionsOf(store).ShouldBeEmpty();
        (await FilesAsync(host, "default", "agent-session")).ShouldBe(0);

        store.Dispose();
    }

    internal static async Task SeedMemoryAsync(InMemoryVectorStore store, string tenant, string user, string session, string content)
    {
        using var collection = store.GetDynamicCollection(Collection, ConversationMemorySchema.CreateDefinition(8));
        await collection.EnsureCollectionExistsAsync();
        await collection.UpsertAsync(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Key"] = Guid.NewGuid(),
            ["Role"] = "user",
            ["MessageId"] = null,
            ["AuthorName"] = null,
            ["ApplicationId"] = tenant,
            ["AgentId"] = Agent,
            ["UserId"] = user,
            ["SessionId"] = session,
            ["Content"] = content,
            ["CreatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["ContentEmbedding"] = content,
        });
    }

    private static List<string?> SessionsOf(InMemoryVectorStore store)
        => store.Records(Collection).Select(static record => (string?)record["SessionId"]).Distinct(StringComparer.Ordinal).ToList();

    private static async Task WriteFileAsync(TraconTestHost host, string tenant, string session)
    {
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = Agent });

        try
        {
            await host.Services.GetRequiredService<AgentFileStore>()
                .WriteAsync(SessionWorkspacePaths.AgentRoot(tenant, session, Agent) + "/notes.md", "kept in the session");
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    private static async Task<int> FilesAsync(TraconTestHost host, string tenant, string session)
        => await host.Services.GetRequiredService<AgentFileStore>()
            .ReadAsync(SessionWorkspacePaths.AgentRoot(tenant, session, Agent) + "/notes.md") is null ? 0 : 1;

    private static async Task<IReadOnlyList<RunRecord>> WorkflowRunsAsync(TraconTestHost host, string session)
        => await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery
        {
            TenantId = "default",
            SessionId = session,
            Kind = RunKind.Workflow,
            OnlyRootRuns = true,
            Take = 500,
        });

    private static Task<HttpResponseMessage> DeleteAsync(TraconTestHost host, string session, string? tenant = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, new Uri($"/tracon/api/sessions/{session}", UriKind.Relative));
        request.Headers.Add(UserHeader, "ada");

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        return host.Client.SendAsync(request);
    }

    private static async Task RunWorkflowAsync(TraconTestHost host, string user, string session, string message)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/workflows/{Workflow}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new WorkflowRunHttpRequest { Message = message, SessionId = session }),
        };
        request.Headers.Add(UserHeader, user);

        using var response = await host.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
    }

    private static Task<HttpResponseMessage> PostAgentRunAsync(TraconTestHost host, string user, string session, string message)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{Agent}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = message, SessionId = session }),
        };
        request.Headers.Add(UserHeader, user);

        return host.Client.SendAsync(request);
    }

    private static async Task<TraconTestHost> StartAsync(InMemoryVectorStore store, Action<IServiceCollection>? configureServices = null)
    {
        var provider = new FakeModelProvider(ProviderName).ForModel("memory-1", static cfg => cfg.EchoesUserMessage());

        var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.UseConversationMemory(static options =>
                {
                    options.CollectionName = Collection;
                    options.VectorDimensions = 8;
                });
                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                });
                builder.AddModelProvider(provider);
                builder.AddAgent(new AgentDefinition
                {
                    Name = Agent,
                    Instructions = "Reply briefly.",
                    Model = new ModelBinding { Provider = ProviderName, Model = "memory-1" },
                    Memory = new MemorySettings { EnableConversationMemory = true },
                    Workspace = new WorkspaceSettings { Enabled = true },
                    Origin = AgentDefinitionOrigin.Code,
                });
                builder.UseWorkflows();
            },
            configureServices: services =>
            {
                services.AddHttpContextAccessor();
                services.AddSingleton<VectorStore>(store);
                services.AddSingleton<IRunAttributionContext>(static provider =>
                    new HeaderAttribution(provider.GetRequiredService<IHttpContextAccessor>()));
                configureServices?.Invoke(services);
            });

        using var saved = await host.Client.PutAsJsonAsync(
            $"/tracon/api/workflows/{Workflow}",
            new WorkflowSaveRequest { Kind = WorkflowKind.Sequential, AgentNames = [Agent] });

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        return host;
    }

    /// <summary>Answers from the request's user header; outside a request, from the ambient scope Tracon opens.</summary>
    private sealed class HeaderAttribution(IHttpContextAccessor accessor) : IRunAttributionContext
    {
        public string? UserId => accessor.HttpContext is { } context
            ? (context.Request.Headers.TryGetValue(UserHeader, out var user) && user.ToString() is { Length: > 0 } value ? value : null)
            : AmbientRunAttributionScope.CurrentUserId;

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    /// <summary>A store of the host's own that holds a copy of a session's content and fails on demand.</summary>
    private sealed class FailingEraser : ISubjectContentEraser
    {
        public Exception? Failure { get; set; }

        public string Target => "failing_copy";

        public ValueTask<int> CountAsync(string tenantId, IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
            => ValueTask.FromResult(0);

        public ValueTask<int> EraseAsync(string tenantId, IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
            => Failure is { } failure ? throw failure : ValueTask.FromResult(0);

        public ValueTask WriteExportAsync(
            string tenantId, IReadOnlyList<string> sessionIds, Utf8JsonWriter writer, CancellationToken cancellationToken)
        {
            writer.WriteStartArray(Target);
            writer.WriteEndArray();

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A copy store whose erase lets a new workflow run start under the same session, the race a delete can meet.</summary>
    private sealed class StartingEraser : ISubjectContentEraser
    {
        public TraconTestHost? Host { get; set; }

        public Guid? Started { get; private set; }

        public string Target => "racing_copy";

        public ValueTask<int> CountAsync(string tenantId, IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
            => ValueTask.FromResult(0);

        public async ValueTask<int> EraseAsync(string tenantId, IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
        {
            if (Host is { } host && Started is null)
            {
                Started = await WorkflowSessionSeed.RunAsync(host, sessionIds[0], RunStatus.Running, userId: "ada", tenantId: tenantId);
            }

            return 0;
        }

        public ValueTask WriteExportAsync(
            string tenantId, IReadOnlyList<string> sessionIds, Utf8JsonWriter writer, CancellationToken cancellationToken)
        {
            writer.WriteStartArray(Target);
            writer.WriteEndArray();

            return ValueTask.CompletedTask;
        }
    }
}
#pragma warning restore MAAI001
