using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon.Core.UnitTests.Evaluation;

/// <summary>
/// The built-in checks that read a conversation's content - <c>toolCalled</c>, <c>toolCallsPresent</c>,
/// <c>hasImageContent</c> and <c>toolCallArgsMatch</c> - read only the response of the turn they judge.
/// </summary>
/// <remarks>
/// MAF's own checks read the whole conversation, and a turn's conversation carries every earlier turn: a tool called in
/// turn one would satisfy turn three. On the single-turn item of a case the two must answer exactly the same.
/// </remarks>
public sealed class EvalTurnCheckTests
{
    private static readonly EvalCheckRegistry Registry = new([]);

    public static TheoryData<string> SingleTurnResponses =>
        ["nothing", "one-call", "two-calls", "call-and-image", "image-uri", "call-twice-other-case"];

    [Theory]
    [MemberData(nameof(SingleTurnResponses))]
    public void A_single_turn_item_gets_the_result_MAFs_checks_give(string shape)
    {
        var response = Response(shape);

        (string Tracon, EvalCheck Maf)[] pairs =
        [
            ("""{"kind":"toolCalled","tools":["lookup_order","send_email"]}""", EvalChecks.ToolCalledCheck(ToolCalledMode.All, "lookup_order", "send_email")),
            ("""{"kind":"toolCalled","tools":["lookup_order","send_email"],"mode":"any"}""", EvalChecks.ToolCalledCheck(ToolCalledMode.Any, "lookup_order", "send_email")),
            ("""{"kind":"toolCallsPresent"}""", EvalChecks.ToolCallsPresent()),
            ("""{"kind":"hasImageContent"}""", EvalChecks.HasImageContent()),
        ];

        foreach (var (spec, maf) in pairs)
        {
            var item = new EvalItem("question", "answer", [.. response]);
            EvalTurnResponse.Attach(item, response);

            var expected = maf(new EvalItem("question", "answer", [.. response]));
            var actual = Check(spec)(item);

            actual.ShouldBe(expected, spec);
        }
    }

    [Theory]
    [InlineData("""{"kind":"toolCalled","tools":["lookup_order"]}""")]
    [InlineData("""{"kind":"toolCallsPresent"}""")]
    [InlineData("""{"kind":"hasImageContent"}""")]
    public void A_later_turn_is_judged_on_its_own_response_only(string spec)
    {
        ChatMessage[] earlier =
        [
            new(ChatRole.User, "first"),
            .. Response("call-and-image"),
            new(ChatRole.User, "second"),
        ];
        ChatMessage[] response = [new(ChatRole.Assistant, "nothing to look up")];

        var item = TurnItem(earlier, response);

        Check(spec)(item).Passed.ShouldBeFalse(spec);

        // The same conversation judged by MAF's check passes: that is the false pass the Tracon check removes.
        var spec2 = JsonDocument.Parse(spec).RootElement.GetProperty("kind").GetString();
        var maf = spec2 switch
        {
            "toolCalled" => EvalChecks.ToolCalledCheck("lookup_order"),
            "toolCallsPresent" => EvalChecks.ToolCallsPresent(),
            _ => EvalChecks.HasImageContent(),
        };
        maf(item).Passed.ShouldBeTrue();
    }

    [Fact]
    public void Expected_arguments_are_matched_against_the_turns_own_calls_only()
    {
        ChatMessage[] earlier = [new(ChatRole.User, "first"), .. Response("one-call"), new(ChatRole.User, "second")];
        ChatMessage[] response = [new(ChatRole.Assistant, "done")];

        var item = TurnItem(earlier, response);
        ToolCallArgumentsCheck.Attach(item, [new EvalExpectedToolCall { Name = "lookup_order" }]);

        var result = Check("""{"kind":"toolCallArgsMatch"}""")(item);

        result.Passed.ShouldBeFalse();
        result.Reason.ShouldContain("lookup_order: not called");
    }

    [Fact]
    public void A_user_message_inside_the_response_does_not_hide_the_calls_before_it()
    {
        // A looping agent answers with its injected feedback as user messages between its iterations.
        ChatMessage[] response =
        [
            .. Response("one-call"),
            new(ChatRole.User, "## Feedback\nTry again."),
            new(ChatRole.Assistant, "final"),
        ];

        var single = new EvalItem("question", "final", [.. response]);
        EvalTurnResponse.Attach(single, response);
        var later = TurnItem([new(ChatRole.User, "first"), new(ChatRole.Assistant, "one"), new(ChatRole.User, "second")], response);

        foreach (var item in new[] { single, later })
        {
            Check("""{"kind":"toolCalled","tools":["lookup_order"]}""")(item).Passed.ShouldBeTrue();
        }

        // A consumer's own evaluator splits a later turn at the turn's boundary, not at the injected message.
        later.Split().ResponseMessages.ShouldBe(response);
        later.Split().QueryMessages.Count.ShouldBe(3);
    }

    [Fact]
    public void An_item_without_the_turns_response_is_split_at_its_last_user_message()
    {
        // An item a consumer's factory copied, without the attachment the run made.
        var item = new EvalItem("second", "done",
        [
            new ChatMessage(ChatRole.User, "first"),
            .. Response("one-call"),
            new ChatMessage(ChatRole.User, "second"),
            new ChatMessage(ChatRole.Assistant, "done"),
        ]);

        Check("""{"kind":"toolCallsPresent"}""")(item).Passed.ShouldBeFalse();
    }

    private static EvalItem TurnItem(ChatMessage[] earlier, ChatMessage[] response)
    {
        var item = new EvalItem("second", response[^1].Text, [.. earlier, .. response]);
        EvalTurnResponse.AttachWithHistory(item, response);

        return item;
    }

    private static EvalCheck Check(string spec)
        => Registry.BuildChecks(JsonDocument.Parse($"[{spec}]").RootElement).ShouldHaveSingleItem();

    private static ChatMessage[] Response(string shape)
    {
        var lookup = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "lookup_order", new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = "A-1" })]);
        var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "shipped")]);
        var email = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "send_email")]);
        var text = new ChatMessage(ChatRole.Assistant, "answer");

        return shape switch
        {
            "nothing" => [text],
            "one-call" => [lookup, result, text],
            "two-calls" => [email, lookup, result, text],
            "call-and-image" => [lookup, result, new ChatMessage(ChatRole.Assistant, [new DataContent(new byte[] { 1, 2 }, "image/png")])],
            "image-uri" => [new ChatMessage(ChatRole.Assistant, [new UriContent("https://example.test/a.png", "image/png")])],
            _ => [lookup, new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c3", "LOOKUP_ORDER")]), result, text],
        };
    }
}
