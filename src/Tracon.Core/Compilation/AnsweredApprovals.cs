using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Turns the approval requests of a conversation that were answered, and whose tool has its result, into the calls they asked
/// about. What is left is a conversation in which every result stands behind its call.
/// </summary>
internal static class AnsweredApprovals
{
    /// <summary>
    /// Replaces each <see cref="ToolApprovalRequestContent"/> whose tool call already has a
    /// <see cref="FunctionResultContent"/> in <paramref name="messages"/> with that call, or removes it when the call is there
    /// too.
    /// </summary>
    /// <param name="messages">The messages of one model call.</param>
    /// <param name="withResponses">
    /// <see langword="true"/> to do the same with a request whose <see cref="ToolApprovalResponseContent"/> is there, and to
    /// remove that response; <see langword="false"/> to leave such a pair to the tool-call loop, which reads it.
    /// </param>
    /// <returns>
    /// <paramref name="messages"/> itself when nothing is replaced; otherwise a new list. A changed message is a clone: the
    /// loaded history is never modified.
    /// </returns>
    public static IEnumerable<ChatMessage> AsCalls(IEnumerable<ChatMessage> messages, bool withResponses = false)
    {
        var list = messages as IList<ChatMessage> ?? [.. messages];
        HashSet<string>? results = null;
        HashSet<string>? responses = null;
        HashSet<string>? calls = null;
        var hasRequest = false;

        foreach (var message in list)
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case FunctionResultContent result:
                        (results ??= new HashSet<string>(StringComparer.Ordinal)).Add(result.CallId);
                        break;
                    case FunctionCallContent call:
                        (calls ??= new HashSet<string>(StringComparer.Ordinal)).Add(call.CallId);
                        break;
                    case ToolApprovalResponseContent response when !withResponses:
                        (responses ??= new HashSet<string>(StringComparer.Ordinal)).Add(response.ToolCall.CallId);
                        break;
                    case ToolApprovalRequestContent or ToolApprovalResponseContent:
                        hasRequest = true;
                        break;
                }
            }
        }

        if (!hasRequest || results is null)
        {
            return list;
        }

        List<ChatMessage>? cleaned = null;

        for (var index = 0; index < list.Count; index++)
        {
            var message = list[index];

            if (!message.Contents.Any(IsSettled))
            {
                cleaned?.Add(message);
                continue;
            }

            cleaned ??= [.. list.Take(index)];
            var kept = new List<AIContent>(message.Contents.Count);

            foreach (var content in message.Contents)
            {
                if (!IsSettled(content))
                {
                    kept.Add(content);
                }
                else if (content is ToolApprovalRequestContent request &&
                         (calls ??= new HashSet<string>(StringComparer.Ordinal)).Add(request.ToolCall.CallId))
                {
                    kept.Add(request.ToolCall);
                }
            }

            if (kept.Count > 0)
            {
                var clone = message.Clone();
                clone.Contents = kept;
                cleaned.Add(clone);
            }
        }

        return cleaned ?? list;

        bool IsSettled(AIContent content) => content switch
        {
            ToolApprovalRequestContent request
                => results.Contains(request.ToolCall.CallId) && responses?.Contains(request.ToolCall.CallId) != true,
            ToolApprovalResponseContent response => withResponses && results.Contains(response.ToolCall.CallId),
            _ => false,
        };
    }
}
