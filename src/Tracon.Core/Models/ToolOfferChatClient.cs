using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Sits right above the tool-call loop and tells the run which tools the model is offered, so that a call to an
/// approval-required tool can be checked before anyone is asked to approve it.
/// </summary>
/// <remarks>
/// <para>
/// It changes nothing: the request, the options and the answer pass through as they are. It only writes the request's
/// tool list to the run's <see cref="ToolCallGateLedger"/>. Above the loop, because the loop is what turns a call into an
/// approval request, and the list it receives is the whole list, whichever provider of the agent added a tool to it.
/// </para>
/// <para>
/// A call made outside a run (no scope) writes nothing, and the pre-check then leaves every request as it was.
/// </para>
/// </remarks>
/// <param name="innerClient">The client below, the one that carries the tool-call loop.</param>
internal sealed class ToolOfferChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        TraconRunContext.Current?.ToolCallGates?.Record(options?.Tools, cancellationToken);

        return base.GetResponseAsync(messages, options, cancellationToken);
    }

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        TraconRunContext.Current?.ToolCallGates?.Record(options?.Tools, cancellationToken);

        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }
}
