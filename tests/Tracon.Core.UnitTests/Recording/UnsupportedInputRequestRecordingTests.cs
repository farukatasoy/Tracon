using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// What the run recording does with an input request Tracon cannot carry, for an agent whose model client does not
/// refuse it itself: an agent built without Tracon's compiler, or content an extension adds above the model.
/// </summary>
public sealed class UnsupportedInputRequestRecordingTests
{
    [Fact]
    public void Only_the_tool_approval_request_is_carried()
    {
        var approval = new ToolApprovalRequestContent(
            "approval-1", new FunctionCallContent("call-1", "refund_order", new Dictionary<string, object?>(StringComparer.Ordinal)));

        UnsupportedInputRequests.Is(approval).ShouldBeFalse();
        UnsupportedInputRequests.Is(new SurveyRequestContent("survey-1")).ShouldBeTrue();
        UnsupportedInputRequests.Is(new TextContent("survey-1")).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_recorded_agent_fails_a_run_that_asks_for_input(bool streaming)
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var agent = Recorded(store);

        var refusal = await Should.ThrowAsync<TraconInputRequestException>(() => RunAsync(agent, streaming));

        refusal.RequestId.ShouldBe("survey-1");

        var run = (await store.QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull().Type.ShouldBe(TraconInputRequestException.InputRequestUnsupportedErrorType);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_store_that_cannot_take_the_events_still_leaves_the_run_failed(bool streaming)
    {
        var inner = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var store = new FaultyRunStore(inner) { FailEventAppends = true };
        var agent = Recorded(store);

        await Should.ThrowAsync<TraconInputRequestException>(() => RunAsync(agent, streaming));

        var run = (await inner.QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        run.Status.ShouldBe(RunStatus.Failed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_run_still_records_what_its_model_spent(bool streaming)
    {
        // An agent on its own client has no other count: what its answer reported is the run's usage.
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var agent = Recorded(store);

        await Should.ThrowAsync<TraconInputRequestException>(() => RunAsync(agent, streaming));

        var run = (await store.QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        var usage = run.Usage.ShouldNotBeNull();
        usage.InputTokens.ShouldBe(11);
        usage.OutputTokens.ShouldBe(7);
        usage.TotalTokens.ShouldBe(18);
    }

    private static RunRecordingAgent Recorded(IRunStore store)
    {
        var usage = new UsageDetails { InputTokenCount = 11, OutputTokenCount = 7, TotalTokenCount = 18 };
        var client = new FakeChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new SurveyRequestContent("survey-1")])) { Usage = usage },
            [
                new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(usage)]),
                new ChatResponseUpdate(ChatRole.Assistant, [new SurveyRequestContent("survey-1")]),
            ]);

        return TestRunRecording.Agent(
            new ChatClientAgent(client, name: "survey-agent"),
            store,
            new FixedTenantContext(),
            new TraconRunRecordingOptions(),
            NullLogger<RunRecordingAgent>.Instance);
    }

    private static async Task RunAsync(RunRecordingAgent agent, bool streaming)
    {
        if (streaming)
        {
            await foreach (var _ in agent.RunStreamingAsync("hello", cancellationToken: TestContext.Current.CancellationToken))
            {
            }

            return;
        }

        await agent.RunAsync("hello", cancellationToken: TestContext.Current.CancellationToken);
    }

    private sealed class SurveyRequestContent(string requestId) : InputRequestContent(requestId);

    private sealed class FixedTenantContext : ITenantContext
    {
        public string TenantId => "test";
    }
}
