using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Documents that reach the model in one turn and are never part of the conversation: the AG-UI <c>context</c> and
/// <c>state</c> a front end sends with every request.
/// </summary>
/// <remarks>
/// <para>
/// A front end sends its context and its state again with every request, so a copy kept in the history would show the model
/// an outdated screen next to the current one, and the state is never stored on the server. Such a document is therefore
/// not one of the agent's input messages: the run recorder takes it out before the agent sees the input and the model
/// pipeline puts it back right before each model call of the turn (<see cref="TurnDocumentChatClient"/>). No history
/// provider, context provider, compaction index or memory can store what it was never given.
/// </para>
/// <para>
/// The documents travel on the run's scope (<see cref="AgentRunScope.TurnDocuments"/>), so they need a recorded run and a
/// model client built by Tracon's pipeline. Otherwise they stay input messages
/// (<see cref="RunRecordingAgent.CarriesTurnDocuments"/>).
/// </para>
/// </remarks>
internal static class TurnDocuments
{
    /// <summary>The <see cref="ChatMessage.AdditionalProperties"/> key that marks a turn document.</summary>
    public const string RetentionProperty = "tracon.turnDocument";

    /// <summary>A turn document the run's recorded input keeps (the run can be replayed with it).</summary>
    private const string Recorded = "recorded";

    /// <summary>A turn document nothing keeps: the run record holds its name, size and hash alone.</summary>
    private const string Unrecorded = "unrecorded";

    /// <summary>Marks a document message as one that lives for this turn only.</summary>
    /// <param name="message">A document channel message (<see cref="DocumentChannelMessageBuilder"/>).</param>
    /// <param name="recorded">Whether the run's recorded input keeps its content.</param>
    /// <returns>The same message, marked.</returns>
    public static ChatMessage Mark(ChatMessage message, bool recorded)
    {
        ArgumentNullException.ThrowIfNull(message);

        // On the message, not on its content: a content guard that masks a document builds a new content, and the message
        // it clones keeps this mark.
        (message.AdditionalProperties ??= [])[RetentionProperty] = recorded ? Recorded : Unrecorded;

        return message;
    }

    /// <summary>Tells whether a message is a turn document.</summary>
    /// <param name="message">The message.</param>
    /// <returns><see langword="true"/> for a marked message.</returns>
    public static bool IsTurnDocument(ChatMessage message) => Retention(message) is not null;

    /// <summary>Tells whether a message is a turn document whose content nothing may keep.</summary>
    /// <param name="message">The message.</param>
    /// <returns><see langword="true"/> for an unrecorded document.</returns>
    public static bool IsUnrecorded(ChatMessage message) => string.Equals(Retention(message), Unrecorded, StringComparison.Ordinal);

    /// <summary>The input a run records: without the documents nothing may keep.</summary>
    /// <param name="messages">The input of the run.</param>
    /// <returns>The messages to store; the input itself when it has no such document.</returns>
    public static IReadOnlyList<ChatMessage> WithoutUnrecorded(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        for (var index = 0; index < messages.Count; index++)
        {
            if (IsUnrecorded(messages[index]))
            {
                return [.. messages.Where(static message => !IsUnrecorded(message))];
            }
        }

        return messages;
    }

    /// <summary>Splits an input into what the agent takes and what only the model sees.</summary>
    /// <param name="messages">The input of the run.</param>
    /// <returns>
    /// The input without the turn documents, and the documents with their place; the input itself and no frame when it has
    /// none.
    /// </returns>
    public static (IReadOnlyList<ChatMessage> Messages, TurnDocumentFrame? Frame) Split(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Every run passes here and almost none has one: no enumerator for the common case.
        var found = false;

        for (var index = 0; index < messages.Count && !found; index++)
        {
            found = IsTurnDocument(messages[index]);
        }

        if (!found)
        {
            return (messages, null);
        }

        var kept = new List<ChatMessage>(messages.Count);
        var documents = new List<ChatMessage>();
        ChatMessage? anchor = null;

        foreach (var message in messages)
        {
            if (IsTurnDocument(message))
            {
                documents.Add(message);

                continue;
            }

            if (documents.Count > 0)
            {
                anchor ??= message;
            }

            kept.Add(message);
        }

        return (kept, new TurnDocumentFrame(documents, anchor, kept, FunctionInvokingChatClient.CurrentContext));
    }

    private static string? Retention(ChatMessage message)
    {
        // Read after a JSON round trip too: a run's recorded input comes back with a JsonElement.
        if (message.AdditionalProperties is null || !message.AdditionalProperties.TryGetValue(RetentionProperty, out var value))
        {
            return null;
        }

        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        };
    }
}

/// <summary>The turn documents of one run.</summary>
/// <param name="Documents">The document messages, in the order the input carried them.</param>
/// <param name="Anchor">
/// The input message the documents preceded (the user's message of the turn); <see langword="null"/> when they came last.
/// </param>
/// <param name="Input">The messages the agent took as this turn's input.</param>
/// <param name="Caller">
/// The tool call the run itself was started in, if any: a model call a tool of this run makes on its own runs inside a
/// deeper one and does not receive the documents.
/// </param>
/// <param name="Ring">
/// The turn ring of the agent's own model client: a call through another client is not the agent's.
/// </param>
internal sealed record TurnDocumentFrame(
    IReadOnlyList<ChatMessage> Documents,
    ChatMessage? Anchor,
    IReadOnlyList<ChatMessage> Input,
    FunctionInvocationContext? Caller,
    IChatClient? Ring = null);
