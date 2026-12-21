using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The one place that decides which tool approval requests of a session still wait for an answer.
/// </summary>
/// <remarks>
/// <para>
/// A request waits when the history holds it and none of three answers: an answer in the history, an answer a run applied
/// and the history does not hold yet (<see cref="AnsweredInterrupts"/>), and the refusal the approval pre-check made for its
/// call (<see cref="ToolGateRefusals"/>). The third is the approval agent's own rule answering the request: the call is let
/// through the approval step to be refused by the tool chain, and the request was never shown to anyone. A decision on it is
/// refused, and it is not listed as pending.
/// </para>
/// <para>
/// Every reader of the pending requests asks here (the resolver that turns decisions into answers, the session's pending
/// list, the queued approval resume and the check that refuses a repeated answer), so they cannot disagree.
/// </para>
/// </remarks>
internal static class PendingToolApprovals
{
    /// <summary>Collects the requests of <paramref name="history"/> that still wait for an answer.</summary>
    /// <param name="history">The messages of the session.</param>
    /// <param name="session">The session the history belongs to; <see langword="null"/> reads the history alone.</param>
    /// <returns>The waiting requests, by request id.</returns>
    public static Dictionary<string, ToolApprovalRequestContent> Collect(IReadOnlyList<ChatMessage> history, AgentSession? session)
    {
        ArgumentNullException.ThrowIfNull(history);

        var (requests, answered, completedCalls) = Read(history);

        foreach (var requestId in answered)
        {
            requests.Remove(requestId);
        }

        if (completedCalls.Count > 0)
        {
            foreach (var completed in requests.Values
                         .Where(request => HasResult(request, completedCalls))
                         .Select(static request => request.RequestId)
                         .ToList())
            {
                requests.Remove(completed);
            }
        }

        if (session is null)
        {
            return requests;
        }

        foreach (var requestId in AnsweredInterrupts.Read(session))
        {
            requests.Remove(requestId);
        }

        foreach (var refused in requests.Values.Where(request => IsRefused(session, request)).Select(static request => request.RequestId).ToList())
        {
            requests.Remove(refused);
        }

        return requests;
    }

    /// <summary>The requests of <paramref name="history"/> that a run or the pre-check has answered though the history does not hold the answer.</summary>
    /// <param name="history">The messages of the session.</param>
    /// <param name="session">The session the history belongs to.</param>
    /// <returns>The request ids a decision must not answer again.</returns>
    public static IReadOnlySet<string> AnsweredOutsideHistory(IReadOnlyList<ChatMessage> history, AgentSession session)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(session);

        var answered = new HashSet<string>(AnsweredInterrupts.Read(session), StringComparer.Ordinal);
        var (requests, inHistory, completedCalls) = Read(history);

        foreach (var request in requests.Values)
        {
            if (!inHistory.Contains(request.RequestId) && (HasResult(request, completedCalls) || IsRefused(session, request)))
            {
                answered.Add(request.RequestId);
            }
        }

        return answered;
    }

    /// <summary>Whether the pre-check refused the call <paramref name="request"/> asks about, so the request was answered by the refusal.</summary>
    /// <param name="session">The session.</param>
    /// <param name="request">The request.</param>
    /// <returns><see langword="true"/> when a refusal of the request's call is kept.</returns>
    public static bool IsRefused(AgentSession session, ToolApprovalRequestContent request)
        => request.ToolCall is FunctionCallContent call && ToolGateRefusals.IsHeld(session, call.CallId, call.Name);

    /// <summary>Whether the call <paramref name="request"/> asks about already produced a <see cref="FunctionResultContent"/> in history.</summary>
    internal static bool HasResult(ToolApprovalRequestContent request, IReadOnlySet<string> completedCalls)
        => request.ToolCall is FunctionCallContent { CallId.Length: > 0 } call && completedCalls.Contains(call.CallId);

    private static (
        Dictionary<string, ToolApprovalRequestContent> Requests,
        HashSet<string> Answered,
        HashSet<string> CompletedCalls) Read(IReadOnlyList<ChatMessage> history)
    {
        var requests = new Dictionary<string, ToolApprovalRequestContent>(StringComparer.Ordinal);
        var answered = new HashSet<string>(StringComparer.Ordinal);
        var completedCalls = new HashSet<string>(StringComparer.Ordinal);

        foreach (var message in history)
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case ToolApprovalRequestContent request:
                        requests[request.RequestId] = request;
                        break;

                    case ToolApprovalResponseContent response:
                        answered.Add(response.RequestId);
                        break;

                    case FunctionResultContent { CallId.Length: > 0 } result:
                        completedCalls.Add(result.CallId);
                        break;

                    default:
                        break;
                }
            }
        }

        return (requests, answered, completedCalls);
    }
}
