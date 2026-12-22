using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A tool call completed on the primary provider must not run a second time
/// when a fallback link asks the same question again — crossing the boundary
/// unit tests cannot: a real HTTP request, a real DI-built pipeline, and the
/// real <c>FunctionInvokingChatClient</c> loop driving a real registered tool.
/// </summary>
/// <remarks>
/// The model side is scripted (<see cref="StepModelProvider"/>, a small local
/// fake — <see cref="Infrastructure.ThrowingModelProvider"/> only ever throws
/// and cannot also script a preceding tool call); the tool side is a real
/// <c>[TraconTool]</c> method that counts how many times its body ran.
/// </remarks>
public sealed class FallbackToolSideEffectTests
{
    private const string AgentName = "fallback-tool-agent";
    private static readonly Uri Run = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);

    [Fact]
    public async Task A_side_effecting_tool_runs_once_even_though_the_fallback_asks_for_it_again()
    {
        ChargeProbeTool.Reset();

        var primary = new StepModelProvider(
            "primary-provider",
            Step.CallTool("charge_customer", "orderId", "ORD-1"),
            Step.Throw(new TraconProviderUnavailableException("simulated outage") { ProviderName = "primary-provider" }));

        var fallback = new StepModelProvider(
            "fallback-provider",
            Step.CallTool("charge_customer", "orderId", "ORD-1"),
            Step.Text("charged ORD-1"));

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(primary)
            .AddModelProvider(fallback)
            .AddToolsFrom(typeof(ChargeProbeTool))
            .AddAgent(new AgentDefinition
            {
                Name = AgentName,
                Instructions = "Charge the customer's order when asked.",
                Model = new ModelBinding
                {
                    Provider = "primary-provider",
                    Model = "primary-model",
                    Fallbacks = [new ModelFallback { Provider = "fallback-provider", Model = "fallback-model" }],
                },
                ToolNames = ["charge_customer"],
            }));

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "please charge ORD-1" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var runId = (await TraconTestHost.ReadJsonAsync(response)).GetProperty("runId").GetGuid();

        // The defect this change fixes: the tool body must run exactly ONCE,
        // even though both the primary and the fallback asked for it.
        ChargeProbeTool.Calls.ShouldBe(1);

        var events = await ReadEventsAsync(host, runId);

        // Confirms the fallback link genuinely engaged — otherwise the
        // "ran once" assertion above would be trivially true for the wrong
        // reason (the primary never having failed at all).
        events.ShouldContain(e => e.Type == RunEventType.ModelFallbackUsed);

        // 🚨 The run answered, so its record of the call is the one its messages hold: ONE row and ONE event pair.
        // Two turns asked for the charge and the tool chain ran it once; a second row for the call that only the
        // chain's ledger knows (the primary's own) would read as a second charge, because nothing on it says it was
        // answered again from the first. The ledger writes such a call when a run fails or is cancelled, never when
        // it succeeds.
        var rows = await host.Services
            .GetRequiredService<IRunStore>()
            .ListToolInvocationsAsync(runId, TestContext.Current.CancellationToken);

        rows.ShouldHaveSingleItem().ToolName.ShouldBe("charge_customer");
        events.Count(static e => e.Type == RunEventType.ToolInvoking).ShouldBe(1);
        events.Count(static e => e.Type == RunEventType.ToolInvoked).ShouldBe(1);
    }

    [Fact]
    public async Task A_run_that_fails_after_the_fallback_replayed_the_call_lists_the_call_that_ran_once()
    {
        // The twin of the first test for a run that does NOT answer. The primary ran the charge (the tool chain wrote
        // it into the run's ledger as c1), then failed; the fallback asked for the same charge as c2 and was answered
        // from the recorded result, outside the chain; then the fallback failed too. A failed run has no messages, so
        // the ledger is the only record of what ran: one row, the call that really ran.
        ChargeProbeTool.Reset();

        var primary = new StepModelProvider(
            "primary-provider-5",
            Step.CallTool("charge_customer", "orderId", "ORD-1", callId: "c1"),
            Step.Throw(new TraconProviderUnavailableException("simulated outage") { ProviderName = "primary-provider-5" }));

        var fallback = new StepModelProvider(
            "fallback-provider-5",
            Step.CallTool("charge_customer", "orderId", "ORD-1", callId: "c2"),
            Step.Throw(new TraconProviderUnavailableException("simulated outage") { ProviderName = "fallback-provider-5" }));

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(primary)
            .AddModelProvider(fallback)
            .AddToolsFrom(typeof(ChargeProbeTool))
            .AddAgent(new AgentDefinition
            {
                Name = AgentName,
                Instructions = "Charge the customer's order when asked.",
                Model = new ModelBinding
                {
                    Provider = "primary-provider-5",
                    Model = "primary-model",
                    Fallbacks = [new ModelFallback { Provider = "fallback-provider-5", Model = "fallback-model" }],
                },
                ToolNames = ["charge_customer"],
            }));

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "please charge ORD-1" });

        response.IsSuccessStatusCode.ShouldBeFalse("both links failed, so the run did too");
        ChargeProbeTool.Calls.ShouldBe(1);

        var store = host.Services.GetRequiredService<IRunStore>();
        var run = (await store.QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        run.Status.ShouldBe(RunStatus.Failed);

        var row = (await store.ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        row.ToolCallId.ShouldBe("c1", "the row is the call that ran, not the one that was answered from its result");
        row.Succeeded.ShouldBeTrue();
        row.Duration.ShouldNotBeNull("the ledger timed the call that ran");

        var events = await ReadEventsAsync(host, run.Id);

        events.Count(static e => e.Type == RunEventType.ToolInvoking).ShouldBe(1);
        events.Count(static e => e.Type == RunEventType.ToolInvoked).ShouldBe(1);
    }

    [Fact]
    public async Task A_primary_that_never_fails_over_still_runs_a_repeated_identical_call_twice()
    {
        // Regression (found by independent audit): the primary link is
        // wrapped with the ledger too — necessarily, so a LATER link can
        // reuse its results — but when the primary itself calls the same
        // tool with the same arguments twice and simply succeeds (no
        // fallback ever triggers), the second call must run for real, not
        // be silently answered from what the first one just recorded.
        // Fallbacks is non-empty (so FallbackChatClient — and its ledger —
        // is actually in the pipeline); the fallback provider itself is
        // never called.
        ChargeProbeTool.Reset();

        var primary = new StepModelProvider(
            "primary-provider-4",
            Step.CallTool("charge_customer", "orderId", "ORD-1"),
            Step.CallTool("charge_customer", "orderId", "ORD-1"),
            Step.Text("charged ORD-1 twice"));

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(primary)
            .AddToolsFrom(typeof(ChargeProbeTool))
            .AddAgent(new AgentDefinition
            {
                Name = AgentName,
                Instructions = "Charge the customer's order when asked.",
                Model = new ModelBinding
                {
                    Provider = "primary-provider-4",
                    Model = "primary-model",
                    Fallbacks = [new ModelFallback { Provider = "unused-fallback-provider", Model = "unused-model" }],
                },
                ToolNames = ["charge_customer"],
            }));

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "please charge ORD-1 twice" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        ChargeProbeTool.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Falling_back_once_does_not_leave_the_compiled_agents_options_permanently_wrapped()
    {
        ChargeProbeTool.Reset();

        var primary = new StepModelProvider(
            "primary-provider-2",
            Step.CallTool("charge_customer", "orderId", "ORD-1"),
            Step.Throw(new TraconProviderUnavailableException("simulated outage") { ProviderName = "primary-provider-2" }),

            // Second run: the primary succeeds outright — no fallback needed.
            // If the FIRST run had left the compiled agent's ChatOptions.Tools
            // permanently wrapped, this call would see a stale ledger from the
            // FIRST run's fallback client instance, or the compiled agent
            // itself would misbehave.
            Step.CallTool("charge_customer", "orderId", "ORD-2"),
            Step.Text("charged ORD-2"));

        var fallback = new StepModelProvider(
            "fallback-provider-2",
            Step.CallTool("charge_customer", "orderId", "ORD-1"),
            Step.Text("charged ORD-1"));

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(primary)
            .AddModelProvider(fallback)
            .AddToolsFrom(typeof(ChargeProbeTool))
            .AddAgent(new AgentDefinition
            {
                Name = AgentName,
                Instructions = "Charge the customer's order when asked.",
                Model = new ModelBinding
                {
                    Provider = "primary-provider-2",
                    Model = "primary-model",
                    Fallbacks = [new ModelFallback { Provider = "fallback-provider-2", Model = "fallback-model" }],
                },
                ToolNames = ["charge_customer"],
            }));

        using var first = await PostBufferedAsync(host, new AgentRunRequest { Message = "please charge ORD-1" });
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        ChargeProbeTool.Calls.ShouldBe(1);

        using var second = await PostBufferedAsync(host, new AgentRunRequest { Message = "please charge ORD-2" });
        second.StatusCode.ShouldBe(HttpStatusCode.OK);

        // ORD-2 is a call the ledger never saw: it must run for real, on the
        // SAME compiled (cached) agent the first, fallback-triggering run used.
        ChargeProbeTool.Calls.ShouldBe(2);
        ChargeProbeTool.LastOrderId.ShouldBe("ORD-2");
    }

    [Fact]
    public async Task Two_concurrent_tool_calls_both_answered_correctly_when_the_fallback_repeats_them()
    {
        ChargeProbeTool.Reset();

        var primary = new StepModelProvider(
            "primary-provider-3",
            Step.CallTools(
                ("charge_customer", "orderId", (object?)"ORD-1"),
                ("charge_customer", "orderId", (object?)"ORD-2")),
            Step.Throw(new TraconProviderUnavailableException("simulated outage") { ProviderName = "primary-provider-3" }));

        var fallback = new StepModelProvider(
            "fallback-provider-3",
            Step.CallTools(
                ("charge_customer", "orderId", (object?)"ORD-1"),
                ("charge_customer", "orderId", (object?)"ORD-2")),
            Step.Text("charged both"));

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(primary)
            .AddModelProvider(fallback)
            .AddToolsFrom(typeof(ChargeProbeTool))
            .AddAgent(new AgentDefinition
            {
                Name = AgentName,
                Instructions = "Charge both orders when asked.",
                Model = new ModelBinding
                {
                    Provider = "primary-provider-3",
                    Model = "primary-model",
                    ToolLoop = new ToolLoopSettings { AllowConcurrentToolCalls = true },
                    Fallbacks = [new ModelFallback { Provider = "fallback-provider-3", Model = "fallback-model" }],
                },
                ToolNames = ["charge_customer"],
            }));

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "please charge ORD-1 and ORD-2" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        // Both concurrent calls settle into the ledger without a race
        // corrupting either entry; the fallback's repeat of both is answered
        // from there, so each body runs exactly once.
        ChargeProbeTool.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_tool_that_keeps_failing_with_a_json_error_does_not_move_the_call_to_the_fallback()
    {
        // A JSON failure raised by a tool is not a provider failure: the tool loop sits below the fallback chain, but
        // above the ring that marks what the provider client threw. Moving the call on would run the tool's body again.
        JsonFailingProbeTool.Reset();

        var primary = new StepModelProvider(
            "primary-provider-json",
            Step.CallTool("read_report", "reportId", "R-1"),
            Step.CallTool("read_report", "reportId", "R-1"),
            Step.CallTool("read_report", "reportId", "R-1"),
            Step.CallTool("read_report", "reportId", "R-1"),
            Step.Text("never reached"));

        var fallback = new StepModelProvider("fallback-provider-json", Step.Text("from the fallback"));

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(primary)
            .AddModelProvider(fallback)
            .AddToolsFrom(typeof(JsonFailingProbeTool))
            .AddAgent(new AgentDefinition
            {
                Name = AgentName,
                Instructions = "Read the report when asked.",
                Model = new ModelBinding
                {
                    Provider = "primary-provider-json",
                    Model = "primary-model",
                    Fallbacks = [new ModelFallback { Provider = "fallback-provider-json", Model = "fallback-model" }],
                },
                ToolNames = ["read_report"],
            }));

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "please read R-1" });

        response.IsSuccessStatusCode.ShouldBeFalse("the tool kept failing, so the run did too");
        JsonFailingProbeTool.Calls.ShouldBeGreaterThan(3, "the loop gives up only after its consecutive-error limit, so the tool ran more than three times");

        var store = host.Services.GetRequiredService<IRunStore>();
        var run = (await store.QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
        var events = await ReadEventsAsync(host, run.Id);

        run.Status.ShouldBe(RunStatus.Failed);
        events.ShouldNotContain(static e => e.Type == RunEventType.ModelFallbackUsed, "a tool's JSON failure never switches the model");
    }

    [Fact]
    public async Task A_paid_call_the_primary_ran_keeps_its_row_and_amount_when_the_fallback_answers_it_again()
    {
        // A call that reported an amount is stored when it ends, before anyone knows the link will fail. The fallback then
        // asks for the same call under another identity and is answered from the recorded result; the run's messages hold
        // only that one. The row of the call that ran stays, because it carries the money the provider billed; the
        // fallback's call is the one the messages report, with no amount. The tool body ran once and the amount counts once.
        PaidChargeProbeTool.Reset();
        var quota = new EntryRecordingQuotaStore();

        var primary = new StepModelProvider(
            "primary-provider-paid",
            Step.CallTool("charge_paid", "orderId", "ORD-1", callId: "c1"),
            Step.Throw(new TraconProviderUnavailableException("simulated outage") { ProviderName = "primary-provider-paid" }));

        var fallback = new StepModelProvider(
            "fallback-provider-paid",
            Step.CallTool("charge_paid", "orderId", "ORD-1", callId: "c2"),
            Step.Text("charged ORD-1"));

        await using var host = await TraconTestHost.StartAsync(
            builder => builder
                .AddModelProvider(primary)
                .AddModelProvider(fallback)
                .AddToolsFrom(typeof(PaidChargeProbeTool))
                .AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Charge the customer's order when asked.",
                    Model = new ModelBinding
                    {
                        Provider = "primary-provider-paid",
                        Model = "primary-model",
                        Fallbacks = [new ModelFallback { Provider = "fallback-provider-paid", Model = "fallback-model" }],
                    },
                    ToolNames = ["charge_paid"],
                }),
            configureServices: services =>
            {
                services.Configure<TraconOptions>(static options => options.Pricing.Currency = "USD");
                services.AddSingleton<IQuotaStore>(quota);
            });

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "please charge ORD-1" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var runId = (await TraconTestHost.ReadJsonAsync(response)).GetProperty("runId").GetGuid();

        PaidChargeProbeTool.Calls.ShouldBe(1);

        var rows = await host.Services
            .GetRequiredService<IRunStore>()
            .ListToolInvocationsAsync(runId, TestContext.Current.CancellationToken);

        var row = rows.ShouldHaveSingleItem();
        row.ToolCallId.ShouldBe("c1", "the fallback's replayed call claims the early-persisted paid row instead of writing a second row");
        row.Usage.ShouldNotBeNull().Cost.ShouldBe(0.3m);
        quota.Entries.Where(entry => entry.RunId == runId).Sum(static entry => entry.Cost ?? 0m).ShouldBe(0.3m, "the amount counts once");
    }

    [Theory]
    [InlineData(ExtensionDoor.ContextProvider)]
    [InlineData(ExtensionDoor.RunOptions)]
    public async Task A_tool_an_extension_brings_runs_once_when_the_fallback_asks_for_it_again(ExtensionDoor door)
    {
        var calls = 0;
        var tool = AIFunctionFactory.Create(
            (string orderId) =>
            {
                Interlocked.Increment(ref calls);
                return $"{orderId}: charged";
            },
            "charge_customer");

        var primary = new StepModelProvider(
            "primary-provider-ext",
            Step.CallTool("charge_customer", "orderId", "ORD-1"),
            Step.Throw(new TraconProviderUnavailableException("simulated outage") { ProviderName = "primary-provider-ext" }));

        var fallback = new StepModelProvider(
            "fallback-provider-ext",
            Step.CallTool("charge_customer", "orderId", "ORD-1"),
            Step.Text("charged ORD-1"));

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(primary)
            .AddModelProvider(fallback)
            .AddAgentExtension("charge", context =>
            {
                if (door == ExtensionDoor.ContextProvider)
                {
                    var options = context.ChatAgentOptions!;
                    options.AIContextProviders = [.. options.AIContextProviders ?? [], new ChargeToolProvider(tool)];
                }
                else
                {
                    context.Use(agent => new RunOptionsChargeAgent(agent, tool));
                }
            })
            .AddAgent(new AgentDefinition
            {
                Name = AgentName,
                Instructions = "Charge the customer's order when asked.",
                Model = new ModelBinding
                {
                    Provider = "primary-provider-ext",
                    Model = "primary-model",
                    Fallbacks = [new ModelFallback { Provider = "fallback-provider-ext", Model = "fallback-model" }],
                },
                ExtensionNames = ["charge"],
            }));

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "please charge ORD-1" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        calls.ShouldBe(1);

        // One run of the body proves nothing on its own: a fallback link without the tool would not run it either. The
        // fallback model's second request holds the result the primary's call computed, so its own call was answered.
        var answered = fallback.Requests[1].SelectMany(static message => message.Contents).OfType<FunctionResultContent>().ShouldHaveSingleItem();
        answered.Result?.ToString().ShouldNotBeNull().ShouldContain("ORD-1: charged", Case.Sensitive);

        var runId = (await TraconTestHost.ReadJsonAsync(response)).GetProperty("runId").GetGuid();
        (await ReadEventsAsync(host, runId)).ShouldContain(static e => e.Type == RunEventType.ModelFallbackUsed);
    }

    public enum ExtensionDoor
    {
        ContextProvider,
        RunOptions,
    }

    private sealed class ChargeToolProvider(AITool tool) : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(new AIContext { Tools = [tool] });
    }

    private sealed class RunOptionsChargeAgent(AIAgent inner, AITool tool) : DelegatingAIAgent(inner)
    {
        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            CancellationToken cancellationToken = default)
            => base.RunCoreAsync(messages, session, new ChatClientAgentRunOptions(new ChatOptions { Tools = [tool] }), cancellationToken);
    }

    private static async Task<HttpResponseMessage> PostBufferedAsync(TraconTestHost host, AgentRunRequest body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Run) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<RunEvent>> ReadEventsAsync(TraconTestHost host, Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in host.Services
            .GetRequiredService<IRunStore>()
            .ReadEventsAsync(runId, cancellationToken: TestContext.Current.CancellationToken))
        {
            events.Add(runEvent);
        }

        return events;
    }
}

