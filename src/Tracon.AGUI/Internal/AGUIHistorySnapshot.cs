using AGUI.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// The conversation of a thread as the messages of a <c>MESSAGES_SNAPSHOT</c>.
/// </summary>
/// <remarks>
/// <para>
/// What may be shown is decided by <see cref="BrowserConversation"/> before the SDK maps anything; this class gives the
/// messages their identities and cuts the list to its limit.
/// </para>
/// </remarks>
internal static class AGUIHistorySnapshot
{
    /// <summary>Reads the conversation of a thread the caller may read.</summary>
    /// <param name="turn">The prepared turn; its agent reads the session.</param>
    /// <param name="threadId">The thread.</param>
    /// <param name="maxMessages">The most messages to return.</param>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The messages; <see langword="null"/> when there is nothing to show.</returns>
    public static async ValueTask<IReadOnlyList<AGUIMessage>?> ReadAsync(
        PreparedTurn turn,
        string threadId,
        int maxMessages,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var shown = await BrowserConversation
            .ReadAsync(turn, threadId, httpContext, cancellationToken)
            .ConfigureAwait(false);

        var prefix = httpContext.RequestServices.GetRequiredService<IOptions<TraconOptions>>()
            .Value.Identity.EffectiveProtocolPrefix;
        var messages = Cut(Map(shown, prefix), maxMessages);

        return messages.Count == 0 ? null : messages;
    }

    /// <summary>
    /// Maps the shown messages with the SDK's own mapper, keeping a stored identity and giving a message without one, or a
    /// repeated one, the identity of its position: the same conversation reads with the same identities every time.
    /// </summary>
    private static List<AGUIMessage> Map(IReadOnlyList<BrowserMessage> shown, string prefix)
    {
        var messages = new List<AGUIMessage>(shown.Count);
        var identities = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (position, message) in shown)
        {
            foreach (var mapped in new[] { message }.AsAGUIMessages(AIJsonUtilities.DefaultOptions))
            {
                if (string.IsNullOrEmpty(mapped.Id) || !identities.Add(mapped.Id))
                {
                    var given = $"{prefix}-history-{position}";

                    for (var next = 2; !identities.Add(given); next++)
                    {
                        given = $"{prefix}-history-{position}-{next}";
                    }

                    mapped.Id = given;
                }

                messages.Add(mapped);
            }
        }

        return messages;
    }

    /// <summary>
    /// Keeps the last <paramref name="maxMessages"/> messages, starting at a user message when one is among them, and
    /// drops a tool result whose call is not in the list.
    /// </summary>
    internal static List<AGUIMessage> Cut(List<AGUIMessage> messages, int maxMessages)
    {
        var start = 0;

        if (messages.Count > maxMessages)
        {
            start = messages.Count - maxMessages;

            var user = messages.FindIndex(start, static message => message is AGUIUserMessage);

            if (user >= 0)
            {
                start = user;
            }
        }

        var calls = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<AGUIMessage>(messages.Count - start);

        for (var index = start; index < messages.Count; index++)
        {
            switch (messages[index])
            {
                case AGUIAssistantMessage { ToolCalls: { } toolCalls } assistant:
                    foreach (var call in toolCalls)
                    {
                        calls.Add(call.Id);
                    }

                    kept.Add(assistant);

                    break;

                case AGUIToolMessage tool when !calls.Contains(tool.ToolCallId ?? string.Empty):
                    break;

                default:
                    kept.Add(messages[index]);

                    break;
            }
        }

        return kept;
    }
}
