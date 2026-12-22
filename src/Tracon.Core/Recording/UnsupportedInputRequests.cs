using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The one place that decides which input requests Tracon can carry, and the refusal of the others.
/// </summary>
/// <remarks>
/// <para>
/// Microsoft.Extensions.AI lets a chat client, an agent or a framework layer ask the caller for input with any
/// subclass of <see cref="InputRequestContent"/>. Tracon carries the tool approval request to a caller and back.
/// It has no channel and no answer type for any other one, so a run that ended with it would report an open
/// question as a finished answer: the run fails instead.
/// </para>
/// <para>
/// The list is positive. A subclass Tracon learns to carry is added to it; one that is not added stays refused.
/// </para>
/// </remarks>
internal static class UnsupportedInputRequests
{
    /// <summary>Tells whether <paramref name="content"/> asks for input Tracon cannot carry.</summary>
    /// <param name="content">A content of a response.</param>
    /// <returns><see langword="true"/> when the content is an input request other than a tool approval request.</returns>
    public static bool Is(AIContent content) => content is InputRequestContent and not ToolApprovalRequestContent;

    /// <summary>Finds the first input request Tracon cannot carry.</summary>
    /// <param name="contents">The contents of one streamed update.</param>
    /// <returns>The request, or <see langword="null"/>.</returns>
    public static InputRequestContent? Find(IEnumerable<AIContent> contents)
    {
        foreach (var content in contents)
        {
            if (Is(content))
            {
                return (InputRequestContent)content;
            }
        }

        return null;
    }

    /// <summary>Finds the first input request Tracon cannot carry.</summary>
    /// <param name="messages">The messages of a response.</param>
    /// <returns>The request, or <see langword="null"/>.</returns>
    public static InputRequestContent? Find(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (Find(message.Contents) is { } request)
            {
                return request;
            }
        }

        return null;
    }

    /// <summary>Fails the call that received <paramref name="request"/>.</summary>
    /// <param name="request">The request Tracon cannot carry.</param>
    /// <param name="cancellationToken">
    /// The token of the call: a cancellation that has already arrived wins, so the run closes as canceled.
    /// </param>
    /// <exception cref="OperationCanceledException">The call was canceled.</exception>
    /// <exception cref="TraconInputRequestException">Always otherwise.</exception>
    public static void Refuse(InputRequestContent request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        throw Refusal(request);
    }

    /// <summary>Builds the failure of a call or a workflow step that received <paramref name="request"/>.</summary>
    /// <param name="request">The request Tracon cannot carry.</param>
    /// <returns>The failure.</returns>
    public static TraconInputRequestException Refusal(InputRequestContent request)
    {
        // The type's short name, as the run's content event names it; what the request asks is never written.
        var typeName = request.GetType().Name;
        var clrType = request.GetType().FullName ?? typeName;

        return new TraconInputRequestException(
            $"The response asked for input through '{typeName}' (request '{ContentEventPayload.CapRequestId(request.RequestId)}'), " +
            "which Tracon cannot answer: the tool approval request is the one input request a run can wait for. " +
            "Change or remove the chat client or agent extension that produces it.",
            request.RequestId,
            clrType);
    }
}
