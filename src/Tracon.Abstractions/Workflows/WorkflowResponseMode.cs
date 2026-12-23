using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>
/// How a workflow treats more than one answer to the same pending human request.
/// </summary>
/// <remarks>
/// <para>
/// The mode is chosen per workflow: <see cref="WorkflowDefinition.ResponseMode"/> for a
/// stored definition, <c>WorkflowRegistrationOptions.ResponseMode</c> for a workflow defined
/// in code. A run that waits keeps the mode of the definition version it recorded, so an
/// edit made while it waits does not change how it is answered.
/// </para>
/// <para>
/// Every answer that starts a run through the HTTP endpoint or through
/// <see cref="IWorkflowRunQueue"/> is written to the audit trail before the run starts,
/// whatever the mode, and refused when it cannot be written. A direct call of
/// <see cref="IWorkflowRunner.RespondStreamingAsync"/> writes no such entry and does not apply the mode.
/// </para>
/// <para>
/// Written as a <strong>name</strong> in JSON (<c>"SingleAnswer"</c>), not a number.
/// </para>
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<WorkflowResponseMode>))]
public enum WorkflowResponseMode
{
    /// <summary>
    /// Every answer opens a new run that continues from the request, so a second answer
    /// to the same request opens a second branch. The default.
    /// </summary>
    Branch = 0,

    /// <summary>
    /// One answer per request. Repeating the same answer follows the run the first one
    /// started instead of opening another; a different answer is refused with
    /// <c>409 Conflict</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two answers are the same when their <c>approved</c>, <c>text</c> and <c>data</c>
    /// are the same; the checkpoint and definition version they name do not count. An
    /// answer whose run stopped before the workflow received it (the connection dropped,
    /// the run failed or was cancelled) can be given again, and it starts a new run. A
    /// queued answer whose job is still waiting or running is followed instead: the job's
    /// recovery owns that work.
    /// </para>
    /// <para>
    /// <strong>A run its process left running locks the request.</strong> When a process
    /// stops in the middle of a streamed answer's run, the run row stays
    /// <see cref="RunStatus.Running"/>, and a repeat of the answer follows a run that never
    /// moves. Only run reconciliation (<see cref="RunReconciliationOptions.Enabled"/>,
    /// <c>Tracon:RunReconciliation:Enabled</c>, off by default) closes such a run: it closes
    /// a <see cref="RunStatus.Running"/> run whose heartbeat stopped. Turn it on where a
    /// single-answer workflow must be answerable again after a crash.
    /// </para>
    /// <para>
    /// A queued answer does not depend on reconciliation, which reads no
    /// <see cref="RunStatus.Queued"/> run. Once its job is written, the job continues or
    /// closes the run. When the process stopped after the answer was recorded but before
    /// its job was written, a repeat of the same answer writes the job and follows the run;
    /// two repeats at the same time write it once. A tool approval is refused instead: its
    /// missing job is not written.
    /// </para>
    /// <para>
    /// <strong>A run that was removed.</strong> When a data subject erasure removes the run an answer started, the same
    /// answer starts the work again only when nothing shows that the workflow received it; otherwise it is refused, and an
    /// administrator can release it (<c>POST /api/workflows/runs/{runId}/responses/{responseRunId}/abandon</c>).
    /// </para>
    /// <para>
    /// <strong>A repeated answer or a release never starts a tool approval a second time.</strong> A tool approval is
    /// started again, or released, only when it was queued and its job ended before any worker took it; a streamed one
    /// never is. When the job of a queued tool approval cannot be written and reads back as missing, the answer is given
    /// up at once, so the same answer can be given again. Otherwise the request stays closed until the waiting run is
    /// cancelled. This says nothing about the
    /// recovery of an interrupted run (<c>Tracon:Workflows:ResumeInterruptedRuns</c>), which runs the step in progress
    /// again from its checkpoint, tool calls included. An answer that is no tool approval can be applied a second time: the
    /// record that the workflow received it is best-effort, and nothing can be resumed from a run whose checkpoints are
    /// gone.
    /// </para>
    /// <para>
    /// <strong>A request whose time limit passed</strong> starts no run; the repeat of an answer given in time still follows
    /// its run.
    /// </para>
    /// </remarks>
    SingleAnswer = 1,
}
