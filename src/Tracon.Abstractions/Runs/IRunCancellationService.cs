namespace Tracon;

/// <summary>
/// Cancels a run from host code, whatever state it is in: waiting in the queue, running in this process, running on another
/// instance, or waiting for a person's answer.
/// </summary>
/// <remarks>
/// <para>
/// This is what <c>POST /api/runs/{id}/cancel</c> does, without an HTTP request: a domain event handler (the record the run
/// worked for was deleted, the user gave up, the assignment was reset), a background service or an application service
/// calls it with the identifier of the run. The HTTP endpoint calls this service after its own authorization gate, so a run
/// cancelled here and a run cancelled over HTTP end the same way.
/// </para>
/// <para>
/// <strong>What each state does.</strong>
/// </para>
/// <list type="table">
/// <listheader><term>The run is</term><description>The call</description></listheader>
/// <item>
/// <term><see cref="RunStatus.Queued"/>, not held by this process</term>
/// <description>
/// Cancels its job (the job's identifier is the run's) and closes the run <see cref="RunStatus.Canceled"/> at once, because
/// no worker will ever close it. <see cref="RunCancellationOutcome.Canceled"/>.
/// </description>
/// </item>
/// <item>
/// <term><see cref="RunStatus.Running"/>, or <see cref="RunStatus.Queued"/> for a concurrency slot, in this process</term>
/// <description>
/// Cancels its job, then signals the run's own token; the run closes itself <see cref="RunStatus.Canceled"/> at its next
/// check point. <see cref="RunCancellationOutcome.Requested"/>.
/// </description>
/// </item>
/// <item>
/// <term><see cref="RunStatus.Running"/> on another instance</term>
/// <description>
/// Writes the request onto the run's row; the instance that owns the run reads it on its next heartbeat and cancels the run.
/// It needs <c>Tracon:RunReconciliation:Enabled</c>: without it nobody reads the row, and the call answers
/// <see cref="RunCancellationOutcome.NotReachable"/> instead of promising what the system does not keep.
/// <see cref="RunCancellationOutcome.Requested"/>.
/// </description>
/// </item>
/// <item>
/// <term><see cref="RunStatus.AwaitingInput"/> or <see cref="RunStatus.AwaitingApproval"/></term>
/// <description>
/// The run waits for a person, and no process holds it. The call closes what it waits on (the open requests of a workflow,
/// the pending tool approvals of an agent), then closes the run <see cref="RunStatus.Canceled"/>. An answer that comes
/// after that is refused; an answer that was accepted a moment before is cancelled with the run it started.
/// <see cref="RunCancellationOutcome.Canceled"/>.
/// </description>
/// </item>
/// <item>
/// <term><see cref="RunStatus.AwaitingApproval"/>, and a decision was made on the approval</term>
/// <description>
/// The decision queued a run of its own to carry it out, and the run that asked is not changed: it stays
/// <see cref="RunStatus.AwaitingApproval"/>. The call cancels the run that carries the decision out, the way it cancels any
/// run of the rows above: a run still in the queue is cancelled before a worker takes it, and the approved tool does not run.
/// A run a worker has taken already is only asked to stop: the tool body that began runs until it looks at the run's token,
/// and what it did before then is done. The result names that run (<see cref="RunCancellationResult.Run"/>), and a run that
/// has finished answers <see cref="RunCancellationOutcome.AlreadyEnded"/>. Two states of a hand-off that stopped halfway are
/// closed because nothing else would close them. A decision whose run was written but whose job was not (the process stopped
/// between the two writes): the call closes that run and the run that asked, so that the repeat of the decision, which writes
/// the missing job, finds both closed and its tool does not run. A decision whose run is not written yet: the run that asked
/// is closed, and the run the repeat opens is refused when its job is taken.
/// </description>
/// </item>
/// <item>
/// <term>Already <see cref="RunStatus.Completed"/>, <see cref="RunStatus.Failed"/> or <see cref="RunStatus.Canceled"/></term>
/// <description>Nothing changes. <see cref="RunCancellationOutcome.AlreadyEnded"/>.</description>
/// </item>
/// </list>
/// <para>
/// <strong>Cancellation is cooperative.</strong> <see cref="RunCancellationOutcome.Requested"/> means that the request
/// reached the run, not that the run has stopped: a run reads its token at its next check point, and the final status is
/// read from <see cref="IRunStore.GetRunAsync"/>. A run a worker has leased and not yet started is stopped through its job
/// alone, and a tool call that began runs until it reads its token. A cancelled run writes its closing event to the stream and to every
/// <see cref="IRunEventSink"/>, as every run that ends does.
/// </para>
/// <para>
/// <strong>The caller's gates are the caller's.</strong> This service asks no authorization handler: the HTTP endpoint asks
/// its <see cref="RunAccess.Cancel"/> gate before it calls, and a host that cancels on behalf of a user asks its own rule
/// first. The call is audited as <c>run.cancel</c>; the actor is the one <see cref="IAuditActorResolver"/> reports, and a
/// call with no actor (a background service) is written as the system.
/// </para>
/// <para>
/// <strong>Tenant:</strong> ambient tenant. There is no tenant parameter: the run is looked up in the tenant of
/// <see cref="ITenantContext"/>, which reports <see cref="AmbientTenantScope"/> while one is open. A run of another tenant is
/// <see cref="RunCancellationOutcome.NotFound"/>, never forbidden, so the call does not confirm that it exists.
/// </para>
/// <para>
/// <strong>Delivery:</strong> no delivery guarantee applies. Every call completes or throws before it returns, and nothing is
/// sent later. The call is idempotent: a second call for a run that was cancelled answers
/// <see cref="RunCancellationOutcome.AlreadyEnded"/>, and a second request for a run that is still stopping keeps the first
/// request time. A store that cannot answer fails the call with its own exception, and nothing is promised.
/// </para>
/// <para>
/// <strong>Lifetime and threading:</strong> registered as a scoped service with <c>TryAdd</c>; a consumer's own registration
/// wins. A background service that is a singleton creates a scope for each call.
/// </para>
/// <example>
/// <code>
/// public sealed class StopWorkWhenTheRecordIsDeleted(IRunCancellationService cancellation)
/// {
///     public async Task&lt;RunCancellationOutcome&gt; HandleAsync(Guid runId, CancellationToken cancellationToken)
///     {
///         // The run id is the one the work was queued under, kept on the domain record.
///         var result = await cancellation.CancelAsync(runId, "the record was deleted", cancellationToken);
///
///         return result.Outcome;
///     }
/// }
/// </code>
/// </example>
/// </remarks>
public interface IRunCancellationService
{
    /// <summary>Cancels a run.</summary>
    /// <param name="runId">The run's identifier; for a queued run, the identifier of its job.</param>
    /// <param name="reason">
    /// Why the host cancels, in the host's own words: at most 256 characters. It goes to the audit entry and to the log, never
    /// to the run's row; <see langword="null"/> says nothing.
    /// </param>
    /// <param name="cancellationToken">The cancellation token of the call's own reads and writes.</param>
    /// <returns>What the call did, and the run as it stood.</returns>
    /// <exception cref="ArgumentException"><paramref name="runId"/> is <see cref="Guid.Empty"/>, or <paramref name="reason"/> is longer than 256 characters.</exception>
    ValueTask<RunCancellationResult> CancelAsync(
        Guid runId,
        string? reason = null,
        CancellationToken cancellationToken = default);
}

