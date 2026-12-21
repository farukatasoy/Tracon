using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Approvals;

/// <summary>
/// The rule that asks the gates of a tool's chain about a call before its approval request is opened, one case at a time,
/// against the real chain a registry builds. The runs that prove what the person and the model see are
/// the functional tests; this class holds what each answer of the rule means.
/// </summary>
public sealed class ToolApprovalPreCheckTests
{
    private const string Tool = "cancel_order";

    [Fact]
    public async Task A_call_the_handler_refuses_is_let_through_with_the_refusal_held_for_the_gate()
    {
        var handler = new Handler(ToolAuthorizationResult.Deny("No orders for you."));
        var (rule, ledger, _) = await RuleAsync(handler: handler);

        (await rule.RefusesAsync()).ShouldBeTrue();

        var held = ledger.Peek(rule.CallId).ShouldNotBeNull();

        held.Gate.ShouldBe(nameof(ToolGate.Authorization));
        held.Reason.ShouldBe("No orders for you.");
        handler.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task A_denial_with_no_text_is_held_with_the_default_text_and_the_rule_does_not_throw(string? reason)
    {
        // A result can be built with no text (the type does not forbid it). Holding it as it came would throw out of the
        // framework's rule, which does not catch, and end the run: the chain gives the model the default sentence for the
        // same result, so the rule hands it the same.
        var handler = new Handler(new ToolAuthorizationResult { IsAllowed = false, Reason = reason });
        var (rule, ledger, _) = await RuleAsync(handler: handler);

        (await rule.RefusesAsync()).ShouldBeTrue();

        var held = ledger.Peek(rule.CallId).ShouldNotBeNull();

        held.Gate.ShouldBe(nameof(ToolGate.Authorization));
        held.Reason.ShouldBe("This tool call was not authorized.");
    }

    [Fact]
    public async Task A_call_every_gate_allows_is_left_to_the_caller_and_holds_nothing()
    {
        var handler = new Handler(ToolAuthorizationResult.Allow());
        var validator = new Validator(ToolArgumentsValidationResult.Valid);
        var (rule, ledger, _) = await RuleAsync(handler: handler, validator: validator);

        (await rule.RefusesAsync()).ShouldBeFalse();

        ledger.Peek(rule.CallId).ShouldBeNull();
        handler.Calls.ShouldBe(1);
        validator.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task The_tenant_policy_is_asked_first_and_a_call_it_refuses_never_reaches_the_handler()
    {
        var store = new InMemoryTenantToolPolicyStore();
        await store.UpsertAsync("default", ["another_tool"], [], TestContext.Current.CancellationToken);

        var handler = new Handler(ToolAuthorizationResult.Allow());
        var (rule, ledger, _) = await RuleAsync(handler: handler, policy: TestData.ToolPolicyGate(store));

        (await rule.RefusesAsync()).ShouldBeTrue();

        ledger.Peek(rule.CallId).ShouldNotBeNull().Reason.ShouldBe("This tool is not enabled for this tenant.");
        handler.Calls.ShouldBe(0, "the consumer's code is not called for a call that cannot run");
    }

    [Fact]
    public async Task Arguments_the_validator_rejects_are_held_as_a_validation_refusal_after_the_handler_allowed_the_call()
    {
        var handler = new Handler(ToolAuthorizationResult.Allow());
        var (rule, ledger, _) = await RuleAsync(
            handler: handler,
            validator: new Validator(ToolArgumentsValidationResult.Invalid("The order id is not recognized.")));

        (await rule.RefusesAsync()).ShouldBeTrue();

        var held = ledger.Peek(rule.CallId).ShouldNotBeNull();

        held.Gate.ShouldBe(nameof(ToolGate.Validation));
        held.Reason.ShouldBe("The order id is not recognized.");
        handler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task The_validator_is_not_asked_about_a_call_the_handler_already_refused()
    {
        var validator = new Validator(ToolArgumentsValidationResult.Valid);
        var (rule, _, _) = await RuleAsync(handler: new Handler(ToolAuthorizationResult.Deny("No.")), validator: validator);

        (await rule.RefusesAsync()).ShouldBeTrue();

        validator.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task The_validator_gets_the_arguments_the_model_made()
    {
        var validator = new Validator(ToolArgumentsValidationResult.Valid);
        var (rule, _, _) = await RuleAsync(validator: validator);

        await rule.RefusesAsync();

        validator.Seen.ShouldNotBeNull().TryGetValue("orderId", out var orderId).ShouldBeTrue();
        orderId.ShouldBe("ORD-7");
    }

    [Fact]
    public async Task A_handler_that_throws_refuses_the_call_with_the_generic_text_and_does_not_throw()
    {
        var (rule, ledger, _) = await RuleAsync(handler: new Handler(new InvalidOperationException("the directory is down")));

        (await rule.RefusesAsync()).ShouldBeTrue();

        ledger.Peek(rule.CallId).ShouldNotBeNull().Reason
            .ShouldBe("The authorization check failed. This call was denied and can be retried.");
    }

    [Fact]
    public async Task A_validator_that_throws_rejects_the_call_with_the_generic_text_and_does_not_throw()
    {
        var (rule, ledger, _) = await RuleAsync(validator: new Validator(new InvalidOperationException("the schema service is down")));

        (await rule.RefusesAsync()).ShouldBeTrue();

        ledger.Peek(rule.CallId).ShouldNotBeNull().Reason
            .ShouldBe("The argument validation check failed. This call was rejected and can be retried.");
    }

    [Fact]
    public async Task A_cancellation_is_not_a_refusal_and_is_thrown_to_the_caller()
    {
        using var source = new CancellationTokenSource();
        var handler = new Handler(async token =>
        {
            await source.CancelAsync();
            token.ThrowIfCancellationRequested();

            return ToolAuthorizationResult.Allow();
        });

        var (rule, ledger, _) = await RuleAsync(handler: handler, token: source.Token);

        await Should.ThrowAsync<OperationCanceledException>(async () => await rule.RefusesAsync());

        ledger.Peek(rule.CallId).ShouldBeNull("a canceled run holds no refusal");
    }

    [Fact]
    public async Task A_tool_the_model_was_not_offered_is_left_to_ask()
    {
        var (rule, ledger, _) = await RuleAsync(handler: new Handler(ToolAuthorizationResult.Deny("No.")), offered: []);

        (await rule.RefusesAsync()).ShouldBeFalse();

        ledger.Peek(rule.CallId).ShouldBeNull();
    }

    [Fact]
    public async Task A_tool_with_no_gate_layer_is_left_to_ask()
    {
        // A tool of a provider that an agent extension adds is not in Tracon's chain: nothing governs the call, before
        // or after the approval, so the rule has nothing to ask.
        var bare = AIFunctionFactory.Create(() => "x", Tool);
        var (rule, _, _) = await RuleAsync(offered: [new ApprovalRequiredAIFunction(bare)]);

        (await rule.RefusesAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_call_made_outside_a_run_is_left_to_ask()
    {
        var (rule, ledger, _) = await RuleAsync(handler: new Handler(ToolAuthorizationResult.Deny("No.")), withScope: false);

        (await rule.RefusesAsync()).ShouldBeFalse();

        ledger.Peek(rule.CallId).ShouldBeNull();
    }

    [Fact]
    public async Task A_run_with_no_session_to_hold_the_refusal_in_leaves_the_request_to_the_caller()
    {
        var (rule, ledger, _) = await RuleAsync(handler: new Handler(ToolAuthorizationResult.Deny("No.")), withSession: false);

        (await rule.RefusesAsync()).ShouldBeFalse("a call let through with nothing held could run");

        ledger.Peek(rule.CallId).ShouldBeNull();
    }

    [Fact]
    public async Task A_call_every_gate_allows_ends_a_refusal_an_earlier_call_with_its_identity_left_in_the_session()
    {
        var (rule, _, _) = await RuleAsync(handler: new Handler(ToolAuthorizationResult.Allow()));
        var session = rule.Context.Session.ShouldNotBeNull();

        HoldStale(session);

        (await rule.RefusesAsync()).ShouldBeFalse();

        ToolGateRefusals.IsHeld(session, rule.CallId, Tool).ShouldBeFalse("the allowed call's request is asked about");
    }

    [Fact]
    public async Task A_call_a_gate_refuses_holds_its_own_refusal_and_does_not_end_it()
    {
        var (rule, _, _) = await RuleAsync(handler: new Handler(ToolAuthorizationResult.Deny("No orders for you.")));
        var session = rule.Context.Session.ShouldNotBeNull();

        HoldStale(session);

        (await rule.RefusesAsync()).ShouldBeTrue();

        session.StateBag.TryGetValue<HeldToolRefusal>("Tracon.ToolGate.Refusal:" + rule.CallId, out var held, TraconCoreJsonContext.Default.Options)
            .ShouldBeTrue("the refused call's refusal is held for the next run");
        held.ShouldNotBeNull().Reason.ShouldBe("No orders for you.");
    }

    [Fact]
    public async Task A_tool_the_model_was_not_offered_leaves_a_refusal_in_the_session_as_it_was()
    {
        // The pre-check decides nothing about a call it cannot find, so it ends nothing either.
        var (rule, _, _) = await RuleAsync(handler: new Handler(ToolAuthorizationResult.Allow()), offered: []);
        var session = rule.Context.Session.ShouldNotBeNull();

        HoldStale(session);

        (await rule.RefusesAsync()).ShouldBeFalse();

        ToolGateRefusals.IsHeld(session, rule.CallId, Tool).ShouldBeTrue();
    }

    /// <summary>A refusal an earlier call with the identity of the rule's call left in the session.</summary>
    private static void HoldStale(AgentSession session)
        => session.StateBag.SetValue(
            "Tracon.ToolGate.Refusal:call-1",
            new HeldToolRefusal { Gate = nameof(ToolGate.Authorization), Reason = "Refused long ago.", ToolName = Tool },
            TraconCoreJsonContext.Default.Options);

    private static async Task<(Rule Rule, ToolCallGateLedger Ledger, AIFunctionDeclaration Tool)> RuleAsync(
        Handler? handler = null,
        Validator? validator = null,
        TenantToolPolicyGate? policy = null,
        IReadOnlyList<AITool>? offered = null,
        bool withScope = true,
        bool withSession = true,
        CancellationToken token = default)
    {
        var registry = new ToolRegistry(
            [new TraconToolRegistration(AIFunctionFactory.Create((string orderId) => $"{orderId} canceled.", Tool)) { RequiresApproval = true }],
            handler ?? new Handler(ToolAuthorizationResult.Allow()),
            policy ?? TestData.OpenToolPolicy(),
            TestData.NoApprovalPolicies(),
            validator ?? (IToolArgumentsValidator)NoOpToolArgumentsValidator.Instance,
            TestData.DefaultOptionsMonitor(),
            attribution: null,
            NullLogger<AuthorizingAIFunction>.Instance,
            NullLogger<TimeoutAIFunction>.Instance,
            NullLogger<ValidatingAIFunction>.Instance);

        registry.TryGet(Tool, out var tool).ShouldBeTrue();

        var ledger = new ToolCallGateLedger();
        ledger.Record(offered is null ? [tool!] : [.. offered], token);

        var agent = new ChatClientAgent(new FakeChatClient());
        var session = withSession ? await agent.CreateSessionAsync(TestContext.Current.CancellationToken) : null;

        var call = new FunctionCallContent("call-1", Tool, new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = "ORD-7" });
        var context = new ToolAutoApprovalRuleContext(call, agent, session!, [], new AgentRunOptions());

        var scope = withScope
            ? new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), ToolCallGates = ledger }
            : null;

        return (new Rule(context, "call-1", scope), ledger, tool!);
    }

    [Fact]
    public void A_later_approval_request_reusing_a_fixed_call_id_stays_pending()
    {
        var firstCall = new FunctionCallContent("fixed-call", Tool, new Dictionary<string, object?>(StringComparer.Ordinal));
        var firstRequest = new ToolApprovalRequestContent("ficc_fixed-call", firstCall);
        var firstResponse = firstRequest.CreateResponse(approved: true);
        var firstResult = new FunctionResultContent("fixed-call", "done");

        var secondCall = new FunctionCallContent("fixed-call", Tool, new Dictionary<string, object?>(StringComparer.Ordinal));
        var secondRequest = new ToolApprovalRequestContent("ficc_fixed-call", secondCall);

        IReadOnlyList<ChatMessage> history =
        [
            new ChatMessage(ChatRole.Assistant, [firstRequest]),
            new ChatMessage(ChatRole.User, [firstResponse]),
            new ChatMessage(ChatRole.Tool, [firstResult]),
            new ChatMessage(ChatRole.Assistant, [secondRequest]),
        ];

        var pending = PendingToolApprovals.Collect(history, session: null);

        pending.ShouldContainKey("ficc_fixed-call");
        pending["ficc_fixed-call"].ShouldBeSameAs(secondRequest);
    }

    /// <summary>The rule, the context it is asked about, the call it is asked for and the run it is asked in.</summary>
    private sealed record Rule(ToolAutoApprovalRuleContext Context, string CallId, AgentRunScope? Scope)
    {
        /// <summary>
        /// Asks the rule inside the run's scope. The scope is set in this method's own body, which is the body the rule is
        /// called from: an ambient value written in a helper does not flow back to its caller, and does flow to what the
        /// helper calls.
        /// </summary>
        public async ValueTask<bool> RefusesAsync()
        {
            TraconRunContext.SetCurrent(Scope);

            try
            {
                return await ToolApprovalPreCheck.RefusesAsync(Context).ConfigureAwait(false);
            }
            finally
            {
                TraconRunContext.SetCurrent(null);
            }
        }
    }

    private sealed class Handler : IToolAuthorizationHandler
    {
        private readonly Func<CancellationToken, Task<ToolAuthorizationResult>> _decide;
        private int _calls;

        public Handler(ToolAuthorizationResult answer) => _decide = _ => Task.FromResult(answer);

        public Handler(Exception failure) => _decide = _ => Task.FromException<ToolAuthorizationResult>(failure);

        public Handler(Func<CancellationToken, Task<ToolAuthorizationResult>> decide) => _decide = decide;

        public int Calls => Volatile.Read(ref _calls);

        public async ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            return await _decide(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class Validator : IToolArgumentsValidator
    {
        private readonly Func<ToolArgumentsValidationResult> _decide;
        private int _calls;

        public Validator(ToolArgumentsValidationResult answer) => _decide = () => answer;

        public Validator(Exception failure) => _decide = () => throw failure;

        public int Calls => Volatile.Read(ref _calls);

        public AIFunctionArguments? Seen { get; private set; }

        public ValueTask<ToolArgumentsValidationResult> ValidateAsync(
            ToolDescriptor tool, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Seen = arguments;

            return ValueTask.FromResult(_decide());
        }
    }
}
