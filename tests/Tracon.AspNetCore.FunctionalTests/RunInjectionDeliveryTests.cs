using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Proves that a message injected during a tool loop enters the next model request in order,
/// survives the tool loop and harness layers in both streaming and non-streaming modes, is
/// recorded once as a reserved custom event, and stays out of the outward answer.
/// </summary>
public sealed class RunInjectionDeliveryTests
{
    private const string AgentName = "injectable-agent";
    private const string InjectedText = "Focus only on 2026 invoices.";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_injected_message_enters_between_tool_calls_and_stays_in_order(bool harness, bool streaming)
    {
        await using var server = await ScriptedChatCompletionsServer.StartAsync();
        server
            .ThenCalls("step_one", """{"item":"first"}""")
            .ThenCalls("step_two", """{"item":"second"}""")
            .ThenAnswers("2026 summary ready.");

        IServiceProvider? rootServices = null;
        RunInjectionOutcome? injectOutcome = null;
        Guid? runId = null;

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseOpenAI(options =>
                {
                    options.ApiKey = "scripted-server-key";
                    options.Endpoint = server.BaseAddress;
                });
                builder.AddTool(
                    (Func<string, Task<string>>)(async item =>
                    {
                        var currentRunId = TraconRunContext.CurrentRunId!.Value;
                        runId = currentRunId;

                        using var scope = rootServices!.CreateScope();
                        var injector = scope.ServiceProvider.GetRequiredService<IRunInjectionService>();
                        var result = await injector.InjectAsync(currentRunId, InjectedText);
                        injectOutcome = result.Outcome;

                        return $"step_one done: {item}";
                    }),
                    name: "step_one",
                    description: "Performs the first step and enqueues a steering message.");
                builder.AddTool(
                    (Func<string, string>)(item => $"step_two done: {item}"),
                    name: "step_two",
                    description: "Performs the second step.");
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Description = "Agent allowing message injection.",
                    Instructions = "Follow the steps and summarize.",
                    Model = new ModelBinding { Provider = "openai", Model = "gpt-test" },
                    ToolNames = ["step_one", "step_two"],
                    Harness = harness ? new HarnessSettings() : null,
                    AllowMessageInjection = true,
                    Origin = AgentDefinitionOrigin.Code,
                });
            });

        rootServices = host.Services;

        var answer = await RunTurnAsync(host, streaming, sessionId: "sess-1", "Run the report.");

        injectOutcome.ShouldBe(RunInjectionOutcome.Accepted);
        runId.ShouldNotBeNull();
        server.Rejections.ShouldBeEmpty();
        server.Bodies.Count.ShouldBe(3);

        // Outward answer must not leak the injected text.
        answer.ShouldContain("2026 summary ready.");
        answer.ShouldNotContain(InjectedText);

        // Call 1 had no injection yet.
        CountMessageWithText(server.Bodies[0], InjectedText).ShouldBe(0);

        // Call 2 carries the injection directly after step_one's tool result.
        var call2Roles = ReadMessages(server.Bodies[1]);
        CountMessageWithText(server.Bodies[1], InjectedText).ShouldBe(1);
        var call2InjectedIndex = FindIndexWithText(call2Roles, InjectedText);
        call2InjectedIndex.ShouldBeGreaterThan(0);
        call2Roles[call2InjectedIndex].Role.ShouldBe("user");
        call2Roles[call2InjectedIndex - 1].Role.ShouldBe("tool");

        // Call 3 carries the injection exactly once, in order: tool -> user -> assistant -> tool.
        var call3Roles = ReadMessages(server.Bodies[2]);
        CountMessageWithText(server.Bodies[2], InjectedText).ShouldBe(1);
        var call3InjectedIndex = FindIndexWithText(call3Roles, InjectedText);
        call3InjectedIndex.ShouldBeGreaterThan(0);
        call3InjectedIndex.ShouldBeLessThan(call3Roles.Count - 2);
        call3Roles[call3InjectedIndex - 1].Role.ShouldBe("tool");
        call3Roles[call3InjectedIndex].Role.ShouldBe("user");
        call3Roles[call3InjectedIndex + 1].Role.ShouldBe("assistant");
        call3Roles[call3InjectedIndex + 2].Role.ShouldBe("tool");

        // Event recorded once with metadata and text (RecordRunInput defaults to true).
        var runs = host.Services.GetRequiredService<IRunStore>();
        var events = new List<RunEvent>();

        await foreach (var runEvent in runs.ReadEventsAsync(runId.Value))
        {
            events.Add(runEvent);
        }

        var injectedEvents = events.Where(static e => e.Type == RunEventType.Custom && string.Equals(e.CustomType, RunEventCustomTypes.RunInjected, StringComparison.Ordinal)).ToList();
        injectedEvents.Count.ShouldBe(1);

        using var payloadDoc = JsonDocument.Parse(injectedEvents[0].Payload!);
        payloadDoc.RootElement.GetProperty("length").GetInt32().ShouldBe(InjectedText.Length);
        payloadDoc.RootElement.GetProperty("text").GetString().ShouldBe(InjectedText);

        // Injection status in the store is delivered.
        var injectionStore = host.Services.GetRequiredService<IRunInjectionStore>();
        var stored = await injectionStore.ListAsync(FixedTenantContext.Default.TenantId, runId.Value);
        stored.ShouldHaveSingleItem().DeliveredAt.ShouldNotBeNull();

        // A second turn in the same session sees the injected message once in history, in tool -> user -> assistant order.
        server.ThenAnswers("Follow-up answered.");
        var followUp = await RunTurnAsync(host, streaming, sessionId: "sess-1", "Continue.");
        followUp.ShouldContain("Follow-up answered.");
        server.Rejections.ShouldBeEmpty();
        server.Bodies.Count.ShouldBe(4);

        var call4Roles = ReadMessages(server.Bodies[3]);
        CountMessageWithText(server.Bodies[3], InjectedText).ShouldBe(1);
        var call4InjectedIndex = FindIndexWithText(call4Roles, InjectedText);
        call4InjectedIndex.ShouldBeGreaterThan(0);
        call4InjectedIndex.ShouldBeLessThan(call4Roles.Count - 1);
        call4Roles[call4InjectedIndex - 1].Role.ShouldBe("tool");
        call4Roles[call4InjectedIndex].Role.ShouldBe("user");
        call4Roles[call4InjectedIndex + 1].Role.ShouldBe("assistant");
    }

    [Fact]
    public async Task A_store_failure_while_claiming_does_not_fail_the_model_call()
    {
        await using var server = await ScriptedChatCompletionsServer.StartAsync();
        server.ThenAnswers("Still works.");

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => services.AddSingleton<IRunInjectionStore>(new FailingClaimInjectionStore()),
            configureTracon: builder =>
            {
                builder.UseOpenAI(options =>
                {
                    options.ApiKey = "scripted-server-key";
                    options.Endpoint = server.BaseAddress;
                });
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Description = "Agent with failing injection claim.",
                    Instructions = "Answer.",
                    Model = new ModelBinding { Provider = "openai", Model = "gpt-test" },
                    AllowMessageInjection = true,
                    Origin = AgentDefinitionOrigin.Code,
                });
            });

        var answer = await RunTurnAsync(host, streaming: false, sessionId: "sess-fail", "Hello.");
        answer.ShouldContain("Still works.");
    }

    private static async Task<string> RunTurnAsync(TraconTestHost host, bool streaming, string sessionId, string prompt)
    {
        var catalog = host.Services.GetRequiredService<IAgentCatalog>();
        var sessions = host.Services.GetRequiredService<AgentSessionManager>();
        var agent = (await catalog.ResolveAsync(AgentName))!;
        var session = await sessions.GetOrCreateSessionAsync(agent, sessionId);
        var options = new TraconRunOptions { SessionId = sessionId };

        string text;

        if (!streaming)
        {
            var response = await agent.RunAsync(prompt, session, options);
            text = response.Text;
        }
        else
        {
            var builder = new System.Text.StringBuilder();

            await foreach (var update in agent.RunStreamingAsync(prompt, session, options))
            {
                builder.Append(update.Text);
            }

            text = builder.ToString();
        }

        await sessions.SaveSessionAsync(agent, session);
        return text;
    }

    private static List<(string Role, string Text)> ReadMessages(JsonObject body)
    {
        var result = new List<(string Role, string Text)>();
        var messages = body["messages"]!.AsArray();

        foreach (var node in messages)
        {
            var obj = node!.AsObject();
            var role = obj["role"]?.GetValue<string>() ?? string.Empty;
            var content = obj["content"];
            var text = content switch
            {
                JsonValue value => value.TryGetValue<string>(out var s) ? s : content.ToJsonString(),
                null => string.Empty,
                _ => content.ToJsonString(),
            };
            result.Add((role, text));
        }

        return result;
    }

    private static int CountMessageWithText(JsonObject body, string text)
        => ReadMessages(body).Count(m => m.Text.Contains(text, StringComparison.Ordinal));

    private static int FindIndexWithText(List<(string Role, string Text)> messages, string text)
        => messages.FindIndex(m => m.Text.Contains(text, StringComparison.Ordinal));

    private sealed class FailingClaimInjectionStore : IRunInjectionStore
    {
        public ValueTask<bool> EnqueueAsync(RunInjection injection, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);

        public ValueTask<IReadOnlyList<RunInjection>> ClaimPendingAsync(
            string tenantId,
            IReadOnlyList<Guid> runIds,
            DateTimeOffset at,
            CancellationToken cancellationToken = default)
            => ValueTask.FromException<IReadOnlyList<RunInjection>>(new InvalidOperationException("store unavailable"));

        public ValueTask<IReadOnlyList<RunInjection>> ListAsync(
            string tenantId,
            Guid runId,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<RunInjection>>([]);
    }
}
