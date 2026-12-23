using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <c>GET /api/loop-criteria</c> lists the kinds and the judge model without calling a registered factory,
/// without returning the judge binding's provider settings, and only to a Reader with the <c>AgentsRead</c>
/// scope. A definition whose <c>todoCompletion</c> criterion names a mode the agent does not have is refused
/// when it is saved; one that is already stored keeps running and logs a warning.
/// </summary>
// MAAI001: the loop API is marked "evaluation purposes only"
#pragma warning disable MAAI001
public sealed class LoopCriteriaEndpointTests
{
    private static readonly Uri LoopCriteria = new("/tracon/api/loop-criteria", UriKind.Relative);

    [Fact]
    public async Task Lists_built_in_and_code_kinds_and_the_judge_model_without_calling_a_factory()
    {
        var calls = 0;

        await using var host = await TraconTestHost.StartAsync(builder => builder
            .AddLoopEvaluator(
                "reviewed",
                _ =>
                {
                    Interlocked.Increment(ref calls);
                    return new DelegateLoopEvaluator(static (_, _) => new ValueTask<LoopEvaluation>(LoopEvaluation.Stop()));
                },
                "The reviewer agent approves the draft.")
            .AddLoopEvaluator(
                "hasCitations",
                new DelegateLoopEvaluator(static (_, _) => new ValueTask<LoopEvaluation>(LoopEvaluation.Stop())))
            .AddModelRunJudge(static options => options.Model = new ModelBinding
            {
                Provider = "echo",
                Model = "judge-1",
                ProviderSettings = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["apiKeyName"] = JsonSerializer.SerializeToElement("Judge:Key:Name"),
                },
            }));

        using var response = await host.Client.GetAsync(LoopCriteria);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        json.GetProperty("kinds").EnumerateArray()
            .Select(static kind => (kind.GetProperty("kind").GetString(), kind.GetProperty("builtIn").GetBoolean()))
            .ShouldBe(
            [
                ("completionMarker", true),
                ("todoCompletion", true),
                ("aiJudge", true),
                ("backgroundTaskCompletion", true),
                ("agentReview", true),
                ("hasCitations", false),
                ("reviewed", false),
            ]);

        var reviewed = json.GetProperty("kinds").EnumerateArray()
            .Single(static kind => string.Equals(kind.GetProperty("kind").GetString(), "reviewed", StringComparison.Ordinal));
        reviewed.GetProperty("description").GetString().ShouldBe("The reviewer agent approves the draft.");

        // The built-in agent review says what it costs: a child run of the loop's run on every iteration.
        var agentReview = json.GetProperty("kinds").EnumerateArray()
            .Single(static kind => string.Equals(kind.GetProperty("kind").GetString(), "agentReview", StringComparison.Ordinal));
        agentReview.GetProperty("description").GetString().ShouldNotBeNull().ShouldContain("child run", Case.Sensitive);

        var judge = json.GetProperty("judgeModel");
        judge.GetProperty("provider").GetString().ShouldBe("echo");
        judge.GetProperty("model").GetString().ShouldBe("judge-1");

        // Names only: the binding's settings stay on the server.
        body.ShouldNotContain("providerSettings", Case.Insensitive);
        body.ShouldNotContain("Judge:Key:Name");

