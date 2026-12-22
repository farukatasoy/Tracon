using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Tracon;

/// <summary>
/// Keeps the namespace of a function call that a hosted tool search loaded, on a streamed Responses turn.
/// </summary>
/// <remarks>
/// <para>
/// The call of a tool that a tool search loaded comes back with a namespace, and the Responses API refuses the next
/// request of the turn when the call is sent back without it (<c>400</c>, "Missing namespace for function_call").
/// The Microsoft.Extensions.AI adapter sends a call back from the provider's own response item when it has one, and
/// it keeps that item only on a non-streamed answer (measured on Microsoft.Extensions.AI.OpenAI 11.1.0,
/// 2026-12-22, against the real API). This client keeps it on a streamed answer too.
/// </para>
/// <para>
/// Only a request that offers a tool search is touched, and only a call that has no item yet, so an adapter that
/// keeps it on its own makes this a no-op.
/// </para>
/// </remarks>
// OPENAI001 / MEAI001: the streaming update types and HostedToolSearchTool are "for evaluation purposes only". They
// are named in this one file, so a change to them shows here.
#pragma warning disable OPENAI001, MEAI001
internal sealed class OpenAIToolSearchReplayChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var searches = options?.Tools?.Any(static tool => tool is HostedToolSearchTool) is true;

        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken)
            .ConfigureAwait(false))
        {
            if (searches)
            {
                KeepItem(update);
            }

            yield return update;
        }
    }

    private static void KeepItem(ChatResponseUpdate update)
    {
        if (update.RawRepresentation is not StreamingResponseOutputItemDoneUpdate { Item: FunctionCallResponseItem item })
        {
            return;
        }

        foreach (var content in update.Contents)
        {
            if (content is FunctionCallContent { RawRepresentation: null } call
                && string.Equals(call.CallId, item.CallId, StringComparison.Ordinal))
            {
                call.RawRepresentation = item;
            }
        }
    }
}
#pragma warning restore OPENAI001, MEAI001
