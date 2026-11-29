namespace Tracon;

/// <summary>
/// Thrown by <see cref="IWorkflowRunQueue"/> when it refuses an operation before it writes anything: no run row and
/// no job exist for the refused call.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Reason"/> says which kind of refusal it is, so a caller branches on it instead of parsing the message.
/// The HTTP endpoints answer the same refusals with the status code in the table; a refusal is judged in one place,
/// so a host and the HTTP API agree.
/// </para>
/// <list type="table">
/// <listheader><term>Reason</term><description>Meaning (HTTP status)</description></listheader>
/// <item><term><see cref="WorkflowQueueRefusal.NotFound"/></term><description>The workflow, or the run to continue, does not exist for this tenant (404). A run of another tenant is reported as not found.</description></item>
/// <item><term><see cref="WorkflowQueueRefusal.Invalid"/></term><description>The request cannot be taken as given: a malformed session id, a run that is not a workflow run, a checkpoint or definition version that does not exist, a request that is not pending, an answer of the wrong shape (400).</description></item>
/// <item><term><see cref="WorkflowQueueRefusal.Conflict"/></term><description>The state of the run does not allow it now: the run is still working (a resume), or the request was already answered with another answer (409).</description></item>
/// <item><term><see cref="WorkflowQueueRefusal.NotSupported"/></term><description>The workflow engine is not registered, or queuing is turned off (<c>Tracon:AsyncRun:Enabled</c>) (501).</description></item>
/// <item><term><see cref="WorkflowQueueRefusal.Draining"/></term><description>The process is stopping and takes no new run (503).</description></item>
/// <item><term><see cref="WorkflowQueueRefusal.Misconfigured"/></term><description>The host's settings make the operation impossible, for example a recording limit that cut the record of a tool approval before it named the tool (500).</description></item>
/// </list>
/// <para>
/// A parameter that does not fit the workflow's schema is a <see cref="TraconParameterException"/>, an argument
/// that is not valid at all (a blank workflow name, a label set over its limits) is an
/// <see cref="ArgumentException"/>, and an open session is a <see cref="TraconWorkflowSessionBusyException"/>.
/// </para>
/// <para>
/// The message holds names and identifiers only, never a parameter value, a message or an answer.
/// </para>
/// </remarks>
public sealed class TraconWorkflowQueueException : TraconException
{
    /// <summary>
    /// The stable value written to <see cref="TraconException.ErrorType"/>.
    /// </summary>
    public const string QueueRefusedErrorType = TraconErrorTypes.WorkflowQueueRefused;

    /// <summary>Creates a new error.</summary>
    /// <param name="reason">Which kind of refusal it is.</param>
    /// <param name="message">The error message. It names identifiers and never repeats a value the caller sent.</param>
    public TraconWorkflowQueueException(WorkflowQueueRefusal reason, string message)
        : this(reason, message, title: null)
    {
    }

    /// <summary>Creates a new error that also carries the short label the HTTP API writes as the problem title.</summary>
    /// <param name="reason">Which kind of refusal it is.</param>
    /// <param name="message">The error message.</param>
    /// <param name="title">The short label; <see langword="null"/> uses the reason's own.</param>
    internal TraconWorkflowQueueException(WorkflowQueueRefusal reason, string message, string? title)
        : this(reason, message, title, innerException: null)
    {
    }

    /// <summary>Creates a new error that carries the failure it was made from, for the log and a debugger, never for the caller's answer.</summary>
    /// <param name="reason">Which kind of refusal it is.</param>
    /// <param name="message">The error message.</param>
    /// <param name="title">The short label; <see langword="null"/> uses the reason's own.</param>
    /// <param name="innerException">The store failure the refusal was read from; <see langword="null"/> when there is none.</param>
    internal TraconWorkflowQueueException(WorkflowQueueRefusal reason, string message, string? title, Exception? innerException)
        : base(message, innerException)
    {
        Reason = reason;
        Title = title ?? DefaultTitle(reason);
    }

    /// <summary>Gets which kind of refusal it is.</summary>
    public WorkflowQueueRefusal Reason { get; }

    /// <inheritdoc />
    public override string ErrorType => QueueRefusedErrorType;

    /// <summary>
    /// Gets the short label the HTTP API writes as the problem title. A label belongs to the wording of the HTTP
    /// answer, so it is not part of the public contract.
    /// </summary>
    internal string Title { get; }

    private static string DefaultTitle(WorkflowQueueRefusal reason)
        => reason switch
        {
            WorkflowQueueRefusal.NotFound => "Not found",
            WorkflowQueueRefusal.Invalid => "Request invalid",
            WorkflowQueueRefusal.Conflict => "Conflict",
            WorkflowQueueRefusal.NotSupported => "Not supported",
            WorkflowQueueRefusal.Draining => "Service is shutting down",
            _ => "Request cannot be applied",
        };
}

/// <summary>Which kind of refusal a <see cref="TraconWorkflowQueueException"/> is.</summary>
public enum WorkflowQueueRefusal
{
    /// <summary>The workflow, or the run to continue, does not exist for this tenant.</summary>
    NotFound = 0,

    /// <summary>The request cannot be taken as given.</summary>
    Invalid = 1,

    /// <summary>The state of the run does not allow the operation now.</summary>
    Conflict = 2,

    /// <summary>The workflow engine is not registered, or queuing is turned off.</summary>
    NotSupported = 3,

    /// <summary>The process is stopping and takes no new run.</summary>
    Draining = 4,

    /// <summary>The host's settings make the operation impossible.</summary>
    Misconfigured = 5,
}