        calls.ShouldBe(0);
    }

    [Fact]
    public async Task The_judge_model_is_null_when_the_host_bound_none()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.GetAsync(LoopCriteria);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var json = await TraconTestHost.ReadJsonAsync(response);
        json.GetProperty("judgeModel").ValueKind.ShouldBe(JsonValueKind.Null);
        json.GetProperty("kinds").GetArrayLength().ShouldBe(5);
    }

    [Fact]
    public async Task A_caller_who_is_not_a_Reader_is_refused()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services => TestAuthenticationHandler.Add(services)
                .AddAuthorizationBuilder()
                .AddPolicy(TraconPolicies.Reader, static policy => policy.RequireAssertion(static _ => false)));

        using var response = await host.Client.GetAsync(LoopCriteria);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("AgentsRead", HttpStatusCode.OK)]
    [InlineData("RunsRead", HttpStatusCode.Forbidden)]
    public async Task An_api_key_needs_the_AgentsRead_scope(string scope, HttpStatusCode expected)
    {
        await using var host = await TraconTestHost.StartAsync();

        var created = await ApiKeyEndpointTests.CreateKeyAsync(host, "loop-reader", scope);

        using var request = new HttpRequestMessage(HttpMethod.Get, LoopCriteria);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.PlaintextKey);

        using var response = await host.Client.SendAsync(request);

        response.StatusCode.ShouldBe(expected);
    }

    [Fact]
    public async Task A_mode_the_agent_does_not_have_is_refused_when_the_definition_is_saved()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents", UriKind.Relative),
            new AgentDefinitionRequest
            {
                Name = "mode-typo",
                Instructions = "Work the list.",
                Model = new ModelBinding { Provider = "echo", Model = "echo-1" },
                Harness = LoopOverModes("exeucte"),
            });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
        var message = JsonDocument.Parse(body).RootElement.GetProperty("messages").EnumerateArray().ShouldHaveSingleItem();
        message.GetProperty("code").GetString().ShouldBe("loop_criterion_mode_unknown");
        message.GetProperty("path").GetString().ShouldBe("harness.loop.criteria[0].modes[0]");
        (await host.Services.GetRequiredService<IAgentDefinitionStore>().GetAsync("mode-typo")).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stored_definition_with_an_unknown_mode_still_runs_and_logs_a_warning(bool providerOff)
    {
        await using var host = await TraconTestHost.StartAsync();

        // Written past the endpoints, as a definition saved before the names were checked.
        await host.Services.GetRequiredService<IAgentDefinitionStore>().SaveAsync(new AgentDefinition
        {
            TenantId = "default",
            Name = "stored-mode-typo",
            Instructions = "Work the list.",
            Model = new ModelBinding { Provider = "echo", Model = "echo-1" },
            Harness = LoopOverModes("exeucte") with { DisableAgentModeProvider = providerOff },
        });

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/stored-mode-typo/run", UriKind.Relative),
            new AgentRunRequest { Message = "go" });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldNotContain("event: error");
        host.Logs.Entries
            .Where(static entry => entry.StartsWith("Warning ", StringComparison.Ordinal) && entry.Contains("'exeucte'", StringComparison.Ordinal))
            .ShouldHaveSingleItem()
            .ShouldContain("stored-mode-typo");

        // With the provider off the framework's criterion cannot read a mode: it fails, and the loop stops.
        host.Logs.Entries
            .Any(static entry => entry.Contains("failed to evaluate", StringComparison.Ordinal))
            .ShouldBe(providerOff);
    }

    [Fact]
    public async Task A_definition_that_names_an_extension_and_no_modes_is_saved_and_the_report_warns()
    {
        await using var host = await TraconTestHost.StartAsync(builder => builder.AddAgentExtension("noop", static _ => { }));
        var request = new AgentDefinitionRequest
        {
            Name = "extension-mode-typo",
            Instructions = "Work the list.",
            Model = new ModelBinding { Provider = "echo", Model = "echo-1" },
            Harness = LoopOverModes("exeucte"),
            ExtensionNames = ["noop"],
        };

        using var saved = await host.Client.PostAsJsonAsync(new Uri("/tracon/api/agents", UriKind.Relative), request);
        saved.StatusCode.ShouldBe(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync());

        using var validated = await host.Client.PostAsJsonAsync(new Uri("/tracon/api/agents/validate", UriKind.Relative), request);
        var report = await TraconTestHost.ReadJsonAsync(validated);
        report.GetProperty("valid").GetBoolean().ShouldBeTrue();
        var message = report.GetProperty("messages").EnumerateArray().ShouldHaveSingleItem();
        message.GetProperty("code").GetString().ShouldBe("loop_criterion_mode_unknown");
        message.GetProperty("severity").GetString().ShouldBe("Warning");
    }

    [Theory]
    [InlineData("todoCompletion")]
    [InlineData("backgroundTaskCompletion")]
    public async Task A_criterion_that_can_never_work_is_refused_when_the_definition_is_saved_and_a_stored_one_still_runs(string kind)
    {
        await using var host = await TraconTestHost.StartAsync();
        var harness = new HarnessSettings
        {
            DisableTodoProvider = true,
            Loop = new LoopSettings { Criteria = [new LoopCriterion { Kind = kind }] },
        };

        using (var saved = await host.Client.PostAsJsonAsync(
                   new Uri("/tracon/api/agents", UriKind.Relative),
                   new AgentDefinitionRequest
                   {
                       Name = "no-provider",
                       Instructions = "Work the list.",
                       Model = new ModelBinding { Provider = "echo", Model = "echo-1" },
                       Harness = harness,
                   }))
        {
            var refused = await saved.Content.ReadAsStringAsync();
            saved.StatusCode.ShouldBe(HttpStatusCode.BadRequest, refused);
            var message = JsonDocument.Parse(refused).RootElement.GetProperty("messages").EnumerateArray().ShouldHaveSingleItem();
            message.GetProperty("code").GetString().ShouldBe("loop_criterion_unavailable");
            message.GetProperty("path").GetString().ShouldBe("harness.loop.criteria[0].kind");
        }

        // Written past the endpoints, as a definition saved before the rule.
        await host.Services.GetRequiredService<IAgentDefinitionStore>().SaveAsync(new AgentDefinition
        {
            TenantId = "default",
            Name = "stored-no-provider",
            Instructions = "Work the list.",
            Model = new ModelBinding { Provider = "echo", Model = "echo-1" },
            Harness = harness,
        });

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/stored-no-provider/run", UriKind.Relative),
            new AgentRunRequest { Message = "go" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldNotContain("event: error");
        host.Logs.Entries.ShouldContain(static entry =>
            entry.StartsWith("Warning ", StringComparison.Ordinal) && entry.Contains("loop_criterion_unavailable", StringComparison.Ordinal));

        // What the finding is about: the framework's criterion throws, and the loop stops.
        host.Logs.Entries.ShouldContain(static entry => entry.Contains("failed to evaluate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_criterion_works_with_the_providers_an_extension_adds()
    {
        await using var host = await TraconTestHost.StartAsync(static builder => builder.AddAgentExtension(
            "providers",
            static context => context.HarnessAgentOptions!.AIContextProviders =
            [
                .. context.HarnessAgentOptions.AIContextProviders ?? [],
                new TodoProvider(),
                new AgentModeProvider(new AgentModeProviderOptions
                {
                    Modes = [new AgentModeProviderOptions.AgentMode("review", "Review only.")],
                }),
            ]));

        using (var saved = await host.Client.PostAsJsonAsync(
                   new Uri("/tracon/api/agents", UriKind.Relative),
                   new AgentDefinitionRequest
                   {
                       Name = "extended",
                       Instructions = "Work the list.",
                       Model = new ModelBinding { Provider = "echo", Model = "echo-1" },
                       Harness = LoopOverModes("review") with { DisableTodoProvider = true, DisableAgentModeProvider = true },
                       ExtensionNames = ["providers"],
                   }))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync());
        }

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/extended/run", UriKind.Relative),
            new AgentRunRequest { Message = "go" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldNotContain("event: error");
        host.Logs.Entries.ShouldNotContain(static entry =>
            entry.Contains("failed to evaluate", StringComparison.Ordinal) || entry.Contains("loop_criterion_", StringComparison.Ordinal));
    }

    private static HarnessSettings LoopOverModes(params string[] modes)
        => new()
        {
            Loop = new LoopSettings { Criteria = [new LoopCriterion { Kind = "todoCompletion", Modes = modes }] },
        };
}
#pragma warning restore MAAI001
