using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Multi-turn eval cases through the real host: the cases endpoint, the eval job on the queue
/// worker, the agent runs of each turn and the results the run endpoint returns.
/// </summary>
public sealed class EvalMultiTurnTests
{
    private const string Provider = "turn-provider";
    private const string ModelName = "turn-model";
    private const string AgentName = "order-agent";
    private const string Suite = "multi-turn-suite";
    private const string ToolName = "get_order_status";

    [Fact]
    public async Task Each_turn_is_its_own_eval_run_and_sees_the_real_answers_before_it()
    {
        var model = Model().RespondsWith("The order shipped.", "It arrives Friday.", "Ankara, as you said.");
        await using var host = await StartAsync(model);
        await SaveSuiteAsync(host, """[{"kind":"nonEmpty"}]""");
        await SaveCasesAsync(host, """
            [{"query":"Where is order A-1?","context":"A-1 goes to Ankara.",
              "followUpTurns":[{"query":"When does it arrive?"},{"query":"And where to?"}]}]
            """);

        var detail = await RunSuiteAsync(host);

        var result = detail.GetProperty("results").EnumerateArray().ShouldHaveSingleItem();
        result.GetProperty("passed").GetBoolean().ShouldBeTrue(result.GetRawText());
        result.GetProperty("output").GetString().ShouldBe("Ankara, as you said.");
        result.GetProperty("scores").GetArrayLength().ShouldBe(0);
        result.GetProperty("failureReason").ValueKind.ShouldBe(JsonValueKind.Null);

        var turns = result.GetProperty("turnResults").EnumerateArray().ToList();
        turns.Select(static turn => turn.GetProperty("turn").GetInt32()).ShouldBe([0, 1, 2]);
        turns.ShouldAllBe(static turn => turn.GetProperty("passed").GetBoolean());
        turns.ShouldAllBe(static turn => turn.GetProperty("scores").GetArrayLength() == 1);
        result.GetProperty("runId").GetGuid().ShouldBe(turns[2].GetProperty("runId").GetGuid());

        var runs = host.Services.GetRequiredService<IRunStore>();

        foreach (var turn in turns)
        {
            var run = (await runs.GetRunAsync(turn.GetProperty("runId").GetGuid())).ShouldNotBeNull();
            run.Kind.ShouldBe(RunKind.Eval);
            run.Status.ShouldBe(RunStatus.Completed);
        }

        turns.Select(static turn => turn.GetProperty("runId").GetGuid()).Distinct().Count().ShouldBe(3);

        // What each call sent: the context once, then every earlier query and real answer in order.
        model.Requests.Count.ShouldBe(3);
        Conversation(model.Requests[0]).ShouldBe(["context", "user: Where is order A-1?"]);
        Conversation(model.Requests[1]).ShouldBe(
            ["context", "user: Where is order A-1?", "assistant: The order shipped.", "user: When does it arrive?"]);
        Conversation(model.Requests[2]).ShouldBe(
        [
            "context", "user: Where is order A-1?", "assistant: The order shipped.", "user: When does it arrive?",
            "assistant: It arrives Friday.", "user: And where to?",
        ]);

        // A turn run's recorded input is the conversation the turn saw.
        var inputs = host.Services.GetRequiredService<IRunInputStore>();
        var recorded = (await inputs.GetAsync("default", turns[2].GetProperty("runId").GetGuid())).ShouldNotBeNull();
        recorded.Messages.Count.ShouldBe(6);
        recorded.Messages[^1].Text.ShouldBe("And where to?");
    }

    [Fact]
    public async Task A_tool_called_in_the_first_turn_does_not_pass_a_later_turns_tool_checks()
    {
        var model = Model()
            .CallsTool(ToolName, new { orderId = "A-1" })
            .RespondsWith("The order shipped.", "Nothing new.");
        await using var host = await StartAsync(model, withTool: true);
        await SaveSuiteAsync(host, $$"""
            [{"kind":"toolCalled","tools":["{{ToolName}}"]},{"kind":"toolCallsPresent"},{"kind":"toolCallArgsMatch"}]
            """);
        await SaveCasesAsync(host, """
            [{"query":"Where is order A-1?","expectedToolCalls":[{"name":"get_order_status"}],
              "followUpTurns":[{"query":"Check again.","expectedToolCalls":[{"name":"get_order_status","arguments":{"orderId":"A-1"}}]}]}]
            """);

        var detail = await RunSuiteAsync(host);

        var result = detail.GetProperty("results").EnumerateArray().ShouldHaveSingleItem();
        result.GetProperty("passed").GetBoolean().ShouldBeFalse(result.GetRawText());

        var turns = result.GetProperty("turnResults").EnumerateArray().ToList();
        turns[0].GetProperty("passed").GetBoolean().ShouldBeTrue(turns[0].GetRawText());
        turns[1].GetProperty("passed").GetBoolean().ShouldBeFalse();
        turns[1].GetProperty("scores").EnumerateArray()
            .Select(static score => (score.GetProperty("name").GetString(), score.GetProperty("passed").GetBoolean()))
            .ShouldBe([("tool_called_check", false), ("tool_calls_present", false), ("tool_call_args_match", false)], ignoreOrder: true);
        result.GetProperty("failureReason").GetString().ShouldNotBeNull().ShouldStartWith("turn 2: ");
    }

