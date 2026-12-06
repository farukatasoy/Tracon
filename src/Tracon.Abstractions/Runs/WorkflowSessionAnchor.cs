namespace Tracon;

/// <summary>
/// Marks a run whose session id is a workflow's session: an id no <c>sessions</c> record carries, whose anchor is the root
/// workflow run that carries it.
/// </summary>
/// <remarks>
/// <para>
/// The workflow opens one for its root run and every run below it (an agent step, the sub-agents it calls) carries the same
/// instance. Session delete and the workflow session retention target find what a step kept under the id through that
/// root run's row, so nothing may be kept under the id before the row exists.
/// </para>
/// <para>
/// The row is written before the first step, and the runner marks the anchor once the store has taken it. Run recording
/// does not fail the run: a row that could not be written leaves the anchor unmarked, and a step then reads conversation
/// memory but writes none and gets no session workspace.
/// </para>
/// </remarks>
internal sealed class WorkflowSessionAnchor
{
    private volatile bool _written;

    /// <summary>Gets whether the root workflow run's row is in the run store.</summary>
    internal bool IsWritten => _written;

    /// <summary>Records that the root workflow run's row is in the run store.</summary>
    internal void MarkWritten() => _written = true;
}
