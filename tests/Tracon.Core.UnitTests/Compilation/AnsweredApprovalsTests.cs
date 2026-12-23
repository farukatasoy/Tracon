using Microsoft.Extensions.AI;

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// An approval request that is already answered by a tool
/// result becomes the call it asked about, and nothing else changes. The
/// end-to-end proofs are <c>HarnessApprovalContinuationTests</c> and
/// <c>CompactedConversationTests</c>.
/// </summary>
public sealed class AnsweredApprovalsTests
{
    private static readonly FunctionCallContent Call = new("call-1", "cancel_order");

    [Fact]
    public void A_request_whose_call_is_there_too_is_removed_and_the_history_is_not_modified()
    {
        var request = new ToolApprovalRequestContent("request-1", Call);
        var history = new ChatMessage(ChatRole.Assistant, [new TextContent("Asking."), request]);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Cancel it."),
            history,
            new(ChatRole.Assistant, [Call]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "canceled")]),
        };

        var cleaned = AnsweredApprovals.AsCalls(messages).ToList();

        cleaned.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().ShouldBeEmpty();
        cleaned[1].Text.ShouldBe("Asking.");
        history.Contents.ShouldContain(request);
    }

    [Fact]
    public void A_request_whose_call_has_only_a_result_becomes_the_call()
    {
        var request = new ToolApprovalRequestContent("request-1", Call);
        var history = new ChatMessage(ChatRole.Assistant, [new TextContent("Asking."), request]);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Cancel it."),
            history,
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "canceled")]),
        };

        var cleaned = AnsweredApprovals.AsCalls(messages).ToList();

        cleaned.Count.ShouldBe(3);
        cleaned[1].Contents.ShouldBe([history.Contents[0], Call]);
        history.Contents.ShouldBe([history.Contents[0], request]);
    }

    [Fact]
    public void A_message_left_empty_is_dropped()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [Call]),
            new(ChatRole.Assistant, [new ToolApprovalRequestContent("request-1", Call)]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "canceled")]),
        };

        var cleaned = AnsweredApprovals.AsCalls(messages).ToList();

        cleaned.ShouldBe([messages[0], messages[2]]);
    }

    [Fact]
    public void A_pending_request_or_one_with_its_response_is_left_alone()
    {
        var pending = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [new ToolApprovalRequestContent("request-1", Call)]),
        };

        var request = new ToolApprovalRequestContent("request-1", Call);
        var answered = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [request]),
            new(ChatRole.User, [request.CreateResponse(approved: true)]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "canceled")]),
        };

        AnsweredApprovals.AsCalls(pending).ShouldBeSameAs(pending);
        AnsweredApprovals.AsCalls(answered).ShouldBeSameAs(answered);
    }

    [Fact]
    public void A_request_and_its_response_are_settled_together_when_asked_and_a_pending_pair_stays()
    {
        var other = new FunctionCallContent("call-2", "cancel_order");
        var first = new ToolApprovalRequestContent("request-1", Call);
        var second = new ToolApprovalRequestContent("request-2", other);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [first]),
            new(ChatRole.User, [first.CreateResponse(approved: true)]),
            new(ChatRole.Assistant, [Call]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "canceled")]),
            new(ChatRole.Assistant, [second]),
            new(ChatRole.User, [second.CreateResponse(approved: true)]),
        };

        AnsweredApprovals.AsCalls(messages, withResponses: true).ShouldBe([messages[2], messages[3], messages[4], messages[5]]);
    }
}