    [Fact]
    public async Task A_failed_check_does_not_end_the_conversation()
    {
        var model = Model().RespondsWith("one", "two");
        await using var host = await StartAsync(model);
        await SaveSuiteAsync(host, """[{"kind":"containsExpected"}]""");
        await SaveCasesAsync(host, """[{"query":"q1","expectedOutput":"never","followUpTurns":[{"query":"q2","expectedOutput":"two"}]}]""");

        var detail = await RunSuiteAsync(host);

        var result = detail.GetProperty("results").EnumerateArray().ShouldHaveSingleItem();
        result.GetProperty("turnResults").EnumerateArray()
            .Select(static turn => turn.GetProperty("passed").GetBoolean())
            .ShouldBe([false, true]);
        result.GetProperty("passed").GetBoolean().ShouldBeFalse();
        result.GetProperty("failureReason").GetString().ShouldNotBeNull().ShouldStartWith("turn 1: contains_expected");
        detail.GetProperty("run").GetProperty("failed").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task A_turn_that_stops_at_an_approval_ends_the_case_and_leaves_no_open_run()
    {
        var model = Model().RespondsWith("first").CallsTool(ToolName, new { orderId = "A-1" }).RespondsWith("never sent");
        await using var host = await StartAsync(model, withTool: true, requiresApproval: true);
        await SaveSuiteAsync(host, """[{"kind":"nonEmpty"}]""");
        await SaveCasesAsync(host, """[{"query":"q1","followUpTurns":[{"query":"refund it"},{"query":"and now?"}]}]""");

        var detail = await RunSuiteAsync(host);

        var result = detail.GetProperty("results").EnumerateArray().ShouldHaveSingleItem();
        var turns = result.GetProperty("turnResults").EnumerateArray().ToList();
        turns.Count.ShouldBe(2);
        turns[1].GetProperty("passed").GetBoolean().ShouldBeFalse();
        result.GetProperty("passed").GetBoolean().ShouldBeFalse();
        model.Requests.Count.ShouldBe(2);

        var run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(turns[1].GetProperty("runId").GetGuid()))
            .ShouldNotBeNull();
        run.Status.ShouldBe(RunStatus.Failed);
    }

