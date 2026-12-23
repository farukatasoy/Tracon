using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Puts the turn documents of the running run (<see cref="TurnDocuments"/>) into each turn of the agent's own, and marks the
/// messages a context provider added before the history stores them (<see cref="ContextMessageOrigin"/>) and the files of the
/// turn a later call reads from the history (<see cref="TurnFiles"/>).
/// </summary>
/// <remarks>
/// <para>
/// The ring sits above the whole pipeline, so the tool-call loop, the fallback chain, the message source recorder, the
/// extension rings, the budget, the cache, telemetry and the content guard all see the request the model is really asked.
/// </para>
/// <para>
/// A turn of the agent is a call through the agent's own client that carries this turn's input or the stored conversation.
/// A call another part of the run makes (a context provider, a content guard, a response validator, a loop evaluator, the
/// context summarizer, a tool) goes through another client or carries neither, and gets no document.
/// </para>
/// </remarks>
internal sealed class TurnDocumentChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetResponseAsync(Compose(messages), options, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Composed when called, which the tool-call loop does inside the run's own step.</remarks>
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(Compose(messages), options, cancellationToken);

    private IEnumerable<ChatMessage> Compose(IEnumerable<ChatMessage> messages)
    {
        if (TraconRunContext.Current?.SideChannelFallback is not null)
        {
            return messages;
        }

        var request = messages as IReadOnlyList<ChatMessage> ?? [.. messages];

        // Indexed: every model call passes here, and an enumerator would be an allocation on each.
        for (var index = 0; index < request.Count; index++)
        {
            ContextMessageOrigin.Mark(request[index]);
        }

        if (TraconRunContext.Current?.TurnDocuments is not { } frame
            || !ReferenceEquals(this, frame.Ring)
            || !ReferenceEquals(FunctionInvokingChatClient.CurrentContext, frame.Caller)
            || !IsTurn(request, frame))
        {
            return TurnFiles.Mark(request, TraconRunContext.Current?.TurnFiles);
        }

        var at = IndexOf(request, frame.Anchor);
        var composed = new List<ChatMessage>(request.Count + frame.Documents.Count);

        composed.AddRange(request.Take(at));
        composed.AddRange(frame.Documents);
        composed.AddRange(request.Skip(at));

        return TurnFiles.Mark(composed, TraconRunContext.Current?.TurnFiles);
    }

    /// <summary>
    /// Tells whether a request is a turn of the conversation: it carries a message of this turn's input, or one read from
    /// the history (a loop's next iteration and a repair carry the turn's earlier messages that way).
    /// </summary>
    private static bool IsTurn(IReadOnlyList<ChatMessage> request, TurnDocumentFrame frame)
    {
        for (var index = request.Count - 1; index >= 0; index--)
        {
            var message = request[index];

            if (message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.ChatHistory)
            {
                return true;
            }

            for (var input = 0; input < frame.Input.Count; input++)
            {
                if (ReferenceEquals(message, frame.Input[input]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Where the documents go: before the message they preceded in the input, at the end when they came last (a turn that
    /// answers a pending call), and before the last user text when that message is no longer in the request.
    /// </summary>
    private static int IndexOf(IReadOnlyList<ChatMessage> request, ChatMessage? anchor)
    {
        if (anchor is null)
        {
            return request.Count;
        }

        for (var index = request.Count - 1; index >= 0; index--)
        {
            if (ReferenceEquals(request[index], anchor))
            {
                return index;
            }
        }

        for (var index = request.Count - 1; index >= 0; index--)
        {
            if (request[index].Role == ChatRole.User
                && request[index].Contents.Any(static content => content is TextContent)
                && !DocumentChannelMessageBuilder.IsDocumentMessage(request[index]))
            {
                return index;
            }
        }

        return request.Count;
    }
}
