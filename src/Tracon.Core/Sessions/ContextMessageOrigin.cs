using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Remembers which stored messages a context provider added, so a surface that gives a conversation back to a browser can
/// leave them out.
/// </summary>
/// <remarks>
/// <para>
/// The history keeps what the model was asked, a memory or a search result a context provider added among it. A read gives
/// every message the <c>ChatHistory</c> source, so the origin would be lost. The mark is a property of the message itself and
/// travels with it into any history provider that keeps the message's properties. A message its source provides again on
/// every turn is the exception: it is not kept at all (<see cref="TurnOnly"/>).
/// </para>
/// </remarks>
internal static class ContextMessageOrigin
{
    /// <summary>
    /// The <see cref="ChatMessage.AdditionalProperties"/> key of a message a context provider added: reference material the
    /// agent retrieved, whatever role carries it. It is the content guards' mark: a message carries it once.
    /// </summary>
    public const string Property = GuardInputMarks.RetrievedContextProperty;

    /// <summary>
    /// The key of a message its source provides again on every turn, so the conversation does not keep it
    /// (<see cref="TurnOnly"/>).
    /// </summary>
    public const string TurnOnlyProperty = "tracon.turnOnlyContext";

    /// <summary>
    /// Keeps the messages a context provider added out of the history, and before the latest question of the request.
    /// </summary>
    /// <remarks>
    /// <para>
    /// They carry the framework's history source, which a history provider with the framework's default filter does not
    /// store, whether it is Tracon's, the framework's own or the application's.
    /// </para>
    /// <para>
    /// The framework appends what a context provider adds after the turn's input. There a message that is the same on
    /// every turn would end every request alike: the harness's in-loop compaction reads that as "nothing new" and sends
    /// the previous turn again, and the framework's approval handling places an answer after the last history message.
    /// Before the latest question the request still ends with what is new, and a tool call is not separated from its
    /// result.
    /// </para>
    /// </remarks>
    /// <param name="given">The messages the context provider was handed.</param>
    /// <param name="result">What it returned; its added messages are replaced with stamped copies and moved.</param>
    /// <returns><paramref name="result"/>.</returns>
    public static AIContext TurnOnly(IReadOnlyCollection<ChatMessage> given, AIContext result)
    {
        ArgumentNullException.ThrowIfNull(given);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Messages is null)
        {
            return result;
        }

        var known = new HashSet<ChatMessage>(given, ReferenceEqualityComparer.Instance);
        var messages = new List<ChatMessage>();
        var added = new List<ChatMessage>();

        foreach (var message in result.Messages)
        {
            if (known.Contains(message))
            {
                messages.Add(message);
                continue;
            }

            var stamped = message.WithAgentRequestMessageSource(
                AgentRequestMessageSourceType.ChatHistory, message.GetAgentRequestMessageSourceId());
            (stamped.AdditionalProperties ??= [])[TurnOnlyProperty] = true;
            added.Add(stamped);
        }

        var question = messages.FindLastIndex(IsQuestion);
        messages.InsertRange(question < 0 ? messages.Count : question, added);
        result.Messages = messages;

        return result;
    }

    // A message someone asked something with: not reference material, and not the answer to a tool call.
    private static bool IsQuestion(ChatMessage message)
        => message.Role == ChatRole.User
            && !GuardInputMarks.IsRetrievedContext(message)
            && !message.Contents.Any(static content => content is FunctionResultContent or ToolApprovalResponseContent);

    /// <summary>
    /// The source a message of a model request is counted under: a turn-only message is retrieved context, whatever stamp
    /// keeps it out of the history.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <returns>The source type.</returns>
    public static AgentRequestMessageSourceType SourceOf(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        return message.AdditionalProperties?.ContainsKey(TurnOnlyProperty) == true
            ? AgentRequestMessageSourceType.AIContextProvider
            : message.GetAgentRequestMessageSourceType();
    }

    /// <summary>Marks a message when a context provider added it.</summary>
    /// <param name="message">The message.</param>
    /// <returns>The same message.</returns>
    public static ChatMessage Mark(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Written once: the model pipeline passes the same message on every call of the tool-call loop.
        if (message.AdditionalProperties?.ContainsKey(Property) != true && HasContextProviderSource(message))
        {
            (message.AdditionalProperties ??= [])[Property] = true;
        }

        return message;
    }

    /// <summary>
    /// The filter a history provider stores a turn's request messages through: the framework's default (no message read back
    /// from the history), and the mark.
    /// </summary>
    /// <param name="messages">The request messages of the turn.</param>
    /// <returns>The messages to store.</returns>
    public static IEnumerable<ChatMessage> Stored(IEnumerable<ChatMessage> messages)
        => messages
            .Where(static message => message.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.ChatHistory)
            .Select(Mark);

    /// <summary>Tells whether a context provider added a message.</summary>
    /// <param name="message">The message, as read from the history.</param>
    /// <returns><see langword="true"/> when one did.</returns>
    public static bool IsContextMessage(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // A read back from a store gives a JsonElement; the key alone is the mark.
        return message.AdditionalProperties?.ContainsKey(Property) == true || HasContextProviderSource(message);
    }

    // The framework reads the source only as its own type; a row read back from JSON holds it as an element, so a row
    // written before the mark existed is recognized from the element.
    private static bool HasContextProviderSource(ChatMessage message)
    {
        if (message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.AIContextProvider)
        {
            return true;
        }

        return message.AdditionalProperties?.TryGetValue(AgentRequestMessageSourceAttribution.AdditionalPropertiesKey, out var value) == true
            && value is JsonElement { ValueKind: JsonValueKind.Object } attribution
            && attribution.EnumerateObject().Any(static property =>
                string.Equals(property.Name, "sourceType", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Object
                && property.Value.EnumerateObject().Any(static member =>
                    member.Value.ValueKind == JsonValueKind.String
                    && member.Value.ValueEquals(AgentRequestMessageSourceType.AIContextProvider.Value)));
    }
}
