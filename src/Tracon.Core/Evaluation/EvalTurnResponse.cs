using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The response messages of the turn an <see cref="EvalItem"/> judges: what the content checks read.
/// </summary>
/// <remarks>
/// <para>
/// The item of a later turn carries the whole conversation through that turn, so a check that read
/// <see cref="EvalItem.Conversation"/> would let a tool called in turn one satisfy turn three. MAF's
/// own <c>toolCalled</c>, <c>toolCallsPresent</c>, <c>toolCallArgsMatch</c> and <c>hasImageContent</c>
/// checks read all of it.
/// </para>
/// <para>
/// The run attaches the exact response messages to each item. Splitting the conversation at its last
/// user message is not enough: a looping agent returns its injected feedback as user messages between
/// its iterations, and the split would drop every iteration but the last.
/// </para>
/// </remarks>
internal static class EvalTurnResponse
{
    // The evaluator hands the SAME EvalItem instance to every check (MAF's LocalEvaluator passes the
    // item it was given), so the entry is there when a check runs and goes away with the item.
    private static readonly ConditionalWeakTable<EvalItem, IReadOnlyList<ChatMessage>> Attached = new();

    /// <summary>Records the response of an item whose conversation is that response alone (a single-turn case).</summary>
    /// <param name="item">The item.</param>
    /// <param name="response">The response messages.</param>
    public static void Attach(EvalItem item, IReadOnlyList<ChatMessage> response)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(response);

        Attached.AddOrUpdate(item, response);
    }

    /// <summary>
    /// Records the response of a turn of a multi-turn case, whose conversation is the messages sent followed
    /// by <paramref name="response"/>, and splits the item at that boundary.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="response">The response messages, the last messages of the item's conversation.</param>
    public static void AttachWithHistory(EvalItem item, IReadOnlyList<ChatMessage> response)
    {
        Attach(item, response);

        // A consumer's own evaluator splits the item too, so the boundary is stated on the item itself.
        item.Splitter = new TurnBoundary(response.Count);
    }

    /// <summary>The response messages of <paramref name="item"/>'s turn.</summary>
    /// <param name="item">The item.</param>
    /// <returns>
    /// The attached response; for an item without one - a copy a consumer's factory made - what
    /// <see cref="EvalItem.Split"/> answers.
    /// </returns>
    public static IReadOnlyList<ChatMessage> Of(EvalItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        return Attached.TryGetValue(item, out var response) ? response : item.Split().ResponseMessages;
    }

    private sealed class TurnBoundary(int responseCount) : IConversationSplitter
    {
        public (IReadOnlyList<ChatMessage> QueryMessages, IReadOnlyList<ChatMessage> ResponseMessages) Split(
            IReadOnlyList<ChatMessage> conversation)
        {
            ArgumentNullException.ThrowIfNull(conversation);

            var boundary = Math.Max(conversation.Count - responseCount, 0);

            return (conversation.Take(boundary).ToList(), conversation.Skip(boundary).ToList());
        }
    }
}
