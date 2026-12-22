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
/// What may be shown, and how much of it, is decided by <see cref="BrowserConversation"/> before the SDK maps anything; this
/// class gives the messages their identities.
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
    /// <returns>
    /// The messages, <see langword="null"/> when there is nothing to show; and whether the history is not given back
    /// (<see cref="BrowserConversationView.Unavailable"/>).
    /// </returns>
    public static async ValueTask<(IReadOnlyList<AGUIMessage>? Messages, bool Unavailable)> ReadAsync(
        PreparedTurn turn,
        string threadId,
        int maxMessages,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var view = await BrowserConversation
            .ReadAsync(turn, threadId, maxMessages, httpContext, cancellationToken)
            .ConfigureAwait(false);

        var prefix = httpContext.RequestServices.GetRequiredService<IOptions<TraconOptions>>()
            .Value.Identity.EffectiveProtocolPrefix;

        return (view.Messages.Count == 0 ? null : Map(view.Messages, prefix), view.Unavailable);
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
}
