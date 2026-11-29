using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon.Core.UnitTests.Approvals;

/// <summary>
/// Pins the three behaviors of the framework that the approval pre-check stands on, measured against the real
/// tool-call loop and the real approval agent (not against a fake of them). A framework upgrade that moves one of
/// them turns the matching test red before a run can ask for an approval it should not.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>The tool-call loop turns a call to an approval-required tool into an approval request <strong>without invoking
/// the function</strong>: no wrapper outside the approval layer of the tool runs for that call.</item>
/// <item>The approval agent has one way to settle a request by rule: <em>approve</em>. A rule returns
/// <see langword="true"/> (let it through) or <see langword="false"/> (ask the caller); there is no verdict that refuses.</item>
/// <item>A refusal that reaches the loop as a rejected approval response is a fixed sentence plus the reason, ending in
/// "must not be retried" — the wrong advice for a call whose arguments the model should correct.</item>
/// </list>
/// </remarks>
public sealed class ApprovalSeamTests
{
    private const string Tool = "cancel_order";

    [Fact]
    public async Task The_loop_asks_for_approval_without_running_the_function_or_the_wrappers_around_it()
    {
        var wrapperRan = false;
        var bodyRan = false;
        var model = new ScriptedModel();
        var agent = AgentOver(model, tool: Approval(new ObservingFunction(Body(() => bodyRan = true), () => wrapperRan = true)));

        var response = await agent.RunAsync("cancel it", await agent.CreateSessionAsync(), cancellationToken: TestContext.Current.CancellationToken);

        var request = response.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().ShouldHaveSingleItem();

        ((FunctionCallContent)request.ToolCall).Name.ShouldBe(Tool);
        wrapperRan.ShouldBeFalse("a wrapper outside the approval layer does not run for a call that waits");
        bodyRan.ShouldBeFalse();
        model.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_rule_can_only_approve_and_an_approved_call_runs_through_every_wrapper_of_the_tool()
    {
        var wrapperRan = false;
        var bodyRan = false;
        var model = new ScriptedModel();
        var approving = new ToolApprovalAgentOptions { AutoApprovalRules = [static _ => new ValueTask<bool>(true)] };
        var agent = new ToolApprovalAgent(
            AgentOver(model, tool: Approval(new ObservingFunction(Body(() => bodyRan = true), () => wrapperRan = true))),
            approving);

        var response = await agent.RunAsync("cancel it", await agent.CreateSessionAsync(), cancellationToken: TestContext.Current.CancellationToken);

        response.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().ShouldBeEmpty();
        wrapperRan.ShouldBeTrue("an approved call goes through the whole chain of the tool, as any call does");
        bodyRan.ShouldBeTrue();
        response.Text.ShouldContain("done: ORD-7 canceled.", Case.Sensitive);
        model.Requests.Count.ShouldBe(2, "one model call for the call, one for the answer after the result: the same count as a call that needs no approval");
    }

    [Fact]
    public async Task A_rule_that_answers_false_hands_the_request_to_the_caller()
    {
        var bodyRan = false;
        var model = new ScriptedModel();
        var abstaining = new ToolApprovalAgentOptions { AutoApprovalRules = [static _ => new ValueTask<bool>(false)] };
        var agent = new ToolApprovalAgent(AgentOver(model, tool: Approval(Body(() => bodyRan = true))), abstaining);

        var response = await agent.RunAsync("cancel it", await agent.CreateSessionAsync(), cancellationToken: TestContext.Current.CancellationToken);

        response.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().ShouldHaveSingleItem();
        bodyRan.ShouldBeFalse();
    }

    [Fact]
    public async Task A_rejected_approval_tells_the_model_the_call_must_not_be_retried_and_appends_the_reason()
    {
        var model = new ScriptedModel();
        var agent = AgentOver(model, tool: Approval(Body(static () => { })));
        var session = await agent.CreateSessionAsync();

        var first = await agent.RunAsync("cancel it", session, cancellationToken: TestContext.Current.CancellationToken);
        var request = first.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().Single();

        await agent.RunAsync(
            new ChatMessage(ChatRole.User, [request.CreateResponse(approved: false, reason: "The order id is not recognized.")]),
            session,
            cancellationToken: TestContext.Current.CancellationToken);

        var results = model.Requests[^1].SelectMany(static message => message.Contents).OfType<FunctionResultContent>().ToList();

        results.ShouldHaveSingleItem().Result?.ToString().ShouldBe(
            "Tool call invocation was rejected by the approver and must not be retried. The order id is not recognized.");
    }

    [Fact]
    public async Task The_streaming_loop_asks_for_approval_the_same_way()
    {
        var wrapperRan = false;
        var model = new ScriptedModel();
        var agent = AgentOver(model, tool: Approval(new ObservingFunction(Body(static () => { }), () => wrapperRan = true)));
        var contents = new List<AIContent>();

        await foreach (var update in agent.RunStreamingAsync("cancel it", await agent.CreateSessionAsync(), cancellationToken: TestContext.Current.CancellationToken))
        {
            contents.AddRange(update.Contents);
        }

        contents.OfType<ToolApprovalRequestContent>().ShouldHaveSingleItem();
        wrapperRan.ShouldBeFalse();
    }

    private static ChatClientAgent AgentOver(ScriptedModel model, AITool tool)
    {
        var client = model.AsBuilder().UseFunctionInvocation().Build();

        return new ChatClientAgent(
            client,
            new ChatClientAgentOptions
            {
                Name = "seam-agent",
                ChatOptions = new ChatOptions { Tools = [tool] },
            });
    }

    private static AIFunction Body(Action ran)
        => AIFunctionFactory.Create(
            (string orderId) =>
            {
                ran();

                return $"{orderId} canceled.";
            },
            Tool,
            "Cancels an order.");

    private static ApprovalRequiredAIFunction Approval(AIFunction inner) => new(inner);

    /// <summary>A function layer standing for a wrapper outside the approval layer of a tool.</summary>
    private sealed class ObservingFunction(AIFunction inner, Action ran) : DelegatingAIFunction(inner)
    {
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            ran();

            return base.InvokeCoreAsync(arguments, cancellationToken);
        }
    }

    /// <summary>The first request is answered with a call to the tool; every later one reads the last tool result back.</summary>
    private sealed class ScriptedModel : IChatClient
    {
        public List<List<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var request = messages.ToList();
            Requests.Add(request);

            var lastResult = request
                .SelectMany(static message => message.Contents)
                .OfType<FunctionResultContent>()
                .LastOrDefault();

            ChatMessage answer = lastResult is null && Requests.Count == 1
                ? new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent("call-1", Tool, new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = "ORD-7" })])
                : new ChatMessage(ChatRole.Assistant, "done: " + lastResult?.Result);

            return Task.FromResult(new ChatResponse(answer));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);

            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // Nothing to release.
        }
    }
}
