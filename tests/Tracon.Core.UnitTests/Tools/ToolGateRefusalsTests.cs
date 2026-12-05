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
    private const string Tool = "cancel_order";
    private const string OtherTool = "lookup_order";
    private const string Key = "Tracon.ToolGate.Refusal:" + Call;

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
                ToolGateRefusals.Hold(session, Call, Tool, ToolGate.Validation, "The order id is not recognized.");

                var authorization = ToolGateRefusals.Take(Call, Tool, ToolGate.Authorization);
                var validation = ToolGateRefusals.Take(Call, Tool, ToolGate.Validation);
                var again = ToolGateRefusals.Take(Call, Tool, ToolGate.Validation);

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
            ToolGateRefusals.Hold(session, Call, Tool, ToolGate.Authorization, "No orders for you.");

            AIAgent.CurrentRunContext.ShouldBeNull("no agent is running here");
            ToolGateRefusals.Take(Call, Tool, ToolGate.Authorization).ShouldBe("No orders for you.");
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
            () => ToolGateRefusals.Hold(session, Call, Tool, ToolGate.Authorization, "No orders for you."));

        var saved = await agent.SerializeSessionAsync(session, cancellationToken: TestContext.Current.CancellationToken);
        var restored = await agent.DeserializeSessionAsync(saved, cancellationToken: TestContext.Current.CancellationToken);

        string? read = null;

        // A run that comes after has a ledger of its own: the session is the only place the refusal can come from.
        await InRunAsync(new ToolCallGateLedger(), restored, () => read = ToolGateRefusals.Take(Call, Tool, ToolGate.Authorization));

        read.ShouldBe("No orders for you.");
    }

    [Fact]
    public void A_call_made_outside_a_run_reads_nothing()
    {
        ToolGateRefusals.Take(Call, Tool, ToolGate.Authorization).ShouldBeNull();
        ToolGateRefusals.Take(string.Empty, Tool, ToolGate.Authorization).ShouldBeNull();
    }

    [Fact]
    public async Task A_refusal_held_for_one_tool_does_not_refuse_another_tool_that_reuses_the_call_id_and_is_dropped()
    {
        var agent = new ChatClientAgent(new FakeChatClient());
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        await InRunAsync(new ToolCallGateLedger(), session, () => ToolGateRefusals.Hold(session, Call, Tool, ToolGate.Authorization, "No orders for you."));

        string? read = "unread";

        await InRunAsync(new ToolCallGateLedger(), session, () =>
        {
            ToolGateRefusals.Claim(Call, OtherTool);
            read = ToolGateRefusals.Take(Call, OtherTool, ToolGate.Authorization);
        });

        read.ShouldBeNull("the refusal was made for another tool's call");
        session.StateBag.TryGetValue<HeldToolRefusal>(Key, out _, TraconCoreJsonContext.Default.Options).ShouldBeFalse("a stale refusal is dropped");
    }

    [Fact]
    public async Task A_claimed_refusal_leaves_the_session_when_its_call_enters_the_chain_whichever_gate_decides()
    {
        var agent = new ChatClientAgent(new FakeChatClient());
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        await InRunAsync(new ToolCallGateLedger(), session, () => ToolGateRefusals.Hold(session, Call, Tool, ToolGate.Validation, "The order id is not recognized."));

        var ledger = new ToolCallGateLedger();
        string? authorization = "unread";

        // The next run: the call enters the chain, and the authorization gate refuses it freshly, so the validation gate
        // never asks. The session's copy has left with the call all the same.
        await InRunAsync(ledger, session, () =>
        {
            ToolGateRefusals.Claim(Call, Tool);
            authorization = ToolGateRefusals.Take(Call, Tool, ToolGate.Authorization);
        });

        authorization.ShouldBeNull();
        session.StateBag.TryGetValue<HeldToolRefusal>(Key, out _, TraconCoreJsonContext.Default.Options).ShouldBeFalse("the refusal ends with its call");
        ledger.Peek(Call).ShouldNotBeNull("the run still holds it, for the gate that made it");
    }

    [Fact]
    public async Task A_refusal_written_without_a_tool_name_still_applies()
    {
        var agent = new ChatClientAgent(new FakeChatClient());
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        // The shape a session saved before the name was kept.
        session.StateBag.SetValue(Key, new HeldToolRefusal { Gate = nameof(ToolGate.Authorization), Reason = "No orders for you." }, TraconCoreJsonContext.Default.Options);

        var saved = await agent.SerializeSessionAsync(session, cancellationToken: TestContext.Current.CancellationToken);
        var restored = await agent.DeserializeSessionAsync(saved, cancellationToken: TestContext.Current.CancellationToken);

        string? read = null;

        await InRunAsync(new ToolCallGateLedger(), restored, () =>
        {
            ToolGateRefusals.Claim(Call, Tool);
            read = ToolGateRefusals.Take(Call, Tool, ToolGate.Authorization);
        });

        read.ShouldBe("No orders for you.");
    }

    [Theory]
    [InlineData(Tool)]
    [InlineData(null)]
    public async Task An_allowed_call_that_reuses_the_identity_ends_the_session_copy_of_the_same_tools_refusal(string? heldFor)
    {
        // A refusal saved before the tool's name was kept (null) is the same tool's for every reader, so it goes as well.
        var session = await SessionHoldingAsync(new HeldToolRefusal { Gate = nameof(ToolGate.Authorization), Reason = "No orders for you.", ToolName = heldFor });

        await InRunAsync(new ToolCallGateLedger(), session, () => ToolGateRefusals.Release(session, Call, Tool));

        session.StateBag.TryGetValue<HeldToolRefusal>(Key, out _, TraconCoreJsonContext.Default.Options).ShouldBeFalse();
        ToolGateRefusals.IsHeld(session, Call, Tool).ShouldBeFalse("the allowed call's request is not answered by the old refusal");
    }

    [Fact]
    public async Task An_allowed_call_leaves_the_refusal_of_another_tool_under_the_identity_to_the_chain()
    {
        var session = await SessionHoldingAsync(new HeldToolRefusal { Gate = nameof(ToolGate.Authorization), Reason = "No orders for you.", ToolName = OtherTool });

        await InRunAsync(new ToolCallGateLedger(), session, () => ToolGateRefusals.Release(session, Call, Tool));

        session.StateBag.TryGetValue<HeldToolRefusal>(Key, out var left, TraconCoreJsonContext.Default.Options).ShouldBeTrue();
        left.ShouldNotBeNull().ToolName.ShouldBe(OtherTool);
    }

    [Fact]
    public async Task A_refusal_the_run_holds_for_the_identity_keeps_the_session_copy_and_the_ledger()
    {
        // A refusal in this run's ledger belongs to a call of this run, and the chain has to read it.
        var agent = new ChatClientAgent(new FakeChatClient());
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var ledger = new ToolCallGateLedger();

        await InRunAsync(ledger, session, () =>
        {
            ToolGateRefusals.Hold(session, Call, Tool, ToolGate.Authorization, "No orders for you.");
            ToolGateRefusals.Release(session, Call, Tool);
        });

        ledger.Peek(Call).ShouldNotBeNull().Reason.ShouldBe("No orders for you.");
        ToolGateRefusals.IsHeld(session, Call, Tool).ShouldBeTrue();
    }

    [Fact]
    public async Task An_empty_identity_releases_nothing()
    {
        // A record under the key an empty identity would make: without the guard the release would find it and remove it.
        const string EmptyKey = "Tracon.ToolGate.Refusal:";
        var agent = new ChatClientAgent(new FakeChatClient());
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        session.StateBag.SetValue(EmptyKey, new HeldToolRefusal { Gate = nameof(ToolGate.Authorization), Reason = "No orders for you.", ToolName = Tool }, TraconCoreJsonContext.Default.Options);

        ToolGateRefusals.Release(session, string.Empty, Tool);

        session.StateBag.TryGetValue<HeldToolRefusal>(EmptyKey, out _, TraconCoreJsonContext.Default.Options).ShouldBeTrue();
    }

    /// <summary>A session that holds <paramref name="held"/> for <see cref="Call"/>, as one saved by an earlier run.</summary>
    private static async Task<AgentSession> SessionHoldingAsync(HeldToolRefusal held)
    {
        var agent = new ChatClientAgent(new FakeChatClient());
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        session.StateBag.SetValue(Key, held, TraconCoreJsonContext.Default.Options);

        return session;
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
