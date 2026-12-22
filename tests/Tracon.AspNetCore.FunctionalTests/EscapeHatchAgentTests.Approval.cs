using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>The framework's "always approve" answer, given by the consumer's code to an approval request.</summary>
public sealed partial class EscapeHatchAgentTests
{
    /// <summary>
    /// Every catalog agent runs inside the framework's approval agent, which reads this answer: the call runs, the run
    /// completes, and the framework writes the rule into the session. Later calls of that session run without a request.
    /// Tracon's own approval rules get nothing, and another session asks again.
    /// </summary>
    [Fact]
    public async Task An_always_approve_answer_runs_the_call_and_approves_the_tool_for_that_session_only()
    {
        var refunds = 0;
        var model = new FakeModelProvider(ProviderName)
            .CallsTool("refund")
            .RespondsWith("refunded")
            .CallsTool("refund")
            .RespondsWith("refunded again")
            .CallsTool("refund");

        await using var host = await StartAsync(
            model,
            builder => builder
                .AddTool(
                    (Func<string>)(() =>
                    {
                        Interlocked.Increment(ref refunds);
                        return "done";
                    }),
                    name: "refund",
                    configure: static options => options.RequiresApproval = true)
                .AddAgent(Definition() with { ToolNames = ["refund"] }));

        var agent = await ResolveAsync(host, AgentName);
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        var asked = await agent.RunAsync("Refund order 7.", session, cancellationToken: TestContext.Current.CancellationToken);
        var request = ApprovalRequests(asked).ShouldHaveSingleItem();
        refunds.ShouldBe(0);

        // MAAI001: the answer type is marked for evaluation only; it is the recipe under test.
#pragma warning disable MAAI001
        var answer = new ChatMessage(ChatRole.User, [request.CreateAlwaysApproveToolResponse()]);
#pragma warning restore MAAI001
        var answered = await agent.RunAsync(answer, session, cancellationToken: TestContext.Current.CancellationToken);

        answered.Text.ShouldBe("refunded");
        refunds.ShouldBe(1);

        var again = await agent.RunAsync("Refund order 8.", session, cancellationToken: TestContext.Current.CancellationToken);

        ApprovalRequests(again).ShouldBeEmpty();
        again.Text.ShouldBe("refunded again");
        refunds.ShouldBe(2);

        var other = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        var askedAgain = await agent.RunAsync("Refund order 9.", other, cancellationToken: TestContext.Current.CancellationToken);

        ApprovalRequests(askedAgain).ShouldHaveSingleItem();
        refunds.ShouldBe(2);

        var rules = await host.Services.GetRequiredService<IToolApprovalRuleStore>()
            .ListAsync("default", TestContext.Current.CancellationToken);
        rules.ShouldBeEmpty();

        var runs = await RunsAsync(host);
        runs.Count(static run => run.Status == RunStatus.AwaitingApproval).ShouldBe(2);
        runs.Count(static run => run.Status == RunStatus.Completed).ShouldBe(2);
        runs.Count.ShouldBe(4);
    }

    private static List<ToolApprovalRequestContent> ApprovalRequests(AgentResponse response)
        => [.. response.Messages.SelectMany(static m => m.Contents).OfType<ToolApprovalRequestContent>()];
}
