using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// On a host that registers its own <see cref="IRunAttributionContext"/>, a background run is recorded, charged and
/// authorized as the user who started the work, not as whatever that context answers outside a request.
/// </summary>
/// <remarks>
/// <para>
/// The context here reads the user from a request header and answers with a fixed service identity (<c>svc</c>) when
/// there is no request, as a context bound to a service account does. It does NOT look at
/// <see cref="AmbientRunAttributionScope"/>. A worker replays the queued identity through that scope; the reader used to
/// read the registered context first, so a queued run's row, its tool authorization and its quota entry went to
/// <c>svc</c>. An open scope now wins on every read.
/// </para>
/// <para>
/// The cases cross the HTTP request, the job payload, the worker and the run pipeline, so they run through the real host.
/// </para>
/// </remarks>
public sealed class RunAttributionPrecedenceTests
{
    private const string UserHeader = "X-Test-User";
    private const string Tool = "lookup_order";

    [Fact]
    public async Task A_queued_run_is_recorded_authorized_and_charged_as_the_user_who_queued_it()
    {
        var authorized = new ConcurrentQueue<string?>();
        AgentRunScope? seenByTool = null;
        var quota = new RecordingQuotaStore();

        await using var host = await StartAsync(
            builder => builder
                .AddModelProvider(new FakeModelProvider("precedence-model").CallsTool(Tool, new { orderId = "ORD-7" }).EchoesLastToolResult())
                .AddTool(
                    (Func<string, string>)(orderId =>
                    {
                        seenByTool = TraconRunContext.Current;

                        return $"{orderId} found.";
                    }),
                    name: Tool,
                    description: "Looks up an order.")
                .AddAgent(new AgentDefinition
                {
                    Name = "clerk",
                    Instructions = "Answer.",
                    Model = new ModelBinding { Provider = "precedence-model", Model = "precedence-1" },
                    ToolNames = [Tool],
                }),
            services =>
            {
                services.AddSingleton<IToolAuthorizationHandler>(new RecordingToolAuthorization(authorized));
                services.AddSingleton<IQuotaStore>(quota);
            });

        await SaveTokenRuleAsync(host);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/agents/clerk/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "find the order", SessionId = "precedence-session" }),
        };
        request.Headers.Add("Prefer", "respond-async");
        request.Headers.Add(UserHeader, "ada");

        using var accepted = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var runId = (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
        var run = await host.WaitForTerminalRunAsync(runId);

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        run.UserId.ShouldBe("ada");

        seenByTool.ShouldNotBeNull().UserId.ShouldBe("ada", "the tool's run context");
        authorized.ShouldNotBeEmpty();
        authorized.ShouldAllBe(static user => user == "ada", "the tool authorization handler's input");

        await WaitUntil.TrueAsync(() => quota.Entries.Any(entry => entry.RunId == runId), "the run's quota entry");
        quota.Entries.Where(entry => entry.RunId == runId).ShouldAllBe(static entry => entry.UserId == "ada", "the quota entry's user");
    }

    [Fact]
    public async Task A_workflow_queued_by_code_runs_as_the_user_whose_scope_queued_it()
    {
        AgentRunScope? seen = null;

        await using var host = await StartAsync(
            builder => builder
                .AddAgent(TestData.Definition("writer"))
                .UseWorkflows()
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>(
                    "probe",
                    _ => (messages, _, _) =>
                    {
                        seen = TraconRunContext.Current;

                        return new ValueTask<List<ChatMessage>>(messages);
                    }),
            static _ => { });

        using (var saved = await host.Client.PutAsJsonAsync(
                   "/tracon/api/workflows/precedence",
                   new WorkflowSaveRequest
                   {
                       Kind = WorkflowKind.Sequential,
                       Nodes =
                       [
                           new WorkflowNodeReference { Name = "writer", Kind = WorkflowNodeKind.Agent },
                           new WorkflowNodeReference { Name = "probe", Kind = WorkflowNodeKind.Function },
                       ],
                   },
                   TestContext.Current.CancellationToken))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        JobRecord job;

        using (AmbientRunAttributionScope.Begin("ada", null))
        {
            job = await host.Services.GetRequiredService<IJobDispatcher>().EnqueueAsync(
                new JobRequest
                {
                    TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
                    HandlerKey = JobHandlerKeys.Workflow,
                    TargetName = "precedence",
                    Items = ["hello"],
                },
                TestContext.Current.CancellationToken);
        }

        await WaitUntil.ValueAsync(
            async () => (await host.Services.GetRequiredService<IJobStore>().GetAsync(job.TenantId, job.Id, TestContext.Current.CancellationToken))!,
            static current => current.Status is JobStatus.Completed or JobStatus.Failed,
            "the workflow job to finish");

        seen.ShouldNotBeNull().UserId.ShouldBe("ada");

        var runs = await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { Take = 20, OnlyRootRuns = false }, TestContext.Current.CancellationToken);

        runs.ShouldNotBeEmpty();
        runs.ShouldAllBe(static run => run.UserId == "ada", "the workflow root and its agent step");
    }

    private static Task<TraconTestHost> StartAsync(Action<ITraconBuilder> configureTracon, Action<IServiceCollection> configureServices)
        => TraconTestHost.StartAsync(
            tracon =>
            {
                configureTracon(tracon);
                tracon.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: services =>
            {
                services.AddHttpContextAccessor();

                // Registered BEFORE Tracon's own TryAdd, the way a consumer binding its identity pipeline would.
                services.AddSingleton<IRunAttributionContext>(static provider =>
                    new ServiceAccountAttribution(provider.GetRequiredService<IHttpContextAccessor>()));
                configureServices(services);
            });

    private static async Task SaveTokenRuleAsync(TraconTestHost host)
        => await host.Services.GetRequiredService<IQuotaStore>().SaveAsync(new QuotaDefinition
        {
            Id = Guid.NewGuid(),
            TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
            Period = QuotaPeriod.Daily,
            MaxRuns = 1000,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    /// <summary>The user of the request's header; outside a request, a fixed service identity. Never the ambient scope.</summary>
    private sealed class ServiceAccountAttribution(IHttpContextAccessor accessor) : IRunAttributionContext
    {
        public string? UserId => accessor.HttpContext is { } http
            ? http.Request.Headers.TryGetValue(UserHeader, out var user) ? user.ToString() : null
            : "svc";

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    private sealed class RecordingToolAuthorization(ConcurrentQueue<string?> users) : IToolAuthorizationHandler
    {
        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            users.Enqueue(request.UserId);

            return ValueTask.FromResult(ToolAuthorizationResult.Allow());
        }
    }

    private sealed class RecordingQuotaStore : IQuotaStore
    {
        private readonly InMemoryQuotaStore _inner = new();

        public ConcurrentQueue<QuotaConsumption> Entries { get; } = new();

        public ValueTask AddUsageAsync(QuotaConsumption consumption, IReadOnlyDictionary<QuotaPeriod, DateOnly> periodStarts, CancellationToken cancellationToken = default)
        {
            Entries.Enqueue(consumption);

            return _inner.AddUsageAsync(consumption, periodStarts, cancellationToken);
        }

        public ValueTask<IReadOnlyList<QuotaDefinition>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => _inner.ListAsync(tenantId, cancellationToken);

        public ValueTask<QuotaDefinition?> GetAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => _inner.GetAsync(tenantId, id, cancellationToken);

        public ValueTask<QuotaDefinition> SaveAsync(QuotaDefinition definition, CancellationToken cancellationToken = default)
            => _inner.SaveAsync(definition, cancellationToken);

        public ValueTask<bool> DeleteAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => _inner.DeleteAsync(tenantId, id, cancellationToken);

        public ValueTask<IReadOnlyList<QuotaUsageRecord>> GetUsageAsync(QuotaUsageQuery query, CancellationToken cancellationToken = default)
            => _inner.GetUsageAsync(query, cancellationToken);

        public ValueTask<bool> TryClaimThresholdNotificationAsync(
            string tenantId,
            string agentName,
            QuotaPeriod period,
            DateOnly periodStart,
            QuotaMetric metric,
            int thresholdPercent,
            CancellationToken cancellationToken = default)
            => _inner.TryClaimThresholdNotificationAsync(tenantId, agentName, period, periodStart, metric, thresholdPercent, cancellationToken);
    }
}
