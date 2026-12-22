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
/// travels with it into any history provider that keeps the message's properties.
/// </para>
/// </remarks>
internal static class ContextMessageOrigin
{
    /// <summary>
    /// The <see cref="ChatMessage.AdditionalProperties"/> key of a message a context provider added: reference material the
    /// agent retrieved, whatever role carries it. It is the content guards' mark: a message carries it once.
    /// </summary>
    public const string Property = GuardInputMarks.RetrievedContextProperty;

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
