using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon.Core.UnitTests.Sessions;

/// <summary>
/// A history read stamps every message as history, so which message a context provider added is kept as a mark of the
/// message itself. A row written before the mark existed carries only the source, which a read back from JSON no longer
/// gives as the framework's own type.
/// </summary>
public sealed class ContextMessageOriginTests
{
    [Fact]
    public void A_context_providers_message_is_marked_and_the_mark_survives_JSON_and_the_history_stamp()
    {
        var message = FromProvider("memory");

        ContextMessageOrigin.Mark(message);

        var read = ReadBack(message).WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory, "history");

        ContextMessageOrigin.IsContextMessage(read).ShouldBeTrue();
    }

    [Fact]
    public void A_stored_message_without_the_mark_is_recognized_from_its_source_read_back_from_JSON()
    {
        var read = ReadBack(FromProvider("memory"));

        // The framework no longer reads it: the value came back as an element.
        read.GetAgentRequestMessageSourceType().ShouldBe(AgentRequestMessageSourceType.External);
        ContextMessageOrigin.IsContextMessage(read).ShouldBeTrue();

        ContextMessageOrigin.Mark(read).AdditionalProperties!.ContainsKey(ContextMessageOrigin.Property).ShouldBeTrue();
    }

    [Fact]
    public void A_persons_message_and_a_history_message_are_not_context_messages()
    {
        var person = new ChatMessage(ChatRole.User, "hello");
        var history = ReadBack(new ChatMessage(ChatRole.User, "earlier")
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory, "history"));

        ContextMessageOrigin.IsContextMessage(ContextMessageOrigin.Mark(person)).ShouldBeFalse();
        ContextMessageOrigin.IsContextMessage(ContextMessageOrigin.Mark(history)).ShouldBeFalse();
    }

    [Fact]
    public void The_stored_messages_of_a_turn_leave_the_history_out_and_mark_the_rest()
    {
        ChatMessage[] request =
        [
            new ChatMessage(ChatRole.User, "old").WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory, "history"),
            FromProvider("memory"),
            new(ChatRole.User, "new"),
        ];

        var stored = ContextMessageOrigin.Stored(request).ToList();

        stored.Select(static message => message.Text).ShouldBe(["memory", "new"]);
        ContextMessageOrigin.IsContextMessage(stored[0]).ShouldBeTrue();
        ContextMessageOrigin.IsContextMessage(stored[1]).ShouldBeFalse();
    }

    [Fact]
    public void A_turn_only_message_is_not_stored_and_stands_before_the_latest_question()
    {
        var earlier = new ChatMessage(ChatRole.User, "earlier")
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory, "history");
        ChatMessage[] given = [earlier, new(ChatRole.Assistant, "answer"), new(ChatRole.User, "now")];

        var messages = ContextMessageOrigin
            .TurnOnly(given, new AIContext { Messages = [.. given, FromProvider("resource")] })
            .Messages!.ToList();

        messages.Select(static message => message.Text).ShouldBe(["earlier", "answer", "resource", "now"]);
        messages[2].GetAgentRequestMessageSourceType().ShouldBe(AgentRequestMessageSourceType.ChatHistory);
        ContextMessageOrigin.SourceOf(messages[2]).ShouldBe(AgentRequestMessageSourceType.AIContextProvider);
        ContextMessageOrigin.Stored(messages).Select(static message => message.Text).ShouldBe(["answer", "now"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_turn_only_message_does_not_separate_a_tool_call_from_its_answer(bool approval)
    {
        var call = new FunctionCallContent("call-1", "lookup");
        ChatMessage answer = approval
            ? new(ChatRole.User, [new ToolApprovalRequestContent("request-1", call).CreateResponse(true)])
            : new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")]);
        ChatMessage[] given = [new(ChatRole.User, "question"), new(ChatRole.Assistant, [call]), answer];

        var messages = ContextMessageOrigin
            .TurnOnly(given, new AIContext { Messages = [.. given, FromProvider("resource")] })
            .Messages!.ToList();

        messages[0].Text.ShouldBe("resource");
        messages.Skip(1).ShouldBe(given);
    }

    [Fact]
    public void Without_a_question_a_turn_only_message_goes_last()
    {
        ChatMessage[] given = [new(ChatRole.Assistant, "answer"), FromProvider("retrieved")];

        var messages = ContextMessageOrigin
            .TurnOnly(given, new AIContext { Messages = [.. given, FromProvider("resource")] })
            .Messages!.ToList();

        messages.Select(static message => message.Text).ShouldBe(["answer", "retrieved", "resource"]);
    }

    private static ChatMessage FromProvider(string text)
        => new ChatMessage(ChatRole.User, text)
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "provider");

    private static ChatMessage ReadBack(ChatMessage message)
        => JsonSerializer.Deserialize<ChatMessage>(
            JsonSerializer.Serialize(message, SessionStateJson.Options),
            SessionStateJson.Options)!;
}
