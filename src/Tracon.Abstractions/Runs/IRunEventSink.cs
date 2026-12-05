namespace Tracon;

/// <summary>
/// Receives run events as they are written, in addition to <see cref="IRunStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Runs on the hot path.</strong> <see cref="OnEventAsync"/> is awaited
/// before the run's response continues streaming to its own caller — queue the
/// event and return, do not block on further I/O.
/// </para>
/// <para>
/// <strong>A sink failure never fails the run.</strong> The writer that dispatches
/// to this sink logs the exception, disables the sink for the rest of the run and
/// keeps going — the store write and every other registered sink are unaffected.
/// </para>
/// <para>
/// <strong>One instance serves every concurrent run.</strong> A sink is resolved
/// once (typically as a singleton) and its <see cref="OnEventAsync"/> is called
/// from as many runs as are in flight at once; implementations must be thread-safe.
/// </para>
/// <para>
/// Events from every tenant pass through the same sink instance; use
/// <c>RunEvent.TenantId</c> to tell them apart.
/// </para>
/// <para>
/// <strong>Tenant behavior — EXPECTED tenant.</strong> The tenant is carried
/// by <see cref="RunEvent.TenantId"/> on the event itself, the same way
/// <see cref="IRunStore.AppendEventAsync"/> reads it — never from the
/// ambient tenant, since the writing thread may not belong to the event's
/// own tenant.
/// </para>
/// <para>
/// <strong>One event at a time per run.</strong> A run writes from several places
/// at once (concurrent tool calls, a child run, a workflow's steps); Tracon numbers
/// an event, stores it and hands it to every sink as one step, and the run's next
/// event waits for it. A slow sink therefore holds up that run, which is one more
/// reason to queue and return.
/// </para>
/// <para>
/// <strong>A sink can see an event before the store holds it.</strong> A streamed text
/// chunk is numbered and handed to the sinks at once, and its store write is queued and made a
/// moment later (see <c>TraconRunRecordingOptions.WriteDeltasBehind</c>). Every other event has
/// been written to the store by the time its sink call is made. A sink that reads the run back
/// from the store therefore must not expect to find the chunk it was just given.
/// </para>
/// <para>
/// <strong>When the closing event arrives, the run's row says it ended.</strong> A
/// <see cref="RunEventType.RunCompleted"/>, <see cref="RunEventType.RunFailed"/> or
/// <see cref="RunEventType.RunAwaitingInput"/> event is handed to the sinks after the run's final state is in the
/// store: <see cref="IRunStore.GetRunAsync"/> returns the run's final <see cref="RunRecord.Status"/>, its
/// <see cref="RunRecord.Error"/> and its <see cref="RunRecord.CancelRequestedAt"/>. For a workflow run that waits for an
/// answer, the requests it waits on are written too: the sink can list them and queue an answer at once
/// (<c>IWorkflowRunner.ListPendingRequestsAsync</c>, <c>IWorkflowRunQueue.EnqueueRespondAsync</c>), from a task it
/// starts rather than inline, as with any work that is not quick. The one exception is a store that failed: the sinks
/// are told the end whatever the store did, and the row then says what the store kept.
/// </para>
/// <para>
/// <strong>A cancelled run says why it stopped.</strong> <see cref="RunRecord.CancelRequestedAt"/> is set when somebody
/// asked (<see cref="IRunCancellationService"/>, the cancel endpoint); a queued run that its host stopping or a lost job
/// lease cut short carries <see cref="RunRecord.Error"/> with <see cref="TraconErrorTypes.Interrupted"/> instead, and its
/// job may continue it; a run that ran out of time carries the type of the limit it reached. A queued agent run is
/// continued under the same id: after the interrupted end the sink hears the run start again and end a second time, as it
/// does for a run whose failed attempt the job retries.
/// </para>
/// <para>
/// <strong>Every run that ends is told to the sink, however it ends.</strong> The runner writes the closing event of a run
/// that finishes, fails or is cancelled in its own process. A run that something else closes gets the same closing event, to
/// the sinks of the process that closed it: a workflow request that expired while the run waited, a tool approval that
/// expired, a run cancelled while it waited in the queue or for a person (see <see cref="IRunCancellationService"/>), a
/// queued run whose job the queue refused, an answer that lost the claim of a request to another one, a run that a restart
/// interrupted, and a run whose process stopped answering and that run reconciliation closed. The closing event is
/// <see cref="RunEventType.RunCompleted"/> or <see cref="RunEventType.RunFailed"/>: a cancelled run is
/// <see cref="RunEventType.RunFailed"/> with the text <c>The run was canceled.</c>, as the runner writes it, unless its
/// error names the stop (a timeout, an interruption), and the run's own <see cref="RunStatus"/> says
/// <see cref="RunStatus.Canceled"/>. A run that was never started (it was closed in the
/// queue) has no <see cref="RunEventType.RunStarted"/> event: its closing event is the first event the sink sees for it.
/// A sink that keeps a domain record in step with a run therefore needs no other signal for the end of a run.
/// </para>
/// <para>
/// Two limits. The runs the control plane records for itself (an online evaluation's judge) never reach a sink, neither
/// their start nor their end, even when run reconciliation closes one. And a run that reconciliation closes is told on a
/// best-effort basis while the host stops: the telling has a budget of its own per run, and the host's own shutdown timeout
/// ends it.
/// </para>
/// <para>
/// A sink must not append to the run whose event it is
/// handling — directly through <c>TraconRunContext.Current</c> or by starting work
/// inline that writes into that run, such as running an agent: the append would
/// wait for the event the sink is still handling, so Tracon throws
/// <see cref="InvalidOperationException"/> instead and the sink is disabled for the
/// run.
/// </para>
/// </remarks>
public interface IRunEventSink
{
    /// <summary>Called for every event a run writes, in sequence order, and for the closing event of a run that something other than its runner closes.</summary>
    /// <param name="runEvent">The event, with its sequence number and timestamp already assigned.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default);
}
