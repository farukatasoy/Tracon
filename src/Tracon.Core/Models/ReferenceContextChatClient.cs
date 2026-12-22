using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Adds a message of reference material to every model call of an agent, under its tool-call loop, so that nothing above
/// keeps it: not the conversation history, not a compaction index or summary, not the saved session.
/// </summary>
/// <remarks>
/// <para>
/// The harness compacts above the whole model pipeline and tells a new turn from the last one by the last message it saw.
/// A message added above it, the same on every turn, made it send an earlier turn again, and it was stored, summarized
/// and saved with the session.
/// </para>
/// <para>
/// The message is read from its source on each call and goes into a copy of the request: the caller's list is not changed,
/// so no call of the tool loop carries it twice. It stands before the latest question of the request, and at the end when
/// the request holds none. It carries the context provider source, so the content guards below read it as a document.
/// </para>
/// </remarks>
/// <param name="read">Reads the reference material; <see langword="null"/> adds nothing.</param>
/// <param name="sourceId">The source the run's context record counts the message under.</param>
/// <param name="inner">The client below.</param>
internal sealed class ReferenceContextChatClient(
    Func<CancellationToken, ValueTask<ChatMessage?>> read,
    string sourceId,
    IChatClient inner) : DelegatingChatClient(inner)
{
    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = await ComposeAsync(messages, cancellationToken).ConfigureAwait(false);

        return await base.GetResponseAsync(request, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = await ComposeAsync(messages, cancellationToken).ConfigureAwait(false);

        await foreach (var update in base.GetStreamingResponseAsync(request, options, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private async ValueTask<IEnumerable<ChatMessage>> ComposeAsync(
        IEnumerable<ChatMessage> messages,
        CancellationToken cancellationToken)
    {
        if (await read(cancellationToken).ConfigureAwait(false) is not { } reference)
        {
            return messages;
        }

        List<ChatMessage> request = [.. messages];
        var question = request.FindLastIndex(IsQuestion);

        request.Insert(
            question < 0 ? request.Count : question,
            reference.WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, sourceId));

        return request;
    }

    // A message someone asked something with: not reference material, and not the answer to a tool call.
    private static bool IsQuestion(ChatMessage message)
        => message.Role == ChatRole.User
            && !GuardInputMarks.IsRetrievedContext(message)
            && !message.Contents.Any(static content => content is FunctionResultContent or ToolApprovalResponseContent);
}
