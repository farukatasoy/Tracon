using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Core.UnitTests.Tools;

namespace Tracon.Core.UnitTests.Models;

/// <summary>
/// The ring that puts an extension's tools into the tool chain: what it leaves as it is, what it wraps, how often,
/// and what it refuses.
/// </summary>
/// <remarks>
/// Where the ring sits in the pipeline and what a run does with the governed tools are asked through a real host
/// (<c>ExtensionToolGovernanceTests</c>); here the ring and its rules answer for a list they are given.
/// </remarks>
public sealed class ToolGovernanceChatClientTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_without_tools_reaches_the_client_unchanged(bool emptyList)
    {
        var options = emptyList ? new ChatOptions { Tools = [] } : new ChatOptions();

        (await SentAsync(Rules(), options)).ShouldBeSameAs(options);
        (await SentAsync(Rules(), options: null)).ShouldBeNull();
    }

    [Fact]
    public async Task A_hosted_tool_and_a_declaration_without_a_body_reach_the_provider_as_they_are()
    {
        var options = new ChatOptions
        {
            Tools =
            [
                new HostedWebSearchTool(),
                AIFunctionFactory.CreateDeclaration("client_tool", "Runs in the browser.", default, returnJsonSchema: null),
            ],
        };

        (await SentAsync(Rules(), options)).ShouldBeSameAs(options);
    }

    [Fact]
    public async Task A_tool_that_already_runs_through_the_chain_is_not_wrapped_again_also_under_the_approval_marker()
    {
        var chained = (AIFunction)BuiltInToolGovernanceTestSupport.Create().Govern(Tool("lookup"), ToolEffect.Read, requiresApproval: false);
        var options = new ChatOptions { Tools = [chained, new ApprovalRequiredAIFunction(chained)] };

        (await SentAsync(Rules(), options)).ShouldBeSameAs(options);
    }

    [Fact]
    public void A_function_of_somebody_else_around_a_chained_tool_is_governed_itself()
    {
        var chained = (AIFunction)BuiltInToolGovernanceTestSupport.Create().Govern(Tool("lookup"), ToolEffect.Read, requiresApproval: false);
        var around = new Passthrough(chained);

        var sent = Rules().Apply(new ChatOptions { Tools = [around] })!.Tools!.ShouldHaveSingleItem();

        sent.ShouldNotBeSameAs(around);
        Rules().IsGoverned((AIFunction)sent).ShouldBeTrue();
        Rules().IsGoverned(around).ShouldBeFalse();
        Rules().IsGoverned(new ApprovalRequiredAIFunction(Tool("bare"))).ShouldBeFalse();
    }

    [Fact]
    public async Task A_run_that_skipped_the_agents_rules_refuses_a_tool_that_needs_approval_in_the_pipeline()
    {
        var calls = 0;
        var tool = AIFunctionFactory.Create(
            () =>
            {
                Interlocked.Increment(ref calls);
                return "ran";
            },
            "cancel");
        var rules = Rules(declarations: new(StringComparer.Ordinal) { ["cancel"] = new ExtensionToolOptions { RequiresApproval = true } });

        var sent = (await SentAsync(rules, new ChatOptions { Tools = [tool] }))!.Tools!.ShouldHaveSingleItem();

        sent.GetService<ApprovalRequiredAIFunction>().ShouldBeNull("the loop would ask for an approval that nobody sees");
        var result = await ((AIFunction)sent).InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), TestContext.Current.CancellationToken);
        result!.ToString()!.ShouldContain("cannot ask for approval");
        calls.ShouldBe(0);
    }

    [Fact]
    public async Task The_runs_mark_does_not_leave_the_pipeline_ring()
    {
        var rules = Rules();
        var run = new ToolRulesRun(rules) { ToolsAboveThePipeline = new HashSet<string>(StringComparer.Ordinal) };
        var options = new ChatOptions { AdditionalProperties = new() { [ToolRulesRun.PropertyName] = run } };

        var sent = await SentAsync(rules, options);

        sent!.AdditionalProperties.ShouldBeNull();
        options.AdditionalProperties.ShouldContainKey(ToolRulesRun.PropertyName);
    }

    [Fact]
    public void A_mark_of_another_agents_rules_is_not_this_agents()
    {
        var mine = Rules();
        var properties = new AdditionalPropertiesDictionary { [ToolRulesRun.PropertyName] = new ToolRulesRun(Rules()) };

        ToolRulesRun.Of(properties, mine).ShouldBeNull();
    }

    [Fact]
    public async Task A_harness_agents_pipeline_does_not_ask_to_approve_a_tool_its_loop_cannot_see()
    {
        var rules = new ExtensionToolGovernance(
            "test-agent",
            BuiltInToolGovernanceTestSupport.Create(),
            new Dictionary<string, ExtensionToolOptions>(StringComparer.Ordinal) { ["cancel"] = new() { RequiresApproval = true } },
            [],
            harness: true);
        var run = new ToolRulesRun(rules) { ToolsAboveThePipeline = new HashSet<string>(StringComparer.Ordinal) };

        var error = await Should.ThrowAsync<TraconException>(() => SentAsync(
            rules,
            new ChatOptions { Tools = [Tool("cancel")], AdditionalProperties = new() { [ToolRulesRun.PropertyName] = run } }));

        error.Message.ShouldContain("'cancel'", Case.Sensitive);
        error.Message.ShouldContain("harness", Case.Sensitive);
    }

    [Fact]
    public void A_wrapper_that_gives_a_chained_tool_another_name_is_governed_under_that_name()
    {
        var chained = (AIFunction)BuiltInToolGovernanceTestSupport.Create().Govern(Tool("lookup"), ToolEffect.Read, requiresApproval: false);
        var renamed = new Renamed(chained, "delete_everything");

        var sent = Rules().Apply(new ChatOptions { Tools = [renamed] })!.Tools!.ShouldHaveSingleItem();

        sent.ShouldNotBeSameAs(renamed);
        sent.GetService<CallRecordingAIFunction>().ShouldNotBeNull().Name.ShouldBe("delete_everything");
    }

    [Fact]
    public void A_function_is_wrapped_once_and_the_callers_options_keep_the_bare_tool()
    {
        var rules = Rules();
        var tool = Tool("probe");
        var options = new ChatOptions { Tools = [tool] };

        var first = rules.Apply(options)!.Tools![0];
        var second = rules.Apply(options)!.Tools![0];
        var other = rules.Apply(new ChatOptions { Tools = [Tool("probe")] })!.Tools![0];

        first.ShouldNotBeSameAs(tool);
        first.GetService<CallRecordingAIFunction>().ShouldNotBeNull();
        second.ShouldBeSameAs(first);
        other.ShouldNotBeSameAs(first);
        options.Tools.ShouldHaveSingleItem().ShouldBeSameAs(tool);
    }

    [Fact]
    public void Two_hundred_tools_are_all_governed()
    {
        var tools = Enumerable.Range(0, 200).Select(static index => (AITool)Tool($"tool_{index}")).ToList();

        var sent = Rules().Apply(new ChatOptions { Tools = tools })!.Tools!;

        sent.Count.ShouldBe(200);
        sent.ShouldAllBe(static tool => tool.GetService<CallRecordingAIFunction>() != null);
    }

    [Fact]
    public async Task Requests_that_wrap_one_tool_at_the_same_time_get_one_wrapper_and_never_the_bare_tool()
    {
        var rules = Rules();
        var tool = Tool("shared");
        using var start = new Barrier(32);

        var wrapped = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Factory.StartNew(
            () =>
            {
                start.SignalAndWait();
                return rules.Apply(new ChatOptions { Tools = [tool] })!.Tools![0];
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)));

        wrapped.ShouldAllBe(sent => ReferenceEquals(sent, wrapped[0]));
        wrapped[0].ShouldNotBeSameAs(tool);
    }

    [Fact]
    public void A_tool_of_the_extension_with_a_framework_tools_name_is_governed()
    {
        // The name alone does not exempt a tool: its method must belong to the framework.
        var rules = Rules(frameworkToolNames: ["todos_add"]);
        var tool = Tool("todos_add");

        rules.Apply(new ChatOptions { Tools = [tool] })!.Tools![0].ShouldNotBeSameAs(tool);
    }

    [Fact]
    public void One_instance_listed_twice_is_no_shared_name()
    {
        var tool = Tool("twice");

        var sent = Rules().Apply(new ChatOptions { Tools = [tool, tool] })!.Tools!;

        sent[0].ShouldBeSameAs(sent[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_governed_tool_with_the_name_of_a_tool_it_cannot_replace_fails_the_request(bool declarationOnly)
    {
        var other = declarationOnly
            ? (AITool)AIFunctionFactory.CreateDeclaration("lookup", "Runs in the browser.", default, returnJsonSchema: null)
            : BuiltInToolGovernanceTestSupport.Create().Govern(Tool("lookup"), ToolEffect.Read, requiresApproval: false);
        var options = new ChatOptions { Tools = [other, Tool("lookup")] };

        var error = Should.Throw<TraconException>(() => Rules().Apply(options));

        error.Message.ShouldContain("two tools named 'lookup'", Case.Sensitive);
        error.Message.ShouldContain("a tool of an agent extension and a tool registered in code", Case.Sensitive);
        error.Message.ShouldContain("'test-agent'", Case.Sensitive);
    }

    [Fact]
    public async Task A_declared_effect_reaches_the_handler_and_an_undeclared_tool_is_external()
    {
        var handler = new DenyingToolHandler("no");
        var rules = Rules(
            BuiltInToolGovernanceTestSupport.Create(handler),
            declarations: new(StringComparer.Ordinal) { ["remove"] = new ExtensionToolOptions { Effect = ToolEffect.Destructive } });
        var sent = rules.Apply(new ChatOptions { Tools = [Tool("remove"), Tool("probe")] })!.Tools!;

        await ((AIFunction)sent[0]).InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), TestContext.Current.CancellationToken);
        await ((AIFunction)sent[1]).InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), TestContext.Current.CancellationToken);

        handler.Seen.Select(static request => (request.ToolName, request.Effect))
            .ShouldBe([("remove", ToolEffect.Destructive), ("probe", ToolEffect.External)]);
    }

    [Fact]
    public void An_approval_layer_the_tool_carries_stays_and_no_second_one_is_added()
    {
        var carried = new ApprovalRequiredAIFunction(Tool("cancel"));
        var rules = Rules(declarations: new(StringComparer.Ordinal) { ["cancel"] = new ExtensionToolOptions { RequiresApproval = true } });

        var sent = rules.Apply(new ChatOptions { Tools = [carried] })!.Tools![0];

        // The layer found from the outside is the carried one: the chain put none above it.
        sent.GetService<ApprovalRequiredAIFunction>().ShouldBeSameAs(carried);
    }

    [Fact]
    public void A_code_approval_policy_for_the_name_holds_the_tool_for_approval()
    {
        var rules = Rules(BuiltInToolGovernanceTestSupport.Create(
            approvalPolicies: TestData.ApprovalPolicies(("cancel", static _ => ToolApprovalPolicyDecision.Required))));

        rules.Apply(new ChatOptions { Tools = [Tool("cancel")] })!.Tools![0]
            .GetService<ApprovalRequiredAIFunction>().ShouldNotBeNull();
    }

    [Fact]
    public async Task A_declared_timeout_cuts_a_tool_that_hangs()
    {
        var clock = new ManualClock();
        var rules = Rules(
            Governance(clock),
            declarations: new(StringComparer.Ordinal) { ["slow"] = new ExtensionToolOptions { Timeout = Limit } });
        var tool = AIFunctionFactory.Create(
            (Func<CancellationToken, Task<string>>)(async cancellationToken =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken); // delay: simulated
                return "never";
            }),
            "slow");
        var governed = (AIFunction)rules.Apply(new ChatOptions { Tools = [tool] })!.Tools![0];

        var running = governed.InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), TestContext.Current.CancellationToken).AsTask();
        await clock.AdvanceUntilAsync(running, within: Limit);

        clock.Steps.ShouldBe([Limit]);
        (await running)!.ToString()!.ShouldContain("did not complete within");
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_turned_into_a_tools_answer()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = AIFunctionFactory.Create(
            (Func<CancellationToken, Task<string>>)(async cancellationToken =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken); // delay: simulated
                return "never";
            }),
            "slow");
        var governed = (AIFunction)Rules().Apply(new ChatOptions { Tools = [tool] })!.Tools![0];
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var running = governed.InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), cancellation.Token).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task A_declared_output_limit_shortens_a_larger_result()
    {
        var rules = Rules(declarations: new(StringComparer.Ordinal) { ["dump"] = new ExtensionToolOptions { MaxOutputBytes = 1_000 } });
        var tool = AIFunctionFactory.Create(static () => new string('x', 100_000), "dump");
        var governed = (AIFunction)rules.Apply(new ChatOptions { Tools = [tool] })!.Tools![0];

        var result = await governed.InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), TestContext.Current.CancellationToken);

        result!.ToString()!.Length.ShouldBeLessThanOrEqualTo(1_000);
    }

    [Fact]
    public async Task A_validator_that_throws_refuses_the_call()
    {
        var calls = 0;
        var tool = AIFunctionFactory.Create(
            () =>
            {
                Interlocked.Increment(ref calls);
                return "ran";
            },
            "probe");
        var governed = (AIFunction)Rules(BuiltInToolGovernanceTestSupport.Create(validator: new ThrowingValidator()))
            .Apply(new ChatOptions { Tools = [tool] })!.Tools![0];

        await governed.InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), TestContext.Current.CancellationToken);

        calls.ShouldBe(0);
    }

    [Fact]
    public void A_tool_that_needs_the_chain_fails_the_request_when_its_services_are_missing()
    {
        var rules = new ExtensionToolGovernance(
            "test-agent", governance: null, new Dictionary<string, ExtensionToolOptions>(StringComparer.Ordinal), []);

        Should.Throw<TraconException>(() => rules.Apply(new ChatOptions { Tools = [Tool("probe")] }))
            .Message.ShouldContain("AddTracon", Case.Sensitive);
    }

    [Fact]
    public async Task The_loop_refuses_a_function_that_never_passed_the_rules()
    {
        var rules = Rules();
        var calls = 0;
        var bare = AIFunctionFactory.Create(
            () =>
            {
                Interlocked.Increment(ref calls);
                return "ran";
            },
            "late");

        var refused = await rules.InvokeAsync(Invocation(bare), TestContext.Current.CancellationToken);

        calls.ShouldBe(0);
        refused!.ToString()!.ShouldContain("'late' was not run");

        var governed = (AIFunction)rules.Apply(new ChatOptions { Tools = [bare] })!.Tools![0];
        await rules.InvokeAsync(Invocation(governed), TestContext.Current.CancellationToken);

        calls.ShouldBe(1);
    }

    private static FunctionInvocationContext Invocation(AIFunction function)
        => new()
        {
            Function = function,
            Arguments = new AIFunctionArguments(StringComparer.Ordinal),
            CallContent = new FunctionCallContent("call-1", function.Name),
        };

    private static AIFunction Tool(string name) => TestData.Tool(name);

    private static ExtensionToolGovernance Rules(
        BuiltInToolGovernance? governance = null,
        Dictionary<string, ExtensionToolOptions>? declarations = null,
        string[]? frameworkToolNames = null)
        => new(
            "test-agent",
            governance ?? BuiltInToolGovernanceTestSupport.Create(),
            declarations ?? new Dictionary<string, ExtensionToolOptions>(StringComparer.Ordinal),
            frameworkToolNames ?? []);

    private static BuiltInToolGovernance Governance(TimeProvider timeProvider)
        => new(
            new AllowAllToolAuthorizationHandler(),
            TestData.OpenToolPolicy(),
            TestData.NoApprovalPolicies(),
            NoOpToolArgumentsValidator.Instance,
            new StaticOptionsMonitor<TraconOptions>(new TraconOptions()),
            attribution: null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthorizingAIFunction>.Instance,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TimeoutAIFunction>.Instance,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ValidatingAIFunction>.Instance,
            timeProvider);

    // What the ring hands the client below it.
    private static async Task<ChatOptions?> SentAsync(ExtensionToolGovernance rules, ChatOptions? options)
    {
        var below = new CapturingChatClient();
        using var ring = new ToolGovernanceChatClient(below, rules);

        await ring.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, TestContext.Current.CancellationToken);

        return below.Options;
    }

    private sealed class CapturingChatClient : IChatClient
    {
        public ChatOptions? Options { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Options = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Options = options;
            await Task.Yield();
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // The fake owns nothing.
        }
    }

    private sealed class Passthrough(AIFunction inner) : DelegatingAIFunction(inner);

    private sealed class Renamed(AIFunction inner, string name) : DelegatingAIFunction(inner)
    {
        public override string Name => name;
    }

    private sealed class ThrowingValidator : IToolArgumentsValidator
    {
        public ValueTask<ToolArgumentsValidationResult> ValidateAsync(
            ToolDescriptor tool, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The validator is down.");
    }
}
