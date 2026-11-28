namespace Tracon;

/// <summary>
/// Thrown by <see cref="IWorkflowRunQueue.EnqueueRunAsync"/> when
/// <see cref="WorkflowEnqueueRunRequest.RejectIfSessionActive"/> is set and the execution session already has an open
/// workflow run.
/// </summary>
/// <remarks>
/// <para>
/// A run is open while it is <see cref="RunStatus.Queued"/>, <see cref="RunStatus.Running"/> or
/// <see cref="RunStatus.AwaitingInput"/>. Nothing was written for the refused call: no run row, no job.
/// <see cref="ActiveRunId"/> names the run that holds the session, so the caller can follow it, cancel it or try
/// again later.
/// </para>
/// <para>
/// The check is a read before the write, so it is <strong>soft</strong>: two calls that read at the same moment
/// can both pass, and both runs start. A host that must never have two runs in one session serializes its own calls
/// (a lock around the call, a single consumer for the domain event); the tenant's concurrency ceiling has the same
/// property.
/// </para>
/// <para>
/// The message names the session and the open run's identifier, never the run's content.
/// </para>
/// </remarks>
public sealed class TraconWorkflowSessionBusyException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string SessionBusyErrorType = TraconErrorTypes.WorkflowSessionBusy;

    /// <summary>Creates a new error.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="activeRunId">The open run that holds the session.</param>
    public TraconWorkflowSessionBusyException(string message, Guid activeRunId)
        : base(message)
    {
        ActiveRunId = activeRunId;
    }

    /// <summary>Gets the open run that holds the session.</summary>
    public Guid ActiveRunId { get; }

    /// <inheritdoc />
    public override string ErrorType => SessionBusyErrorType;
}
