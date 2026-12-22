using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Puts the turn documents of the running run (<see cref="TurnDocuments"/>) into each model request of the turn, and marks
/// the messages a context provider added before the history stores them (<see cref="ContextMessageOrigin"/>).
/// </summary>
/// <remarks>
/// <para>
/// The ring sits under the tool-call loop, so every call of the loop carries the documents, and above the message source
/// recorder, the extension ring, the budget, the cache, telemetry and the content guard: each of them sees the request the
/// model is really asked. A call the run makes outside its own turns (the context summarizer, a loop judge) and a model call
/// a tool makes on its own are not the run's request and get none.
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

    private static IEnumerable<ChatMessage> Compose(IEnumerable<ChatMessage> messages)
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
            || !ReferenceEquals(FunctionInvokingChatClient.CurrentContext, frame.Caller))
        {
            return request;
        }

        var at = IndexOf(request, frame.Anchor);
        var composed = new List<ChatMessage>(request.Count + frame.Documents.Count);

        composed.AddRange(request.Take(at));
        composed.AddRange(frame.Documents);
        composed.AddRange(request.Skip(at));

        return composed;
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
