using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Covers run injection edge cases across privacy settings, content guards, fallback restarts,
/// and continued runs.
/// </summary>
public sealed class RunInjectionScenarioTests
{
    private const string AgentName = "inject-scenario";

    [Fact]
    public async Task RecordRunInput_false_omits_text_from_run_injected_event()
    {
        await using var server = await ScriptedChatCompletionsServer.StartAsync();
        server.ThenCalls("step", "{}").ThenAnswers("done");

        const string secret = "sensitive-user-steering";
        IServiceProvider? root = null;
        Guid? runId = null;

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.Configure(options => options.RunRecording.RecordRunInput = false);
                builder.UseOpenAI(options =>
                {
                    options.ApiKey = "scripted-key";
                    options.Endpoint = server.BaseAddress;
                });
                builder.AddTool(
                    (Func<Task<string>>)(async () =>
                    {
                        runId = TraconRunContext.CurrentRunId!.Value;
                        using var scope = root!.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<IRunInjectionService>().InjectAsync(runId.Value, secret);
                        return "ok";
                    }),
                    name: "step",
                    description: "Triggers steering injection.");
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Description = "Agent",
                    Instructions = "Work.",
                    Model = new ModelBinding { Provider = "openai", Model = "gpt-test" },
                    ToolNames = ["step"],
                    AllowMessageInjection = true,
                    Origin = AgentDefinitionOrigin.Code,
                });
            });

        root = host.Services;
        var catalog = host.Services.GetRequiredService<IAgentCatalog>();
        var agent = (await catalog.ResolveAsync(AgentName))!;
        await agent.RunAsync("start");

        var events = new List<RunEvent>();
        await foreach (var ev in host.Services.GetRequiredService<IRunStore>().ReadEventsAsync(runId!.Value))
        {
            events.Add(ev);
        }

        var injected = events.Single(static e => e.Type == RunEventType.Custom && string.Equals(e.CustomType, RunEventCustomTypes.RunInjected, StringComparison.Ordinal));
        injected.Text!.ShouldNotContain(secret);
        injected.Payload.ShouldNotBeNull();
        injected.Payload!.ShouldNotContain(secret);

        using var doc = JsonDocument.Parse(injected.Payload);
        doc.RootElement.GetProperty("length").GetInt32().ShouldBe(secret.Length);
        doc.RootElement.TryGetProperty("text", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Content_guard_inspects_injected_user_message()
    {
        await using var server = await ScriptedChatCompletionsServer.StartAsync();
        server.ThenCalls("step", "{}").ThenAnswers("should-not-reach");

        var guard = new RecordingGuard();
        IServiceProvider? root = null;

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseOpenAI(options =>
                {
                    options.ApiKey = "scripted-key";
                    options.Endpoint = server.BaseAddress;
                });
                builder.AddContentGuard(guard);
                builder.AddTool(
                    (Func<Task<string>>)(async () =>
                    {
                        var runId = TraconRunContext.CurrentRunId!.Value;
                        using var scope = root!.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<IRunInjectionService>().InjectAsync(runId, "forbidden-phrase");
                        return "ok";
                    }),
                    name: "step",
                    description: "Triggers steering injection.");
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Description = "Agent",
                    Instructions = "Work.",
                    Model = new ModelBinding { Provider = "openai", Model = "gpt-test" },
                    ToolNames = ["step"],
                    AllowMessageInjection = true,
                    Origin = AgentDefinitionOrigin.Code,
                });
            });

        root = host.Services;
        var agent = (await host.Services.GetRequiredService<IAgentCatalog>().ResolveAsync(AgentName))!;
        await agent.RunAsync("start");

        guard.SeenTexts.Any(static t => t.Contains("forbidden-phrase", StringComparison.Ordinal)).ShouldBeTrue();
    }

    [Fact]
    public async Task Continuation_run_reinjects_delivered_and_claims_pending_from_source_run()
    {
        await using var server = await ScriptedChatCompletionsServer.StartAsync();
        server.ThenAnswers("continued-ok");

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseOpenAI(options =>
                {
                    options.ApiKey = "scripted-key";
                    options.Endpoint = server.BaseAddress;
                });
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Description = "Agent",
                    Instructions = "Work.",
                    Model = new ModelBinding { Provider = "openai", Model = "gpt-test" },
                    AllowMessageInjection = true,
                    Origin = AgentDefinitionOrigin.Code,
                });
            });

        var tenant = FixedTenantContext.Default.TenantId;
        var runs = host.Services.GetRequiredService<IRunStore>();
        var injections = host.Services.GetRequiredService<IRunInjectionStore>();
        var sourceRunId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-1);

        await runs.StartRunAsync(new RunStartInfo { RunId = sourceRunId, AgentName = AgentName, StartedAt = t0, TenantId = tenant });
        await injections.EnqueueAsync(new RunInjection
        {
            Id = Guid.NewGuid(),
            RunId = sourceRunId,
            TenantId = tenant,
            Text = "already-delivered-note",
            CreatedAt = t0,
        });
        await injections.ClaimPendingAsync(tenant, [sourceRunId], t0.AddSeconds(5));
        await injections.EnqueueAsync(new RunInjection
        {
            Id = Guid.NewGuid(),
            RunId = sourceRunId,
            TenantId = tenant,
            Text = "still-pending-note",
            CreatedAt = t0.AddSeconds(10),
        });

        var agent = (await host.Services.GetRequiredService<IAgentCatalog>().ResolveAsync(AgentName))!;
        var response = await agent.RunAsync(
            "resume",
            options: new TraconRunOptions { ContinuedFromRunId = sourceRunId });

        response.Text.ShouldContain("continued-ok");
        response.Text.ShouldNotContain("already-delivered-note");
        response.Text.ShouldNotContain("still-pending-note");

        var body = server.Bodies.ShouldHaveSingleItem();
        var wireText = body["messages"]!.ToJsonString();
        wireText.ShouldContain("already-delivered-note");
        wireText.ShouldContain("still-pending-note");

        // The pending injection on the source run is now delivered.
        var rows = await injections.ListAsync(tenant, sourceRunId);
        rows.ShouldAllBe(static r => r.DeliveredAt != null);
    }

    [Fact]
    public async Task Http_sse_stream_does_not_leak_injected_text()
    {
        await using var server = await ScriptedChatCompletionsServer.StartAsync();
        server.ThenCalls("step", "{}").ThenAnswers("public-final-answer");

        const string steeringText = "internal-operator-steering-marker";
        IServiceProvider? root = null;

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseOpenAI(options =>
                {
                    options.ApiKey = "scripted-key";
                    options.Endpoint = server.BaseAddress;
                });
                builder.AddTool(
                    (Func<Task<string>>)(async () =>
                    {
                        var runId = TraconRunContext.CurrentRunId!.Value;
                        using var scope = root!.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<IRunInjectionService>().InjectAsync(runId, steeringText);
                        return "tool-ok";
                    }),
                    name: "step",
                    description: "Triggers steering injection.");
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Description = "Agent",
                    Instructions = "Work.",
                    Model = new ModelBinding { Provider = "openai", Model = "gpt-test" },
                    ToolNames = ["step"],
                    AllowMessageInjection = true,
                    Origin = AgentDefinitionOrigin.Code,
                });
            });

        root = host.Services;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/agents/{AgentName}/run")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { message = "start", stream = true }),
        };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await host.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var sseBody = await response.Content.ReadAsStringAsync();

        sseBody.ShouldContain("public-final-answer");
        sseBody.ShouldNotContain(steeringText);
    }

    [Fact]
    public async Task Fallback_link_restart_reinjects_already_delivered_message()
    {
        var primary = new FailingOnSecondCallProvider("primary-fb");
        var fallback = new RecordingAnswerProvider("fallback-fb", "fallback-answer");
        IServiceProvider? root = null;

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.AddModelProvider(primary);
                builder.AddModelProvider(fallback);
                builder.AddTool(
                    (Func<Task<string>>)(async () =>
                    {
                        var runId = TraconRunContext.CurrentRunId!.Value;
                        using var scope = root!.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<IRunInjectionService>().InjectAsync(runId, "survive-fallback-note");
                        return "step-done";
                    }),
                    name: "step",
                    description: "Triggers steering injection.");
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Description = "Agent",
                    Instructions = "Work.",
                    Model = new ModelBinding
                    {
                        Provider = "primary-fb",
                        Model = "m1",
                        Fallbacks = [new ModelFallback { Provider = "fallback-fb", Model = "m2" }],
                    },
                    ToolNames = ["step"],
                    AllowMessageInjection = true,
                    Origin = AgentDefinitionOrigin.Code,
                });
            });

        root = host.Services;
        var agent = (await host.Services.GetRequiredService<IAgentCatalog>().ResolveAsync(AgentName))!;
        var response = await agent.RunAsync("start");

        response.Text.ShouldContain("fallback-answer");
        response.Text.ShouldNotContain("survive-fallback-note");
        fallback.SeenMessages.ShouldContain(static m => m.Contains("survive-fallback-note", StringComparison.Ordinal));
    }

    private sealed class FailingOnSecondCallProvider(string name) : IModelProvider
    {
        public string Name => name;
        public IReadOnlyList<ModelDescriptor> Models => [];

        public IChatClient CreateChatClient(ModelBinding binding) => new Client();

        private sealed class Client : IChatClient
        {
            private int _calls;

            public void Dispose() { }
            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref _calls) == 1)
                {
                    return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "step")])));
                }

                throw new HttpRequestException("upstream down", inner: null, System.Net.HttpStatusCode.ServiceUnavailable);
            }

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
        }
    }

    private sealed class RecordingAnswerProvider(string name, string answer) : IModelProvider
    {
        public string Name => name;
        public IReadOnlyList<ModelDescriptor> Models => [];
        public List<string> SeenMessages { get; } = [];

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(SeenMessages, answer);

        private sealed class Client(List<string> seen, string answer) : IChatClient
        {
            public void Dispose() { }
            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                foreach (var message in messages)
                {
                    seen.Add(message.Text ?? string.Empty);
                }

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
            }

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
        }
    }

    private sealed class RecordingGuard : IContentGuard
    {
        public string Name => "recording-guard";
        public List<string> SeenTexts { get; } = [];

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
        {
            SeenTexts.Add(context.Text);

            return ValueTask.FromResult(ContentGuardResult.Allow);
        }
    }
}
