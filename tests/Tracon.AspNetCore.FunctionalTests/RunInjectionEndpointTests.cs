using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Verifies authorization, tenant isolation, validation, conflict problem types, audit logging,
/// and status transitions on the run injection HTTP endpoints.
/// </summary>
public sealed class RunInjectionEndpointTests
{
    private const string EnabledAgent = "inj-enabled";
    private const string DisabledAgent = "inj-disabled";
    private const string FactoryAgent = "inj-factory";

    [Fact]
    public async Task Accepted_injection_returns_202_writes_audit_without_text_and_expires_when_run_ends()
    {
        await using var host = await StartHostAsync();
        var runId = await SeedRunAsync(host, EnabledAgent, RunStatus.Running);

        var response = await host.Client.PostAsJsonAsync(
            $"/tracon/api/runs/{runId}/inject",
            new { text = "secret steering note" });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("runId").GetGuid().ShouldBe(runId);
        body.GetProperty("status").GetString().ShouldBe("pending");

        // List shows pending while run is active.
        var list = await host.Client.GetFromJsonAsync<JsonElement>($"/tracon/api/runs/{runId}/injections");
        list.GetArrayLength().ShouldBe(1);
        list[0].GetProperty("status").GetString().ShouldBe("pending");

        // Audit record exists and never stores the injected text.
        var auditEntries = await host.Services.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery
        {
            Action = "run.inject",
            Entity = $"run:{runId}",
        });
        var entry = auditEntries.ShouldHaveSingleItem();
        entry.After.ShouldNotBeNull();
        entry.After!.ShouldNotContain("secret steering note");
        entry.After.ShouldContain("injectionId");

