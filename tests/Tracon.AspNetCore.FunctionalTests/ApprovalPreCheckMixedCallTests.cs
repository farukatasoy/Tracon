using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.MixedCallRig;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A server call that waits for approval and that the tool chain would refuse, asked for in one answer with a client-side
/// call, opens no request and does not stop the turn: the model reads the refusal, asks for the client call again, and the
/// caller gets it as an ordinary call.
/// </summary>
/// <remarks>
/// Held beside <see cref="ClientToolMixedCallApprovalTests"/>, which holds the same answer for a call that passes. The strict
/// server behind the agent answers 400 for a history that holds a call without a result, so a refused call left unanswered
/// next to the withheld client call would fail the turn.
/// </remarks>
public sealed class ApprovalPreCheckMixedCallTests
{
    private static MixedCallRigOptions Refusing(Handler handler)
        => new()
        {
            WithApprovalTool = true,
            Services = services => services.AddSingleton<IToolAuthorizationHandler>(handler),
        };

    private static AgentRunRequest NewMessage() => new() { SessionId = SessionId, Message = "cancel order 7 and open the page" };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_gated_call_next_to_a_client_call_opens_no_request_and_the_client_call_still_reaches_the_caller(bool streaming)
    {
        var handler = new Handler();
        await using var rig = await MixedCallRig.StartAsync(Refusing(handler));
        rig.Server
            .ThenCalls((ApprovalCallId, ApprovalTool, "{}"), (ClientCallId, ClientTool, "{}"))
            .ThenCalls(ClientCallOnly)
            .ThenAnswers("final answer");

        var first = await rig.RunAsync(NewMessage(), streaming);

        first.Status.ShouldBe(HttpStatusCode.OK, first.Body);
        first.Contents.ShouldNotContain(static content => content.StartsWith("toolApprovalRequest(", StringComparison.Ordinal), "a call that cannot run asks nobody");
        first.Contents.ShouldContain($"functionCall({ClientCallId}:{ClientTool})", StringComparer.Ordinal);
        rig.Probe.ApprovalRuns.ShouldBe(0, "the refused call never ran");
        handler.Calls.ShouldBe(1, "the refused call is asked once");

        var second = await rig.RunAsync(
            new AgentRunRequest { SessionId = SessionId, ToolResults = [new ClientToolResult { CallId = ClientCallId, Result = "page-title" }] },
            streaming);

        second.Status.ShouldBe(HttpStatusCode.OK, second.Body);
        second.Text.ShouldBe("final answer");
        rig.Probe.ApprovalRuns.ShouldBe(0);
        rig.Server.Rejections.ShouldBeEmpty("a call without a result reached the provider");
    }

    /// <summary>Refuses the approval tool on its first question and would allow it on every later one.</summary>
    private sealed class Handler : IToolAuthorizationHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(
                string.Equals(request.ToolName, ApprovalTool, StringComparison.Ordinal) && Interlocked.Increment(ref _calls) == 1
                    ? ToolAuthorizationResult.Deny("Not authorized to cancel orders.")
                    : ToolAuthorizationResult.Allow());
    }
}
