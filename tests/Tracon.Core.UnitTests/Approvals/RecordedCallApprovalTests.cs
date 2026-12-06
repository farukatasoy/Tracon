using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Approvals;

/// <summary>
/// The rule that lets a continued call through the approval step when the interrupted run recorded it, one answer at a
/// time, against the real chain a registry builds and the real player. The runs that prove what the person, the model
/// and the file store see are the functional tests (<c>RunContinuationWorkspaceTests</c>).
/// </summary>
public sealed class RecordedCallApprovalTests
{
    private const string Tool = "cancel_order";

    [Fact]
    public async Task A_recorded_call_is_let_through_and_marked_in_the_run_and_in_the_session()
    {
        var setup = await SetupAsync();

        (await setup.AskAsync()).ShouldBeTrue();

        setup.Ledger.IsRecordPass("call-1", Tool).ShouldBeTrue();
        setup.Session!.StateBag.TryGetValue<string>("Tracon.ToolPlayback.RecordPass:call-1", out var marked, TraconCoreJsonContext.Default.Options)
            .ShouldBeTrue();
        marked.ShouldBe(Tool);
        setup.Playback.HasRecord(Tool, new AIFunctionArguments(StringComparer.Ordinal) { ["orderId"] = "ORD-7" })
            .ShouldBeTrue("the rule consumed the record");
    }

    [Fact]
    public async Task A_call_whose_argument_differs_from_the_record_asks_for_approval()
    {
        var setup = await SetupAsync(orderId: "ORD-8");

        (await setup.AskAsync()).ShouldBeFalse();
        setup.Ledger.IsRecordPass("call-1", Tool).ShouldBeFalse();
    }

    [Fact]
    public async Task A_call_with_no_identity_cannot_be_marked_and_asks_for_approval()
    {
        var setup = await SetupAsync(callId: string.Empty);

        (await setup.AskAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_call_outside_a_run_ledger_cannot_be_marked_and_asks_for_approval()
    {
        var setup = await SetupAsync(withScope: false);

        (await setup.AskAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_call_with_no_session_cannot_be_marked_for_the_run_that_comes_after_and_asks_for_approval()
    {
        var setup = await SetupAsync(withSession: false);

        (await setup.AskAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_tool_with_no_player_has_no_record_and_asks_for_approval()
    {
        // A normal run and the run that carries out a decision compile without the player.
        var setup = await SetupAsync(wrapWithPlayer: false);

        (await setup.AskAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task A_mark_the_session_holds_for_an_earlier_call_with_the_same_identity_ends_when_this_call_is_not_let_through()
    {
        // Some models give every call the same identity. A mark left by an earlier call must not refuse this one after a
        // person approves it.
        var setup = await SetupAsync(orderId: "ORD-8");
        setup.Session!.StateBag.SetValue("Tracon.ToolPlayback.RecordPass:call-1", Tool, TraconCoreJsonContext.Default.Options);

        (await setup.AskAsync()).ShouldBeFalse();

        setup.Session.StateBag.TryGetValue<string>("Tracon.ToolPlayback.RecordPass:call-1", out _, TraconCoreJsonContext.Default.Options)
            .ShouldBeFalse();
    }

    private static async Task<Setup> SetupAsync(
        string orderId = "ORD-7",
        string callId = "call-1",
        bool withScope = true,
        bool withSession = true,
        bool wrapWithPlayer = true)
    {
        var registry = new ToolRegistry(
            [new TraconToolRegistration(AIFunctionFactory.Create((string orderId) => $"{orderId} canceled.", Tool)) { RequiresApproval = true }],
            new AllowAllToolAuthorizationHandler(),
            TestData.OpenToolPolicy(),
            TestData.NoApprovalPolicies(),
            NoOpToolArgumentsValidator.Instance,
            TestData.DefaultOptionsMonitor(),
            attribution: null,
            NullLogger<AuthorizingAIFunction>.Instance,
            NullLogger<TimeoutAIFunction>.Instance,
            NullLogger<ValidatingAIFunction>.Instance);

        registry.TryGet(Tool, out var tool).ShouldBeTrue();

        var playback = new RecordedToolPlayback(
            [
                new ToolInvocationRecord
                {
                    Id = Guid.NewGuid(),
                    RunId = Guid.NewGuid(),
                    ToolName = Tool,
                    Arguments = "orderId=ORD-7",
                    Result = "ORD-7 canceled.",
                    CreatedAt = DateTimeOffset.UtcNow,
                },
            ],
            ToolPlaybackMismatchPolicy.RunLive);

        var ledger = new ToolCallGateLedger();
        ledger.Record([wrapWithPlayer ? playback.Wrap((AIFunction)tool!) : tool!], CancellationToken.None);

        var agent = new ChatClientAgent(new FakeChatClient());
        var session = withSession ? await agent.CreateSessionAsync(TestContext.Current.CancellationToken) : null;

        var call = new FunctionCallContent(callId, Tool, new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = orderId });
        var context = new ToolAutoApprovalRuleContext(call, agent, session!, [], new AgentRunOptions());

        var scope = withScope
            ? new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), ToolCallGates = ledger }
            : null;

        return new Setup(context, scope, ledger, session, playback);
    }

    /// <summary>The rule's context, the run it is asked in and what it may write.</summary>
    private sealed record Setup(
        ToolAutoApprovalRuleContext Context,
        AgentRunScope? Scope,
        ToolCallGateLedger Ledger,
        AgentSession? Session,
        RecordedToolPlayback Playback)
    {
        /// <summary>
        /// Asks the rule inside the run's scope, set in this method's own body: an ambient value written in a helper does
        /// not flow back to its caller.
        /// </summary>
        public async ValueTask<bool> AskAsync()
        {
            TraconRunContext.SetCurrent(Scope);

            try
            {
                return await RecordedCallApproval.PassesAsync(Context).ConfigureAwait(false);
            }
            finally
            {
                TraconRunContext.SetCurrent(null);
            }
        }
    }
}
