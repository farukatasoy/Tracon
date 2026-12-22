using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The marks Tracon puts on a message so the content guards read it for what it is. The values are kept on the
/// message's own properties: the Agent Framework rewrites the source stamp of a message when history or compaction hands
/// it on, and keeps these.
/// </summary>
internal static class GuardInputMarks
{
    /// <summary>Set on a message a context provider retrieved: reference material, whoever's role carries it.</summary>
    public const string RetrievedContextProperty = "tracon.retrievedContext";

    private const string AuthoredInstructionsProperty = "tracon.authoredInstructions";

    // A string of its own, compared by reference: what arrives over a wire or out of a store is another instance, so
    // no caller can mark its own text as an instruction.
    private static readonly string AuthoredInstructionsToken = new("tracon".AsSpan());

    /// <summary>Marks the messages of <paramref name="result"/> that were not in <paramref name="given"/>.</summary>
    /// <param name="given">The messages a context provider was handed.</param>
    /// <param name="result">What it returned; its added messages are replaced with marked copies.</param>
    /// <returns><paramref name="result"/>.</returns>
    public static AIContext MarkRetrieved(IReadOnlyCollection<ChatMessage> given, AIContext result)
    {
        if (result.Messages is null)
        {
            return result;
        }

        var known = new HashSet<ChatMessage>(given, ReferenceEqualityComparer.Instance);

        result.Messages = result.Messages
            .Select(message => known.Contains(message) ? message : With(message, RetrievedContextProperty, true))
            .ToList();

        return result;
    }

    /// <summary>Whether a message is reference material: what a context provider added.</summary>
    /// <param name="message">The message.</param>
    /// <returns><see langword="true"/> for retrieved context.</returns>
    /// <remarks>
    /// The framework's source stamp answers for a provider of the host's own; a later stamp (history, compaction) replaces
    /// it, so Tracon's own retrieval marks its messages as well.
    /// </remarks>
    public static bool IsRetrievedContext(ChatMessage message)
        => message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.AIContextProvider
            || (message.AdditionalProperties?.TryGetValue(RetrievedContextProperty, out var value) == true
                && value is true or System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.True });

    /// <summary>
    /// Marks the system messages of a model call that Tracon or the framework makes for itself (the summarizer's, the loop
    /// judge's, an evaluator's): their instructions, which the content guards do not read, like an agent's own.
    /// </summary>
    /// <param name="messages">The messages of the call.</param>
    /// <param name="isCallers">Whether a system message came from the caller rather than from the call's author.</param>
    /// <returns>The messages, the author's system messages marked.</returns>
    public static IReadOnlyList<ChatMessage> MarkInstructions(
        IEnumerable<ChatMessage> messages, Func<ChatMessage, bool> isCallers)
        => [.. messages.Select(message => message.Role == ChatRole.System && !isCallers(message)
            ? With(message, AuthoredInstructionsProperty, AuthoredInstructionsToken)
            : message)];

    /// <summary>Whether a message is an instruction <see cref="MarkInstructions"/> marked.</summary>
    /// <param name="message">The message.</param>
    /// <returns><see langword="true"/> for a marked instruction.</returns>
    public static bool IsAuthoredInstruction(ChatMessage message)
        => message.AdditionalProperties?.TryGetValue(AuthoredInstructionsProperty, out var value) == true
            && ReferenceEquals(value, AuthoredInstructionsToken);

    /// <summary>Gets whether <paramref name="key"/> names a mark that only Tracon or the framework may set.</summary>
    /// <param name="key">A property name of a message or a content.</param>
    /// <returns><see langword="true"/> for a reserved name.</returns>
    public static bool IsReservedProperty(string key)
        => key.StartsWith("tracon.", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, AgentRequestMessageSourceAttribution.AdditionalPropertiesKey, StringComparison.Ordinal);

    private static ChatMessage With(ChatMessage message, string property, object value)
    {
        var copy = message.Clone();
        copy.AdditionalProperties = message.AdditionalProperties is { } existing
            ? new AdditionalPropertiesDictionary(existing)
            : [];
        copy.AdditionalProperties[property] = value;

        return copy;
    }
}
