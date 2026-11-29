using System.Net;
using System.Runtime.CompilerServices;
using AGUI.Abstractions;
using Microsoft.Extensions.AI;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// A call the tool chain would refuse is not an AG-UI interrupt: the client is never asked to approve it, and the run
/// finishes in the same request with the model's answer to the refusal.
/// </summary>
/// <remarks>
/// An interrupt ends the run and hands the question to a person. For a call that cannot run, that ends a turn that
/// could have gone on and asks for an answer that changes nothing.
/// </remarks>
public sealed class AGUIApprovalPreCheckTests
{
    private const string Refusal = "Not authorized to cancel orders.";

    [Fact]
    public async Task A_call_the_handler_refuses_is_not_an_interrupt_and_the_run_finishes_with_the_model_reading_the_refusal()
    {
        var executions = new StrongBox<int>();
        var handler = new RefusingHandler();
        StrongBox<FakeModelProvider?> model = new();

        await using var host = await AGUITestHost.StartAsync(
            builder => model.Value = TestAgents.AddApprovalTool(builder, executions),
            services => services.AddSingleton<IToolAuthorizationHandler>(handler));

        var response = await host.RunAsync(TestAgents.Approval, AGUIInputs.User("t-refused", "cancel the order", "r1"));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        response.Interrupts.ShouldBeEmpty("a call that cannot run asks nobody");
        response.Finished.Outcome.ShouldBeOfType<RunFinishedSuccessOutcome>();
        response.Text.ShouldContain(Refusal, Case.Sensitive);
        executions.Value.ShouldBe(0);

        model.Value!.Requests[^1].Messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>()
            .Select(static result => result.Result?.ToString())
            .ShouldBe([Refusal]);

        var record = await host.Services.GetRequiredService<IRunStore>().GetRunAsync(response.TraconRunId, TestContext.Current.CancellationToken);

        record!.Status.ShouldBe(RunStatus.Completed, "the run did not end waiting for an answer");
    }

    [Fact]
    public async Task A_call_that_passes_is_still_an_interrupt()
    {
        var executions = new StrongBox<int>();

        await using var host = await AGUITestHost.StartAsync(
            builder => TestAgents.AddApprovalTool(builder, executions),
            services => services.AddSingleton<IToolAuthorizationHandler>(new AllowingHandler()));

        var response = await host.RunAsync(TestAgents.Approval, AGUIInputs.User("t-allowed", "cancel the order", "r1"));

        response.Interrupts.ShouldHaveSingleItem().Reason.ShouldBe(InterruptReasons.ToolCall);
        executions.Value.ShouldBe(0);
    }

    private sealed class RefusingHandler : IToolAuthorizationHandler
    {
        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolAuthorizationResult.Deny(Refusal));
    }

    private sealed class AllowingHandler : IToolAuthorizationHandler
    {
        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolAuthorizationResult.Allow());
    }
}