    [Fact]
    public async Task Every_turn_run_carries_the_pinned_version_the_bound_parameters_and_the_callers_attribution()
    {
        var model = Model().RespondsWith("one", "two");
        await using var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(model);
                builder.UseScheduling(static options =>
                {
                    options.RunWorker = true;
                    options.PollInterval = TimeSpan.FromMilliseconds(20);
                });
            },
            configureServices: static services =>
            {
                services.AddHttpContextAccessor();
                services.AddSingleton<IRunAttributionContext>(static provider =>
                    new CallerAttribution(provider.GetRequiredService<IHttpContextAccessor>()));
            });

        using (var created = await host.Client.PostAsJsonAsync(
                   "/tracon/api/agents",
                   TestData.Request(AgentName) with
                   {
                       Model = new ModelBinding { Provider = Provider, Model = ModelName },
                       Instructions = "Write in a {{tone}} tone.",
                       Parameters = [new AgentParameter { Name = "tone", Kind = AgentParameterKind.Text, Required = true }],
                   }))
        {
            created.IsSuccessStatusCode.ShouldBeTrue(await created.Content.ReadAsStringAsync());
        }

        await SaveSuiteAsync(host, """[{"kind":"nonEmpty"}]""");
        await SaveCasesAsync(host, """[{"query":"q1","parameters":{"tone":"formal"},"followUpTurns":[{"query":"q2"}]}]""");

        var detail = await RunSuiteAsync(host, new { agentVersion = 1 });

        var turns = detail.GetProperty("results").EnumerateArray().ShouldHaveSingleItem().GetProperty("turnResults")
            .EnumerateArray().ToList();
        turns.Count.ShouldBe(2);

        var runs = host.Services.GetRequiredService<IRunStore>();
        var inputs = host.Services.GetRequiredService<IRunInputStore>();

        foreach (var turn in turns)
        {
            var runId = turn.GetProperty("runId").GetGuid();
            var run = (await runs.GetRunAsync(runId)).ShouldNotBeNull();

            run.AgentVersion.ShouldBe(1);
            run.UserId.ShouldBe("ada");
            run.Labels.ShouldNotBeNull()["team"].ShouldBe("payments");
            (await inputs.GetAsync("default", runId)).ShouldNotBeNull().Parameters.ShouldNotBeNull()["tone"].ShouldBe("formal");
        }

        model.Requests.ShouldAllBe(static request => request.Options!.Instructions == "Write in a formal tone.");
    }

    [Fact]
    public async Task A_follow_up_turns_run_replays_on_its_own_with_the_history_it_saw()
    {
        var model = Model()
            .CallsTool(ToolName, new { orderId = "A-1" })
            .RespondsWith("The order shipped.", "It arrives Friday.", "Replayed.");
        await using var host = await StartAsync(model, withTool: true);

        // A replay recompiles the agent's stored definition.
        using (var created = await host.Client.PostAsJsonAsync(
                   "/tracon/api/agents",
                   TestData.Request("stored-order-agent") with
                   {
                       Model = new ModelBinding { Provider = Provider, Model = ModelName },
                       ToolNames = [ToolName],
                   }))
        {
            created.IsSuccessStatusCode.ShouldBeTrue(await created.Content.ReadAsStringAsync());
        }

        await SaveSuiteAsync(host, """[{"kind":"nonEmpty"}]""", "stored-order-agent");
        await SaveCasesAsync(host, """[{"query":"Where is order A-1?","followUpTurns":[{"query":"When does it arrive?"}]}]""");

        var detail = await RunSuiteAsync(host);
        var runId = detail.GetProperty("results")[0].GetProperty("turnResults")[1].GetProperty("runId").GetGuid();

        using var replay = await host.Client.PostAsJsonAsync($"/tracon/api/runs/{runId}/replay", new { });

        replay.StatusCode.ShouldBe(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());

        var sent = model.Requests[^1].Messages.Where(static message => message.Role != ChatRole.System).ToList();
        sent.Select(static message => message.Role).ShouldBe(
            [ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant, ChatRole.User]);
        sent[1].Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem().Name.ShouldBe(ToolName);
        sent[2].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem().Result!.ToString()
            .ShouldNotBeNull().ShouldContain("A-1: shipped");
        sent[3].Text.ShouldBe("The order shipped.");
        sent[4].Text.ShouldBe("When does it arrive?");
    }

    [Fact]
    public async Task A_multi_turn_case_counts_once_in_a_diff()
    {
        var model = Model().RespondsWith("same", "same", "same", "other");
        await using var host = await StartAsync(model);
        await SaveSuiteAsync(host, """[{"kind":"containsExpected"}]""");
        await SaveCasesAsync(host, """[{"query":"q1","expectedOutput":"same","followUpTurns":[{"query":"q2","expectedOutput":"same"}]}]""");

        var baseline = (await RunSuiteAsync(host)).GetProperty("run").GetProperty("id").GetGuid();
        var candidate = (await RunSuiteAsync(host)).GetProperty("run").GetProperty("id").GetGuid();

        using var response = await host.Client.GetAsync($"/tracon/api/evals/runs/{candidate}/diff?baseline={baseline}");
        var diff = await TraconTestHost.ReadJsonAsync(response);

        diff.GetProperty("totalCases").GetInt32().ShouldBe(1);
        diff.GetProperty("regressedCount").GetInt32().ShouldBe(1);
        diff.GetProperty("cases")[0].GetProperty("candidateFailureReason").GetString().ShouldNotBeNull()
            .ShouldStartWith("turn 2: ");
    }

    [Fact]
    public async Task A_case_result_is_written_once_when_every_turn_of_the_repetition_has_run()
    {
        var model = Model().RespondsWith("one", "two", "three");
        var writes = new List<EvalCaseResult>();
        var callsAtWrite = new List<int>();

        await using var host = await TraconTestHost.StartAsync(
            builder =>
            {
                Configure(builder, model, withTool: false, requiresApproval: false);
                builder.Services.AddSingleton<IEvalStore>(new HookedEvalStore(
                    new InMemoryEvalStore(),
                    static (_, _) => Task.CompletedTask,
                    beforeRecordResult: result =>
                    {
                        writes.Add(result);
                        callsAtWrite.Add(model.Requests.Count);
                    }));
            });

        await SaveSuiteAsync(host, """[{"kind":"nonEmpty"}]""");
        await SaveCasesAsync(host, """[{"query":"q1","followUpTurns":[{"query":"q2"},{"query":"q3"}]}]""");

        await RunSuiteAsync(host);

        writes.ShouldHaveSingleItem().TurnResults.Count.ShouldBe(3);
        callsAtWrite.ShouldBe([3]);
    }

    private static FakeModelProvider Model()
        => new FakeModelProvider(Provider).WithModel(new ModelDescriptor { Name = ModelName });

    private static Task<TraconTestHost> StartAsync(FakeModelProvider model, bool withTool = false, bool requiresApproval = false)
        => TraconTestHost.StartAsync(builder => Configure(builder, model, withTool, requiresApproval));

    private static void Configure(ITraconBuilder builder, FakeModelProvider model, bool withTool, bool requiresApproval)
    {
        builder.AddModelProvider(model);

        if (withTool)
        {
            builder.AddTool(
                (Func<string, string>)(static orderId => $"{orderId}: shipped"),
                name: ToolName,
                description: "Looks up the status of an order.",
                configure: options => options.RequiresApproval = requiresApproval);
        }

        builder.AddAgent(new AgentDefinition
        {
            Name = AgentName,
            Instructions = "Answer order questions.",
            Model = new ModelBinding { Provider = Provider, Model = ModelName },
            ToolNames = withTool ? [ToolName] : [],
            Origin = AgentDefinitionOrigin.Code,
        });
        builder.UseScheduling(static options =>
        {
            options.RunWorker = true;
            options.PollInterval = TimeSpan.FromMilliseconds(20);
        });
    }

    private static async Task SaveSuiteAsync(TraconTestHost host, string checks, string agentName = AgentName)
    {
        using var suite = await host.Client.PutAsJsonAsync(
            $"/tracon/api/evals/{Suite}",
            new EvalSuiteSaveRequest { AgentName = agentName, Checks = JsonDocument.Parse(checks).RootElement });

        suite.StatusCode.ShouldBe(HttpStatusCode.OK, await suite.Content.ReadAsStringAsync());
    }

    private static async Task SaveCasesAsync(TraconTestHost host, string cases)
    {
        using var saved = await host.Client.PutAsync(
            new Uri($"/tracon/api/evals/{Suite}/cases", UriKind.Relative),
            new StringContent(cases, Encoding.UTF8, "application/json"));

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> RunSuiteAsync(TraconTestHost host, object? trigger = null)
    {
        using var triggered = await host.Client.PostAsJsonAsync($"/tracon/api/evals/{Suite}/run", trigger ?? new { });

        triggered.StatusCode.ShouldBe(HttpStatusCode.OK, await triggered.Content.ReadAsStringAsync());

        var evalRunId = (await TraconTestHost.ReadJsonAsync(triggered)).GetProperty("id").GetGuid();

        return await WaitUntil.ValueAsync(
            async () =>
            {
                using var response = await host.Client.GetAsync($"/tracon/api/evals/runs/{evalRunId}");

                return await TraconTestHost.ReadJsonAsync(response);
            },
            static body => body.GetProperty("run").GetProperty("status").GetString() is "Completed" or "Failed",
            "the eval run to finish");
    }

    /// <summary>The messages a model call carried, without the system message; a document message reads <c>context</c>.</summary>
    private static List<string> Conversation(Tracon.Testing.FakeModelRequest request)
        => [.. request.Messages
            .Where(static message => message.Role != ChatRole.System)
            .Select(static message => message.Text.Contains("TRACON DOCUMENT", StringComparison.Ordinal)
                ? "context"
                : $"{message.Role.Value}: {message.Text}")];

    private sealed class CallerAttribution(IHttpContextAccessor accessor) : IRunAttributionContext
    {
        private static readonly IReadOnlyDictionary<string, string> Payments =
            new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" };

        public string? UserId => accessor.HttpContext is not null ? "ada" : AmbientRunAttributionScope.CurrentUserId;

        public IReadOnlyDictionary<string, string>? Labels
            => accessor.HttpContext is not null ? Payments : AmbientRunAttributionScope.CurrentLabels;
    }
}
