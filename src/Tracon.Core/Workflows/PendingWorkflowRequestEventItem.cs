namespace Tracon;

/// <summary>
/// One entry of the <see cref="RunEventType.RunAwaitingInput"/> event's <c>Payload</c>,
/// written when a workflow run closed with <see cref="RunStatus.AwaitingInput"/>.
/// </summary>
/// <remarks>
/// The ids only, never the prompt: the request itself is on the run's
/// <see cref="RunEventType.WorkflowRequest"/> event and in its pending request list.
/// </remarks>
internal sealed record PendingWorkflowRequestEventItem
{
    /// <summary>Gets the id of the request the run waits on (<see cref="WorkflowPendingRequest.RequestId"/>).</summary>
    public required string RequestId { get; init; }

    /// <summary>Gets the port the request was published on (<see cref="WorkflowPendingRequest.PortId"/>).</summary>
    public required string PortId { get; init; }
}