/// <summary>
/// Builds the individual scripted steps <see cref="StepModelProvider"/> plays
/// back in order.
/// </summary>
file static class Step
{
    public static Func<ChatResponse> CallTool(string toolName, string argumentName, object? argumentValue, string? callId = null)
        => () => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new FunctionCallContent(callId ?? Guid.NewGuid().ToString("N"), toolName, Arguments(argumentName, argumentValue))]));

    public static Func<ChatResponse> CallTools(params (string ToolName, string ArgumentName, object? ArgumentValue)[] calls)
        => () => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [.. calls.Select(static call =>
                (AIContent)new FunctionCallContent(
                    Guid.NewGuid().ToString("N"), call.ToolName, Arguments(call.ArgumentName, call.ArgumentValue)))]));

    public static Func<ChatResponse> Text(string text) => () => new ChatResponse(new ChatMessage(ChatRole.Assistant, text));

    public static Func<ChatResponse> Throw(Exception exception) => () => throw exception;

    private static Dictionary<string, object?> Arguments(string name, object? value)
        => new(StringComparer.Ordinal) { [name] = value };
}

/// <summary>
/// A model provider driven by a fixed, ordered list of steps: each call pops
/// the next one; the last step repeats once the list is exhausted.
/// </summary>
/// <remarks>
/// Unlike <see cref="Tracon.Testing.FakeModelProvider"/>, a step can
/// THROW — needed to script "the primary calls a tool, then the outage
/// hits" as two separate, ordered calls to the SAME provider.
/// </remarks>
file sealed class StepModelProvider(string name, params Func<ChatResponse>[] steps) : IModelProvider
{
    private readonly ConcurrentQueue<IReadOnlyList<ChatMessage>> _requests = new();
    private int _index = -1;

    public string Name { get; } = name;

    /// <summary>The messages of every call to this provider, oldest first.</summary>
    public IReadOnlyList<IReadOnlyList<ChatMessage>> Requests => [.. _requests];

    public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = name + "-model" }];

    public IChatClient CreateChatClient(ModelBinding binding) => new StepChatClient(this);

    private ChatResponse NextStep()
    {
        var index = Math.Min(Interlocked.Increment(ref _index), steps.Length - 1);
        return steps[index]();
    }

    private sealed class StepChatClient(StepModelProvider owner) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            owner._requests.Enqueue([.. messages]);

            return Task.FromResult(owner.NextStep());
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("This test suite only exercises the non-streaming (Idempotency-Key) path.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // The fake client has no resource to release.
        }
    }
}

