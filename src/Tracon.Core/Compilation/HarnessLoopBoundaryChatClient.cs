using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The seam between Tracon's model pipeline and the layers MAF's harness puts
/// above it: each streamed update leaves as a copy, and an approval request
/// that is already answered enters Tracon's tool-call loop as the call it was.
/// </summary>
/// <remarks>
/// <para>
/// The pipeline under a harness agent ends in Tracon's own tool-call loop
/// (<c>FunctionInvokingChatClient</c>), and that loop keeps every update it
/// yields so it can rebuild the turn once the stream ends. MAF's
/// <c>PerServiceCallChatHistoryPersistingChatClient</c>, right above this
/// seam, writes a sentinel <c>ConversationId</c> onto every update it
/// receives. Handed the loop's own instance, that write reached the loop's
/// copy of the turn: the loop took the conversation for one the service
/// stores, and sent the next call only the tool result. Measured on the
/// OpenAI Chat Completions surface: <c>400 messages.[1].role</c> on the first
/// tool call of every streamed harness run. A
/// non-streamed run was not affected: MAF writes onto the finished response,
/// after the loop is done with it.
/// </para>
/// <para>
/// The copy is shallow — the same contents, a new update object — which is all
/// the sentinel write needs.
/// </para>
/// <para>
/// The same MAF layer loads the session's history on every model call. On the
/// turn that answers a pending approval, MAF's own tool-call loop above it runs
/// the approved tool and removes the approval response from the turn's
/// messages, but the loaded history still holds the approval request. Tracon's
/// loop then found a request with no response and threw
/// <see cref="InvalidOperationException"/>, so every approved harness turn
/// failed. A request whose tool call already has a result is answered; this
/// seam puts the call it asked about in its place before the loop sees it, or
/// removes it when the call is in the messages already. The history holds the
/// request and never the call, so without the call the model was sent a tool
/// result that answers nothing, which a provider refuses. A request with no
/// result and no response is left alone.
/// </para>
/// <para>
/// It sits above the compaction as well: the compaction keeps a call and its
/// result together, and a request is only a text to it.
/// </para>
/// </remarks>
// Measured with ScriptedChatCompletionsServer.
// Measured with HarnessApprovalContinuationTests.
internal sealed class HarnessLoopBoundaryChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => base.GetResponseAsync(AnsweredApprovals.AsCalls(messages), options, cancellationToken);

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(AnsweredApprovals.AsCalls(messages), options, cancellationToken)
            .ConfigureAwait(false))
        {
            yield return update.Clone();
        }
    }
}
