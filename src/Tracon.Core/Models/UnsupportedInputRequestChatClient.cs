using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Refuses a model answer that asks for input Tracon cannot carry, before anything above the model reads it.
/// </summary>
/// <remarks>
/// <para>
/// It sits outside the whole model pipeline of an agent Tracon builds, so the model fallback, the retry and the
/// circuit breaker never see the refusal, and above it the framework never does: its chat history provider is not
/// given the refused turn, a loop starts no other turn, and the structured response validator judges no answer.
/// </para>
/// <para>
/// Content added above the model client (an agent wrapper, a framework layer) is refused by the run recording.
/// </para>
/// </remarks>
internal sealed class UnsupportedInputRequestChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);

        if (UnsupportedInputRequests.Find(response.Messages) is { } request)
        {
            // Read by the run when no model pipeline counted the call; the pipeline's count wins when there is one.
            TraconRunContext.Current?.ExtraUsage?.Add(response.Usage);
            await RefuseAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            if (UnsupportedInputRequests.Find(update.Contents) is { } request)
            {
                await RefuseAsync(request, cancellationToken).ConfigureAwait(false);
            }

            yield return update;
        }
    }

    private static async ValueTask RefuseAsync(InputRequestContent request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The run's record names the request here: the recording above never receives the content.
        if (TraconRunContext.Current?.Writer is { } writer)
        {
            await writer.AppendReservedAsync(ContentEventPayload.Describe(request), cancellationToken).ConfigureAwait(false);
        }

        UnsupportedInputRequests.Refuse(request, cancellationToken);
    }
}
