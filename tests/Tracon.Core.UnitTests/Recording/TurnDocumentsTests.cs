using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>A turn document is taken out of an agent's input and remembers the message it preceded.</summary>
public sealed class TurnDocumentsTests
{
    [Fact]
    public void The_input_without_documents_is_the_input_itself()
    {
        ChatMessage[] input = [new(ChatRole.User, "hi")];

        var (messages, frame) = TurnDocuments.Split(input);

        messages.ShouldBeSameAs(input);
        frame.ShouldBeNull();
    }

    [Fact]
    public void The_documents_leave_the_input_and_keep_their_place()
    {
        var approval = new ChatMessage(ChatRole.User, "approval");
        var user = new ChatMessage(ChatRole.User, "question");
        var context = TurnDocuments.Mark(Document("page"), recorded: true);
        var state = TurnDocuments.Mark(Document("state"), recorded: false);

        var (messages, frame) = TurnDocuments.Split([approval, context, state, user]);

        messages.ShouldBe([approval, user]);
        frame!.Documents.ShouldBe([context, state]);
        frame.Anchor.ShouldBeSameAs(user);
        TurnDocuments.IsUnrecorded(state).ShouldBeTrue();
        TurnDocuments.IsUnrecorded(context).ShouldBeFalse();
    }

    [Fact]
    public void Documents_that_came_last_have_no_anchor()
    {
        var (_, frame) = TurnDocuments.Split([new ChatMessage(ChatRole.Tool, "result"), TurnDocuments.Mark(Document("state"), recorded: false)]);

        frame!.Anchor.ShouldBeNull();
    }

    [Fact]
    public void A_mark_read_back_from_a_stored_run_input_still_counts()
    {
        var message = TurnDocuments.Mark(Document("page"), recorded: true);
        var read = JsonSerializer.Deserialize<ChatMessage>(
            JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions),
            AIJsonUtilities.DefaultOptions)!;

        TurnDocuments.IsTurnDocument(read).ShouldBeTrue();
        TurnDocuments.IsUnrecorded(read).ShouldBeFalse();
    }

    private static ChatMessage Document(string name)
        => DocumentChannelMessageBuilder.Build(new AgentRunDocument { Name = name, Content = "content" });
}
