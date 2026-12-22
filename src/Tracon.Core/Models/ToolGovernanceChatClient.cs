using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// A ring that runs every tool an agent extension brought into the request through the tool chain
/// (<see cref="ExtensionToolGovernance"/>).
/// </summary>
/// <remarks>
/// <para>
/// It sits in two places. Above the framework's chat client middleware (<see cref="ToolGovernanceAgent"/>), where a
/// context provider of the agent, a wrapper's run options and a function middleware have added or wrapped their tools,
/// and the framework decides about approvals on what it sees. And inside the model pipeline, right above the tool-call
/// loop and below every <see cref="ChatClientSlot.Turn"/> ring, for what such a ring adds; below it the list goes to
/// <see cref="ToolOfferChatClient"/> and the loop.
/// </para>
/// <para>
/// In the pipeline it also puts what a ring added into the ledger of completed calls when a fallback chain sent the
/// request (<see cref="LinkToolLedger"/>).
/// </para>
/// <para>
/// The pipeline of an agent without extensions has no such ring. The caller's <see cref="ChatOptions"/> are never
/// changed: a change is made on a copy.
/// </para>
/// </remarks>
/// <param name="innerClient">The client below.</param>
/// <param name="governance">The tool rules of the agent.</param>
/// <param name="aboveFramework">Whether the ring sits above the framework's chat client middleware.</param>
internal sealed class ToolGovernanceChatClient(IChatClient innerClient, ExtensionToolGovernance governance, bool aboveFramework = false)
    : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetResponseAsync(messages, Governed(options), cancellationToken);

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(messages, Governed(options), cancellationToken);

    private ChatOptions? Governed(ChatOptions? options)
    {
        if (aboveFramework)
        {
            return governance.ApplyAboveFramework(options);
        }

        // The ledger wraps last, outside the tool chain, as the fallback chain wraps the tools it sees itself: a call that is
        // answered from the ledger is not budgeted, authorized or recorded a second time.
        var ledger = LinkToolLedger.Take(ref options);
        var governed = governance.ApplyInPipeline(options);

        return ledger is null ? governed : ledger.Apply(governed);
    }
}