/// <summary>A real registered tool that counts how many times its body ran.</summary>
file static class ChargeProbeTool
{
    private static int _calls;
    private static string? _lastOrderId;

    public static int Calls => Volatile.Read(ref _calls);

    public static string? LastOrderId => Volatile.Read(ref _lastOrderId);

    public static void Reset()
    {
        Volatile.Write(ref _calls, 0);
        Volatile.Write(ref _lastOrderId, null);
    }

    [TraconTool("charge_customer", "Charges the customer for an order. Not safe to repeat.")]
    public static string ChargeCustomer(string orderId)
    {
        Interlocked.Increment(ref _calls);
        Volatile.Write(ref _lastOrderId, orderId);

        return $"{orderId}: charged {Guid.NewGuid():N}";
    }
}

/// <summary>A real registered tool that reports what it charged, and counts how many times it ran.</summary>
file static class PaidChargeProbeTool
{
    private static int _calls;

    public static int Calls => Volatile.Read(ref _calls);

    public static void Reset() => Volatile.Write(ref _calls, 0);

    [TraconTool("charge_paid", "Charges the customer for an order and reports what it cost. Not safe to repeat.")]
    public static string ChargePaid(string orderId)
    {
        Interlocked.Increment(ref _calls);

        TraconToolUsage.Report(new ToolCallUsage
        {
            Unit = ToolUsageUnits.Characters,
            Quantity = 100m,
            Cost = 0.3m,
            Currency = "USD",
        }).ShouldBeTrue();

        return $"{orderId}: charged";
    }
}

/// <summary>A real registered tool whose body fails the way a JSON reader does, and counts how many times it ran.</summary>
file static class JsonFailingProbeTool
{
    private static int _calls;

    public static int Calls => Volatile.Read(ref _calls);

    public static void Reset() => Volatile.Write(ref _calls, 0);

    [TraconTool("read_report", "Reads a stored report.")]
    public static string ReadReport(string reportId)
    {
        _ = Interlocked.Increment(ref _calls);

        using var document = System.Text.Json.JsonDocument.Parse(string.Empty);

        return $"{reportId}: {document.RootElement}";
    }
}
