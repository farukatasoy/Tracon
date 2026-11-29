using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.AgentStepHost;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.ToolApprovalWorkflowHost;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A workflow step whose agent calls a tool that needs approval, and the tool chain would refuse the call, does not stop
/// the workflow with a request: nobody can answer a question whose answer changes nothing, and the workflow goes on
/// with the refusal the model read.
/// </summary>
/// <remarks>
/// Both ways into a host that turns an approval into a workflow request, as <see cref="WorkflowToolApprovalTests"/>
/// holds for a call that passes: a stored chain of agents and a graph built in code.
/// </remarks>
public sealed class WorkflowToolApprovalPreCheckTests
{
    private const string Refusal = "Not authorized to cancel orders.";

    [Theory]
    [InlineData(StoredApproval)]
    [InlineData(CodeApproval)]
    public async Task A_refused_call_does_not_stop_the_workflow_with_a_request(string workflow)
    {
        var calls = new int[1];
        var provider = PricedProvider().CallsTool(Tool, new { orderId = "ORD-7" }).EchoesLastToolResult();

        await using var host = await ToolApprovalWorkflowHost.StartAsync(
            provider,
            calls,
            static services => services.AddSingleton<IToolAuthorizationHandler>(new RefusingHandler()));

        var run = await RunToApprovalAsync(host, workflow);

        run.Run.Status.ShouldBe(RunStatus.Completed, run.Run.Error?.Message);
        run.Requests.ShouldBeEmpty("the workflow did not wait for an answer");
        calls[0].ShouldBe(0, "the refused call did not run");

        provider.Requests[^1].Messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>()
            .Select(static result => result.Result?.ToString())
            .ShouldBe([Refusal]);

        (await StepRowsAsync(host, run.Run.Id)).ShouldHaveSingleItem().Status.ShouldNotBe(RunStatus.AwaitingApproval);
    }

    [Theory]
    [InlineData(StoredApproval)]
    [InlineData(CodeApproval)]
    public async Task A_call_that_passes_still_waits_for_an_answer(string workflow)
    {
        var calls = new int[1];

        await using var host = await ToolApprovalWorkflowHost.StartAsync(
            PricedProvider().CallsTool(Tool, new { orderId = "ORD-7" }).EchoesLastToolResult(),
            calls,
            static services => services.AddSingleton<IToolAuthorizationHandler>(new AllowAllToolAuthorizationHandler()));

        var run = await RunToApprovalAsync(host, workflow);

        run.Run.Status.ShouldBe(RunStatus.AwaitingInput, run.Run.Error?.Message);
        run.Form.ShouldBe("ToolApproval");
        calls[0].ShouldBe(0);
    }

    private sealed class RefusingHandler : IToolAuthorizationHandler
    {
        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolAuthorizationResult.Deny(Refusal));
    }
}
