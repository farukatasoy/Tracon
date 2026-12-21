using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Sits right above the tool-call loop and runs every tool that an agent extension brought into the request through
/// the tool chain (<see cref="ExtensionToolGovernance"/>).
/// </summary>
/// <remarks>
/// <para>
/// This is the one place that sees the final tool list of a turn: a context provider of the agent, a wrapper's run
/// options, the framework's function middleware and a <see cref="ChatClientSlot.Turn"/> ring have all added or wrapped
/// their tools by now. Below this ring the list goes to <see cref="ToolOfferChatClient"/> and the loop, so the approval
/// pre-check and the loop both see the governed tools.
/// </para>
/// <para>
/// The pipeline of an agent without extensions has no such ring. The caller's <see cref="ChatOptions"/> are never
/// changed: a changed tool list is set on a copy.
/// </para>
/// </remarks>
/// <param name="innerClient">The client below, the one that carries the tool-call loop.</param>
/// <param name="governance">The tool rules of the agent.</param>
internal sealed class ToolGovernanceChatClient(IChatClient innerClient, ExtensionToolGovernance governance)
    : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetResponseAsync(messages, governance.Apply(options), cancellationToken);

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(messages, governance.Apply(options), cancellationToken);
}
