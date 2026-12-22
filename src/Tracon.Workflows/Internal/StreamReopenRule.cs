using FrameworkRunStatus = Microsoft.Agents.AI.Workflows.RunStatus;

namespace Tracon;

/// <summary>
/// Decides, when a workflow event stream has ended, whether the run has more to show on a new one.
/// </summary>
/// <remarks>
/// <para>
/// A stream ends at the halt signal the framework's run loop writes when a pass is over, and that pass is not always the one
/// that took the input the pump sent last. The loop runs on its own thread. Ending the run at such a halt records it as
/// completed while the framework goes on to run the input, and what that work does is lost from the run.
/// </para>
/// <para>
/// <strong>An answer</strong> (<c>respond</c>). The stream that ends right after the answer was sent has read nothing since,
/// because it ended at the halt written before the answer. The work the answer set going can be over before the status is
/// read: the framework then reports the run idle, or ended when a step failed, and what that work did is still unread.
/// </para>
/// <para>
/// <strong>A turn token</strong>, sent by a start and by a resume that answers nothing. The pass the loop halts for can be
/// the one before the token's: for a resume it republishes the pending request and halts at once, while the token is still
/// being sent. A stream that ended there has read no
/// <see cref="Microsoft.Agents.AI.Workflows.WorkflowStartedEvent"/>, the event every pass with input starts with. A start
/// has read one, for its message, and then only the status tells: the loop is running again.
/// </para>
/// <para>
/// <strong>A halt request.</strong> A step of a code workflow can ask the run to halt
/// (<c>IWorkflowContext.RequestHaltAsync</c>). That also ends a stream, in the middle of a pass, with the status running.
/// The pump stops there: without an answer, a new stream is only read further when its first event starts a pass.
/// </para>
/// </remarks>
internal static class StreamReopenRule
{
    /// <summary>Tells whether the pump reads the run again on a new stream.</summary>
    /// <param name="status">The framework's status of the run, read after the stream ended.</param>
    /// <param name="turnUnread">
    /// Whether a turn token the run accepted has no pass read yet: no
    /// <see cref="Microsoft.Agents.AI.Workflows.WorkflowStartedEvent"/> since it was sent.
    /// </param>
    /// <param name="responded">Whether the stream that ended delivered an answer.</param>
    /// <param name="readSinceResponse">Whether the stream read an event after the last answer it delivered.</param>
    /// <returns><see langword="true"/> when a new stream is opened.</returns>
    /// <remarks>
    /// The status does not matter for an unread turn: the loop may not have woken for the token yet, and then it still
    /// reports the pending requests of the pass before.
    /// </remarks>
    internal static bool ReadAgain(FrameworkRunStatus status, bool turnUnread, bool responded, bool readSinceResponse)
        => turnUnread
           || status is FrameworkRunStatus.Running
           || (responded
               && (status is FrameworkRunStatus.PendingRequests
                   || (status is FrameworkRunStatus.Idle or FrameworkRunStatus.Ended && !readSinceResponse)));
}