/// <summary>What <see cref="IRunCancellationService.CancelAsync"/> did for one run.</summary>
public sealed record RunCancellationResult
{
    /// <summary>Gets what the call did.</summary>
    public required RunCancellationOutcome Outcome { get; init; }

    /// <summary>
    /// Gets the run as the call left it: closed <see cref="RunStatus.Canceled"/> for <see cref="RunCancellationOutcome.Canceled"/>,
    /// as read for the others. <see langword="null"/> for <see cref="RunCancellationOutcome.NotFound"/>. For a run whose tool
    /// approval was decided it is the run that carries the decision out, not the run the call was made for.
    /// </summary>
    public RunRecord? Run { get; init; }
}

/// <summary>What a cancellation did.</summary>
public enum RunCancellationOutcome
{
    /// <summary>The run is closed <see cref="RunStatus.Canceled"/>: nothing runs it, so the call closed it itself.</summary>
    Canceled = 0,

    /// <summary>The request reached the run, which stops at its next check point and closes itself.</summary>
    Requested = 1,

    /// <summary>The run was already <see cref="RunStatus.Completed"/>, <see cref="RunStatus.Failed"/> or <see cref="RunStatus.Canceled"/>, or ended while the call was made.</summary>
    AlreadyEnded = 2,

    /// <summary>There is no such run in the caller's tenant. A run of another tenant reads the same.</summary>
    NotFound = 3,

    /// <summary>
    /// The run is not held by a queued job or by this process, and the request cannot be left on its row because run
    /// reconciliation is off: nothing would read it. Enable <c>Tracon:RunReconciliation</c>, or cancel on the instance that
    /// runs it.
    /// </summary>
    NotReachable = 4,
}
