using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Tools;

/// <summary>
/// The refusals the approval pre-check holds for the gates of the tool chain: read once, by the gate that made them, from
/// the run or, for the run that comes after, from the session.
/// </summary>
public sealed class ToolGateRefusalsTests
{
    private const string Call = "call-1";

    [Fact]
    public async Task A_refusal_is_read_once_by_the_gate_that_made_it_and_the_other_gate_leaves_it()
    {
        var ledger = new ToolCallGateLedger();
        var agent = new ChatClientAgent(new FakeChatClient());
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        string?[] seen = [];

        await InRunAsync(
            ledger,
            session,
            () =>
            {
                ToolGateRefusals.Hold(session, Call, ToolGate.Validation, "The order id is not recognized.");

                var authorization = ToolGateRefusals.Take(Call, ToolGate.Authorization);
                var validation = ToolGateRefusals.Take(Call, ToolGate.Validation);
                var again = ToolGateRefusals.Take(Call, ToolGate.Validation);

                seen = [authorization, validation, again];
            });

        seen.ShouldBe([null, "The order id is not recognized.", null]);
        ledger.Peek(Call).ShouldBeNull("taken from the run");
        session.StateBag.TryGetValue<HeldToolRefusal>("Tracon.ToolGate.Refusal:" + Call, out var left, TraconCoreJsonContext.Default.Options)
            .ShouldBeFalse("taken from the session too: it can be read once");
        left.ShouldBeNull();
    }

    [Fact]
    public async Task A_refusal_is_read_from_the_run_when_the_loop_does_not_see_the_session()
    {
        // The tool-call loop reads the session through the ambient run context of the agent. A refusal that depended on it
        // would be lost to a loop that runs outside it, and the body would run with no one having approved it.
        var ledger = new ToolCallGateLedger();
        var agent = new ChatClientAgent(new FakeChatClient());
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), ToolCallGates = ledger });

        try
        {
            ToolGateRefusals.Hold(session, Call, ToolGate.Authorization, "No orders for you.");

            AIAgent.CurrentRunContext.ShouldBeNull("no agent is running here");
            ToolGateRefusals.Take(Call, ToolGate.Authorization).ShouldBe("No orders for you.");
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    [Fact]
    public async Task A_refusal_survives_the_session_being_saved_and_read_back_and_is_read_in_a_run_of_its_own()
    {
        var agent = new ChatClientAgent(new FakeChatClient());
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        await InRunAsync(
            new ToolCallGateLedger(),
            session,
            () => ToolGateRefusals.Hold(session, Call, ToolGate.Authorization, "No orders for you."));

        var saved = await agent.SerializeSessionAsync(session, cancellationToken: TestContext.Current.CancellationToken);
        var restored = await agent.DeserializeSessionAsync(saved, cancellationToken: TestContext.Current.CancellationToken);

        string? read = null;

        // A run that comes after has a ledger of its own: the session is the only place the refusal can come from.
        await InRunAsync(new ToolCallGateLedger(), restored, () => read = ToolGateRefusals.Take(Call, ToolGate.Authorization));

        read.ShouldBe("No orders for you.");
    }

    [Fact]
    public void A_call_made_outside_a_run_reads_nothing()
    {
        ToolGateRefusals.Take(Call, ToolGate.Authorization).ShouldBeNull();
        ToolGateRefusals.Take(string.Empty, ToolGate.Authorization).ShouldBeNull();
    }

    /// <summary>Runs <paramref name="body"/> as a tool of an agent would be run: inside the agent's run, in a run scope.</summary>
    private static async Task InRunAsync(ToolCallGateLedger ledger, AgentSession session, Action body)
    {
        var probe = new ProbeAgent(new ChatClientAgent(new FakeChatClient()), body);

        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), ToolCallGates = ledger });

        try
        {
            await probe.RunAsync("go", session, cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    /// <summary>An agent that runs a body inside its own run, where the framework's ambient run context is set.</summary>
    private sealed class ProbeAgent(AIAgent inner, Action body) : DelegatingAIAgent(inner)
    {
        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            body();

            return base.RunCoreAsync(messages, session, options, cancellationToken);
        }
    }
}