        // Once the run completes without claiming the row, GET reports expired.
        await host.Services.GetRequiredService<IRunStore>().CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        var afterEnd = await host.Client.GetFromJsonAsync<JsonElement>($"/tracon/api/runs/{runId}/injections");
        afterEnd[0].GetProperty("status").GetString().ShouldBe("expired");
    }

    [Fact]
    public async Task Invalid_text_returns_400_and_full_queue_returns_409()
    {
        await using var host = await StartHostAsync();
        var runId = await SeedRunAsync(host, EnabledAgent, RunStatus.Running);

        (await host.Client.PostAsJsonAsync($"/tracon/api/runs/{runId}/inject", new { text = "" }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await host.Client.PostAsJsonAsync($"/tracon/api/runs/{runId}/inject", new { text = "   " }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await host.Client.PostAsJsonAsync($"/tracon/api/runs/{runId}/inject", new { text = new string('x', RunInjection.MaxTextLength + 1) }))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        for (var i = 0; i < RunInjection.MaxPendingPerRun; i++)
        {
            (await host.Client.PostAsJsonAsync($"/tracon/api/runs/{runId}/inject", new { text = $"msg-{i}" }))
                .StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        var overflow = await host.Client.PostAsJsonAsync($"/tracon/api/runs/{runId}/inject", new { text = "overflow" });
        overflow.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await overflow.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("type").GetString().ShouldBe("injection_queue_full");
    }

    [Fact]
    public async Task Disabled_factory_workflow_finished_and_awaiting_approval_runs_return_409()
    {
        await using var host = await StartHostAsync();

        var disabledRun = await SeedRunAsync(host, DisabledAgent, RunStatus.Running);
        await AssertConflictTypeAsync(host, disabledRun, "injection_not_enabled");

        var factoryRun = await SeedRunAsync(host, FactoryAgent, RunStatus.Running);
        await AssertConflictTypeAsync(host, factoryRun, "injection_not_enabled");

        var workflowRun = await SeedRunAsync(host, EnabledAgent, RunStatus.Running, kind: RunKind.Workflow);
        await AssertConflictTypeAsync(host, workflowRun, "injection_not_enabled");

        var completedRun = await SeedRunAsync(host, EnabledAgent, RunStatus.Completed);
        await AssertConflictTypeAsync(host, completedRun, "run_not_running");

        var awaitingRun = await SeedRunAsync(host, EnabledAgent, RunStatus.AwaitingApproval);
        await AssertConflictTypeAsync(host, awaitingRun, "run_not_running");
    }

    [Fact]
    public async Task Cross_tenant_requests_return_404_and_denied_authorization_blocks_inject()
    {
        var denying = new DenyInjectAuthorizationHandler();
        await using var host = await StartHostAsync(authz: denying);

        var tenantARun = await SeedRunAsync(host, EnabledAgent, RunStatus.Running, tenantId: "tenant-a");

        // Default tenant cannot see tenant-a's run.
        (await host.Client.PostAsJsonAsync($"/tracon/api/runs/{tenantARun}/inject", new { text = "hi" }))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await host.Client.GetAsync($"/tracon/api/runs/{tenantARun}/injections"))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Same tenant, but authorization handler denies RunAccess.Inject — same 404 shape as Cancel so existence does not leak.
        var ownRun = await SeedRunAsync(host, EnabledAgent, RunStatus.Running);
        var deniedResponse = await host.Client.PostAsJsonAsync($"/tracon/api/runs/{ownRun}/inject", new { text = "hi" });
        deniedResponse.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        denying.LastAccess.ShouldBe(RunAccess.Inject);
    }

    [Fact]
    public async Task A_key_without_RunsWrite_gets_403_on_inject_and_can_list_with_RunsRead()
    {
        await using var host = await StartHostAsync();
        var runId = await SeedRunAsync(host, EnabledAgent, RunStatus.Running);
        var keys = host.Services.GetRequiredService<IApiKeyStore>();
        var readOnlyKey = (await keys.CreateAsync(new ApiKeyDraft
        {
            TenantId = FixedTenantContext.Default.TenantId,
            Name = "reader-only",
            Scopes = [ApiKeyScope.RunsRead],
        })).PlaintextKey;
        var writeKey = (await keys.CreateAsync(new ApiKeyDraft
        {
            TenantId = FixedTenantContext.Default.TenantId,
            Name = "writer",
            Scopes = [ApiKeyScope.RunsWrite, ApiKeyScope.RunsRead],
        })).PlaintextKey;

        using var deniedPost = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/runs/{runId}/inject")
        {
            Content = JsonContent.Create(new { text = "should-be-blocked" }),
        };
        deniedPost.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", readOnlyKey);
        (await host.Client.SendAsync(deniedPost)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var allowedPost = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/runs/{runId}/inject")
        {
            Content = JsonContent.Create(new { text = "allowed" }),
        };
        allowedPost.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", writeKey);
        (await host.Client.SendAsync(allowedPost)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        using var allowedGet = new HttpRequestMessage(HttpMethod.Get, $"/tracon/api/runs/{runId}/injections");
        allowedGet.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", readOnlyKey);
        (await host.Client.SendAsync(allowedGet)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task AssertConflictTypeAsync(TraconTestHost host, Guid runId, string expectedType)
    {
        var response = await host.Client.PostAsJsonAsync($"/tracon/api/runs/{runId}/inject", new { text = "steer" });
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("type").GetString().ShouldBe(expectedType);
    }

    private static async Task<Guid> SeedRunAsync(
        TraconTestHost host,
        string agentName,
        RunStatus status,
        RunKind kind = RunKind.Agent,
        string? tenantId = null)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var id = Guid.NewGuid();
        var effectiveTenant = tenantId ?? FixedTenantContext.Default.TenantId;

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = id,
            AgentName = agentName,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = effectiveTenant,
            Kind = kind,
        });

        if (status is not (RunStatus.Queued or RunStatus.Running))
        {
            await runs.CompleteRunAsync(new RunCompletion
            {
                RunId = id,
                Status = status,
                CompletedAt = DateTimeOffset.UtcNow,
            });
        }

        return id;
    }

    private static Task<TraconTestHost> StartHostAsync(IRunAuthorizationHandler? authz = null)
        => TraconTestHost.StartAsync(
            configureServices: services =>
            {
                if (authz is not null)
                {
                    services.AddSingleton(authz);
                }
            },
            configureTracon: builder =>
            {
                builder.AddAgent(new AgentDefinition
                {
                    Name = EnabledAgent,
                    Description = "Enabled",
                    Instructions = "Hi",
                    Model = new ModelBinding { Provider = "echo", Model = "fake-model" },
                    AllowMessageInjection = true,
                    Origin = AgentDefinitionOrigin.Code,
                });
                builder.AddAgent(new AgentDefinition
                {
                    Name = DisabledAgent,
                    Description = "Disabled",
                    Instructions = "Hi",
                    Model = new ModelBinding { Provider = "echo", Model = "fake-model" },
                    AllowMessageInjection = false,
                    Origin = AgentDefinitionOrigin.Code,
                });
                builder.AddAgent(
                    FactoryAgent,
                    _ => EchoAgentFactory.Create());
            });

    private static class EchoAgentFactory
    {
        public static ChatClientAgent Create()
            => new(new FakeEchoChatClient(), name: FactoryAgent);
    }

    private sealed class FakeEchoChatClient : Microsoft.Extensions.AI.IChatClient
    {
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            Microsoft.Extensions.AI.ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new Microsoft.Extensions.AI.ChatResponse(
                new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            Microsoft.Extensions.AI.ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield return new Microsoft.Extensions.AI.ChatResponseUpdate(Microsoft.Extensions.AI.ChatRole.Assistant, "ok");
        }
    }

    private sealed class DenyInjectAuthorizationHandler : IRunAuthorizationHandler
    {
        public RunAccess? LastAccess { get; private set; }

        public ValueTask<RunAuthorizationResult> AuthorizeRunAsync(RunAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            LastAccess = request.Access;
            return ValueTask.FromResult(request.Access == RunAccess.Inject
                ? RunAuthorizationResult.Deny("Injection denied by policy.")
                : RunAuthorizationResult.Allow());
        }

        public ValueTask<RunAuthorizationResult> AuthorizeSessionAsync(SessionAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(RunAuthorizationResult.Allow());
    }
}
