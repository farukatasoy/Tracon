namespace Tracon;

/// <summary>
/// One entry of the <see cref="RunEventType.RunAwaitingInput"/> event's <c>Payload</c> of a workflow step
/// that waits for a tool approval, written when <c>RecordToolPayloads</c> is off.
/// </summary>
/// <remarks>
/// The id only: the step is closed by it when its workflow ends with the request unanswered. The tool's name
/// and what a presenter resolved are what the option keeps out.
/// </remarks>
internal sealed record PendingToolApprovalIdEventItem
{
    /// <summary>Gets the <c>ToolApprovalRequestContent.RequestId</c> value.</summary>
    public required string RequestId { get; init; }
}
