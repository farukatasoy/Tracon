using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Cancels a run: the one place the order of the steps is written down, for the HTTP endpoint and for host code alike.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The job first, the local source second.</strong> The local cancel drops the handler at once; the worker then reads
/// the job's status to decide between "cancelled" and "failed, try again". With the job still <c>Running</c> that read says
/// "try again", and with <c>AsyncRun.MaxAttempts</c> above 1 the run, closed <see cref="RunStatus.Canceled"/>, is written
/// <see cref="RunStatus.Running"/> again by the second attempt and the model is called twice. Only a run with a queued job
/// (<see cref="JobRecord.Id"/> equals <see cref="RunRecord.Id"/>) pays the write; for a direct run it is a keyed update that
/// finds no row. A job store that cannot answer must not stop this process from stopping a run it executes itself: the local
/// source is still tried, and the failure surfaces only when the job store was the one path left.
/// </para>
/// <para>
/// <strong>A run that waits for a person is closed by this call.</strong> No process holds it, so nothing else would close it.
/// What it waits on is closed first: the open requests of a workflow, the pending tool approvals of an agent. A request or an
/// approval that is closed refuses a later answer; of an approval decided and the same approval closed, the store lets exactly
/// one change the row. An answer to a workflow request is recorded before its run starts, and it looks at the run it answers
/// once more after it was recorded (<see cref="WorkflowResponseGate"/>); this call reads the answers the run was given after
/// it closed the run, and cancels the ones that are still in flight. Whichever of the two reads second sees the other, so a
/// cancel and an answer that cross leave no run behind that goes on.
/// </para>
/// <para>
/// <strong>An agent run whose approval was decided is not the run to cancel.</strong> The run that asked stays
/// <see cref="RunStatus.AwaitingApproval"/> for good, and the decision queued a run of its own to carry it out. That run is
/// what a cancellation has to stop, so this call looks for it by the approvals of the run and cancels it as it cancels any run:
/// its queued job is cancelled before a worker takes it; if a worker runs it already, the cancel reaches the run's token, and
/// a tool body that began runs until it looks at that token. The run that asked is not rewritten, and the result names the run
/// that was cancelled. Two states of a hand-off that stopped halfway are the exception, because nothing else would ever stop
/// them: a decision whose run was written but whose job was not (the process stopped between the two) closes BOTH the run
/// that asked and the run that carries the decision, so the repeat of the decision that writes the job finds both closed and
/// is refused; a decision whose run is not written yet leaves only the run that asked to close, and the run the repeat opens
/// is refused by the resume (<see cref="ApprovalResumeJobHandler"/>).
/// </para>
/// <para>
/// What follows the close of a run (the sweep of the answers it started, the audit entry) runs on a budget of its own and not
/// on the caller's token: a caller that goes away after the run was closed must not leave the audit entry unwritten or a run
/// its answer started going.
/// </para>
/// <para>
/// A run is closed through <see cref="RunClosure"/>: it gets its terminal event, and every registered
/// <see cref="IRunEventSink"/> is told that it ended.
/// </para>
/// </remarks>
internal sealed class RunCancellationService(
    RunCancellationStores stores,
    IRunCancellationRegistry cancellations,
    IOptionsMonitor<RunReconciliationOptions> reconciliation,
    ITenantContext tenants,
    RunClosure closure,
    RunCancellationAudit audit,
    ILoggerFactory loggers,
    TimeProvider? timeProvider = null) : IRunCancellationService
{
    /// <summary>The longest reason the audit entry and the log carry, in characters.</summary>
    public const int MaxReasonLength = 256;

    /// <summary>The audit action of every cancellation that reached a run.</summary>
    public const string AuditAction = "run.cancel";

    /// <summary>How long what follows the close of a run (the sweep, the audit entry) may take.</summary>
    public static readonly TimeSpan AfterCloseBudget = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger = loggers.CreateLogger("Tracon.RunEndpoints");

    private readonly IRunStore _runs = stores.Runs;
    private readonly IJobStore _jobs = stores.Jobs;
    private readonly IPendingApprovalStore _approvals = stores.Approvals;
    private readonly IWorkflowResponseStore _responses = stores.Responses;
    private readonly IWorkflowRequestStore? _requests = stores.Requests;

    /// <inheritdoc />
    public async ValueTask<RunCancellationResult> CancelAsync(
        Guid runId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        if (runId == Guid.Empty)
        {
            throw new ArgumentException("The run id must not be empty.", nameof(runId));
        }

        if (reason is { Length: > MaxReasonLength })
        {
            throw new ArgumentException($"The reason is at most {MaxReasonLength} characters.", nameof(reason));
        }

        var tenantId = tenants.TenantId;
        var run = await _runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        // "Does not exist" and "belongs to another tenant" are the SAME answer: a separate one would leak existence.
        if (run is null || !string.Equals(run.TenantId, tenantId, StringComparison.Ordinal))
        {
            return new RunCancellationResult { Outcome = RunCancellationOutcome.NotFound };
        }

        return await CancelByStatusAsync(run, tenantId, reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels a run the way its status asks: one that executes, one that waits for a person, or one that has ended.</summary>
    private async ValueTask<RunCancellationResult> CancelByStatusAsync(
        RunRecord run,
        string tenantId,
        string? reason,
        CancellationToken cancellationToken)
        => run.Status switch
        {
            RunStatus.Queued or RunStatus.Running
                => await CancelActiveAsync(run, tenantId, reason, cancellationToken).ConfigureAwait(false),
            RunStatus.AwaitingInput or RunStatus.AwaitingApproval
                => await CancelWaitingAsync(run, tenantId, reason, cancellationToken).ConfigureAwait(false),
            RunStatus.Canceled when ClosedRunRow.IsLeftToItsJob(run)
                => await CancelLeftToItsJobAsync(run, tenantId, reason, cancellationToken).ConfigureAwait(false),
            _ => new RunCancellationResult { Outcome = RunCancellationOutcome.AlreadyEnded, Run = run },
        };

    /// <summary>
    /// Cancels a run whose worker stopped or lost the lease, and whose job would run it again under the same id: the job is
    /// cancelled, and the request on the row closes the row for good.
    /// </summary>
    /// <remarks>
    /// The row reads <see cref="RunStatus.Canceled"/> with the <c>interrupted</c> type, and the store opens such a row again
    /// for the job's next attempt (<see cref="IRunStore.StartRunAsync"/>). Answering that the run had ended would lose the
    /// cancel: the next attempt would run the work. The job's cancel keeps the queue from leasing it again; the request on the
    /// row keeps a start that comes anyway (a worker that leased the job a moment before) from opening the row. Each is enough
    /// alone, so the cancel holds when one of the two writes fails.
    /// </remarks>
    private async ValueTask<RunCancellationResult> CancelLeftToItsJobAsync(
        RunRecord run,
        string tenantId,
        string? reason,
        CancellationToken cancellationToken)
    {
        var jobCanceled = false;
        Exception? jobStoreFailure = null;

        try
        {
            jobCanceled = await _jobs.CancelAsync(tenantId, run.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            jobStoreFailure = exception;

            _logger.LogWarning(exception, "Could not cancel the job of run {RunId}; the run is still marked as cancelled.", run.Id);
        }

        // 🚨 A job that is over (its attempts ran out) or that never existed (a run that ran under another run's job) runs
        // nothing again: the row stays as the stop left it, and the run had ended. Only a job this call cancelled, or one the
        // job store could not be asked about, makes the stamp worth writing.
        if (!jobCanceled && jobStoreFailure is null)
        {
            return new RunCancellationResult
            {
                Outcome = RunCancellationOutcome.AlreadyEnded,
                Run = await _runs.GetRunAsync(run.Id, cancellationToken).ConfigureAwait(false) ?? run,
            };
        }

        var now = Now();

        if (!await TryStampCancelRequestedAsync(run.Id, tenantId, now).ConfigureAwait(false))
        {
            // The row moved on between the read and the write: the job's next attempt opened it, or a close wrote over it. It is
            // cancelled the way its status asks now.
            var current = await _runs.GetRunAsync(run.Id, cancellationToken).ConfigureAwait(false);

            if (current is not null && !ClosedRunRow.IsLeftToItsJob(current))
            {
                return await CancelByStatusAsync(current, tenantId, reason, cancellationToken).ConfigureAwait(false);
            }

            if (!jobCanceled)
            {
                // Neither write held: nothing keeps the next attempt from running the work.
                if (jobStoreFailure is not null)
                {
                    ExceptionDispatchInfo.Capture(jobStoreFailure).Throw();
                }

                return new RunCancellationResult { Outcome = RunCancellationOutcome.AlreadyEnded, Run = current ?? run };
            }
        }

        await WriteAuditAsync(tenantId, run.Id, reason).ConfigureAwait(false);

        var stored = await ReadClosedAsync(run with { CancelRequestedAt = run.CancelRequestedAt ?? now }).ConfigureAwait(false);

        // A worker that had leased the job a moment before may have opened the row already: its run is stopped by the job's
        // cancel at its next check, so the cancel is only requested.
        return new RunCancellationResult
        {
            Outcome = stored.Status is RunStatus.Running or RunStatus.Queued ? RunCancellationOutcome.Requested : RunCancellationOutcome.Canceled,
            Run = stored,
        };
    }

    /// <summary>Cancels a run that is queued or running: its job, its source here, or its row for the instance that owns it.</summary>
    private async ValueTask<RunCancellationResult> CancelActiveAsync(
        RunRecord run,
        string tenantId,
        string? reason,
        CancellationToken cancellationToken)
    {
        var runId = run.Id;
        var jobCanceled = false;
        Exception? jobStoreFailure = null;

        try
        {
            jobCanceled = await _jobs.CancelAsync(tenantId, runId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            jobStoreFailure = exception;

            _logger.LogWarning(
                exception,
                "Could not cancel the job of run {RunId}; the run is still canceled where this process holds it.",
                runId);
        }

        var now = Now();

        // 🚨 The request goes onto the row BEFORE the local source is cancelled: the run closes within moments of that, and
        // a sink that reads the closed run back must find who stopped it. Only for a run this call reaches (its job, or its
        // registration here); a run nothing here holds gets the request below, where the instance that owns it reads it.
        var stamped = (jobCanceled || HeldHere(runId, tenantId))
            && await TryStampCancelRequestedAsync(runId, tenantId, now).ConfigureAwait(false);

        // Registered here means this process is executing the run, whatever its status shows: a workflow run that waits
        // for a concurrency slot is Queued and its runner holds the registration.
        var registered = cancellations.TryCancel(runId, tenantId);

        // A registry of the host's own cannot be asked without cancelling: the request follows the cancel, and a run that
        // closes in between carries it a moment after its sinks heard the end.
        if (registered && !stamped)
        {
            stamped = await TryStampCancelRequestedAsync(runId, tenantId, now).ConfigureAwait(false);
        }

        if (jobStoreFailure is not null && !registered && run.Status == RunStatus.Queued)
        {
            // The job may be the only thing that holds this run, and it could not be cancelled.
            ExceptionDispatchInfo.Capture(jobStoreFailure).Throw();
        }

        var joblessQueuedWorkflow = !jobCanceled
            && !registered
            && run.Status == RunStatus.Queued
            && run.Kind == RunKind.Workflow
            && await _jobs.GetAsync(tenantId, runId, cancellationToken).ConfigureAwait(false) is null
            && !await WorkflowRunJobWriter.HasEventAsync(_runs, runId, cancellationToken).ConfigureAwait(false);

        if ((jobCanceled || joblessQueuedWorkflow) && !registered && run.Status == RunStatus.Queued)
        {
            // The worker never picked the job up, so no recorder will ever close this row. The job is already cancelled, and
            // a caller that goes away now must not leave the row Queued.
            var closedHere = await closure.CloseAsync(
                new RunClosureRequest
                {
                    // `run` came from a read already FILTERED by tenant; the expected tenant is its own record.
                    RunId = runId,
                    TenantId = run.TenantId,
                    Status = RunStatus.Canceled,
                },
                CancellationToken.None).ConfigureAwait(false);

            if (!closedHere)
            {
                return await EndedFirstAsync(run).ConfigureAwait(false);
            }

            await WriteAuditAsync(tenantId, runId, reason).ConfigureAwait(false);

            return new RunCancellationResult
            {
                Outcome = RunCancellationOutcome.Canceled,
                Run = await ReadClosedAsync(run with { Status = RunStatus.Canceled, CompletedAt = now, CancelRequestedAt = run.CancelRequestedAt ?? now })
                    .ConfigureAwait(false),
            };
        }

        if (jobCanceled || registered)
        {
            await WriteAuditAsync(tenantId, runId, reason).ConfigureAwait(false);

            // Cancellation was only REQUESTED: the source's cancel is not a guarantee, and the run sees the token at its
            // next check point. The final status is read from the store.
            return new RunCancellationResult
            {
                Outcome = RunCancellationOutcome.Requested,
                Run = run with { CancelRequestedAt = run.CancelRequestedAt ?? now },
            };
        }

        // Neither this process nor a queued job holds the run: it executes on another instance, or it ended a moment ago.
        // The request goes onto the row and the owner reads it on its heartbeat. Without reconciliation no heartbeat runs,
        // nobody would read the row, and "requested" would be a promise the system does not keep.
        if (!reconciliation.CurrentValue.Enabled)
        {
            return new RunCancellationResult { Outcome = RunCancellationOutcome.NotReachable, Run = run };
        }

        if (!await _runs.RequestCancellationAsync(runId, tenantId, now, cancellationToken).ConfigureAwait(false))
        {
            // The row left Running/Queued between the read and the write: the run ended first.
            return new RunCancellationResult { Outcome = RunCancellationOutcome.AlreadyEnded, Run = run };
        }

        await WriteAuditAsync(tenantId, runId, reason).ConfigureAwait(false);

        return new RunCancellationResult
        {
            Outcome = RunCancellationOutcome.Requested,
            Run = run with { CancelRequestedAt = run.CancelRequestedAt ?? now },
        };
    }

    /// <summary>Cancels a run that waits for a person: closes what it waits on, then the run itself.</summary>
    private async ValueTask<RunCancellationResult> CancelWaitingAsync(
        RunRecord run,
        string tenantId,
        string? reason,
        CancellationToken cancellationToken)
    {
        var now = Now();
        var waitsOnWorkflowRequests = run.Kind == RunKind.Workflow && run.Status == RunStatus.AwaitingInput;

        if (waitsOnWorkflowRequests)
        {
            await CloseWorkflowRequestsAsync(run, tenantId, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // The agent's pending tool approvals. A decision that is made first wins its approval.
            await _approvals.CloseByRunAsync(run.Id, now, cancellationToken).ConfigureAwait(false);

            // A decision that was made first queued a run to carry it out, and the run that asked stays AwaitingApproval
            // for good: the run to cancel is the one that carries the decision out. A decision whose run is not there yet is
            // left to the resume, which refuses a run that was cancelled (ApprovalResumeJobHandler).
            var carrying = await FindDecisionRunsAsync(run.Id, tenantId, cancellationToken).ConfigureAwait(false);

            if (carrying.Count > 0)
            {
                return await CancelDecisionRunsAsync(run, carrying, tenantId, reason, cancellationToken).ConfigureAwait(false);
            }
        }

        // Read again, after what the run waits on is closed: something else may have ended the run meanwhile (the expiry of
        // the request that was just closed), and a close that replaced that would erase what it recorded.
        var current = await _runs.GetRunAsync(run.Id, cancellationToken).ConfigureAwait(false);

        if (current is null || current.Status is not (RunStatus.AwaitingInput or RunStatus.AwaitingApproval))
        {
            return new RunCancellationResult { Outcome = RunCancellationOutcome.AlreadyEnded, Run = current ?? run };
        }

        // The requests and approvals are closed already, so a caller that goes away now must not leave the run waiting for them.
        // The request is stamped first, so the sinks that hear the end read who stopped the run.
        await TryStampCancelRequestedAsync(current.Id, tenantId, now).ConfigureAwait(false);

        if (!await closure.CloseAsync(
                new RunClosureRequest
                {
                    RunId = current.Id,
                    TenantId = current.TenantId,
                    Status = RunStatus.Canceled,
                    Row = current,
                },
                CancellationToken.None).ConfigureAwait(false))
        {
            return await EndedFirstAsync(current).ConfigureAwait(false);
        }

        if (waitsOnWorkflowRequests)
        {
            await CancelStartedAnswersAsync(current.Id, tenantId).ConfigureAwait(false);
        }

        await WriteAuditAsync(tenantId, current.Id, reason).ConfigureAwait(false);

        return new RunCancellationResult
        {
            Outcome = RunCancellationOutcome.Canceled,
            Run = await ReadClosedAsync(current with { Status = RunStatus.Canceled, CompletedAt = now, CancelRequestedAt = current.CancelRequestedAt ?? now })
                .ConfigureAwait(false),
        };
    }

    /// <summary>Finds the runs that carry out the decisions made on the approvals of a run that asked for them.</summary>
    private async ValueTask<List<RunRecord>> FindDecisionRunsAsync(Guid askingRunId, string tenantId, CancellationToken cancellationToken)
    {
        var found = new List<RunRecord>();

        foreach (var approval in await _approvals.ListByRunAsync(askingRunId, cancellationToken).ConfigureAwait(false))
        {
            if (approval.Status is not (ApprovalStatus.Approved or ApprovalStatus.Rejected))
            {
                continue;
            }

            var carrying = await _runs.GetRunAsync(ApprovalResumeRun.IdFor(approval), cancellationToken).ConfigureAwait(false);

            if (carrying is not null && string.Equals(carrying.TenantId, tenantId, StringComparison.Ordinal))
            {
                found.Add(carrying);
            }
        }

        return found;
    }

    /// <summary>
    /// Cancels the runs that carry out decisions, each the way its status asks. A run that carries a decision can ask for
    /// an approval itself, so the chain is followed to the run that is at its end.
    /// </summary>
    /// <returns>The result that tells the caller the most: a run that could not be reached, then a request, then a cancel.</returns>
    private async ValueTask<RunCancellationResult> CancelDecisionRunsAsync(
        RunRecord askingRun,
        List<RunRecord> carrying,
        string tenantId,
        string? reason,
        CancellationToken cancellationToken)
    {
        RunCancellationResult? chosen = null;

        foreach (var run in carrying)
        {
            // A queued run with no job is a hand-off that stopped between its two writes: no worker will ever take it.
            var result = run.Status == RunStatus.Queued
                && await _jobs.GetAsync(tenantId, run.Id, cancellationToken).ConfigureAwait(false) is null
                    ? await CancelHandoffAsync(askingRun, run, tenantId, reason, cancellationToken).ConfigureAwait(false)
                    : await CancelByStatusAsync(run, tenantId, reason, cancellationToken).ConfigureAwait(false);

            if (chosen is null || Rank(result.Outcome) > Rank(chosen.Outcome))
            {
                chosen = result;
            }
        }

        return chosen ?? throw new InvalidOperationException("No run carries a decision.");
    }

    /// <summary>
    /// Cancels a decision whose hand-off stopped between the write of its run and the write of its job: closes the run that
    /// asked and the run that carries the decision, in that order.
    /// </summary>
    /// <remarks>
    /// The run that asked closes first, so that a resume that takes the job from here on finds it cancelled and refuses it
    /// (<see cref="ApprovalResumeJobHandler"/>), and the run that carries the decision is closed second, so that the same
    /// resume finds nothing left to close. Without the first, the repeat of the decision writes the job, the resume sees a run
    /// that is still waiting, and the approved tool runs after the person asked for the work to stop.
    /// </remarks>
    private async ValueTask<RunCancellationResult> CancelHandoffAsync(
        RunRecord askingRun,
        RunRecord carrying,
        string tenantId,
        string? reason,
        CancellationToken cancellationToken)
    {
        var asking = await _runs.GetRunAsync(askingRun.Id, cancellationToken).ConfigureAwait(false);

        if (asking is { Status: RunStatus.AwaitingInput or RunStatus.AwaitingApproval })
        {
            await TryStampCancelRequestedAsync(asking.Id, tenantId, Now()).ConfigureAwait(false);

            // Another party may close the run that asked first (an expiry); its end is then the one on record, and this call
            // records nothing for it.
            if (await closure.CloseAsync(
                    new RunClosureRequest { RunId = asking.Id, TenantId = asking.TenantId, Status = RunStatus.Canceled, Row = asking },
                    CancellationToken.None).ConfigureAwait(false))
            {
                await WriteAuditAsync(tenantId, asking.Id, reason).ConfigureAwait(false);
            }
        }

        // The hand-off may have written the job in the meantime: the queue holds the run now, and it is cancelled the way a
        // queued run is.
        if (await _jobs.GetAsync(tenantId, carrying.Id, cancellationToken).ConfigureAwait(false) is not null)
        {
            return await CancelActiveAsync(carrying, tenantId, reason, cancellationToken).ConfigureAwait(false);
        }

        var current = await _runs.GetRunAsync(carrying.Id, cancellationToken).ConfigureAwait(false);

        if (current is not { Status: RunStatus.Queued })
        {
            return new RunCancellationResult { Outcome = RunCancellationOutcome.AlreadyEnded, Run = current ?? carrying };
        }

        var now = Now();

        await TryStampCancelRequestedAsync(current.Id, tenantId, now).ConfigureAwait(false);

        // 🚨 The resume can take the job the repeat of the decision wrote, find the run that asked cancelled and close this run
        // too, between the read above and this close. The store closes the row for one of the two: the one that comes second
        // writes no closing event, tells no sink and records no audit entry, and says the run had ended.
        if (!await closure.CloseAsync(
                new RunClosureRequest { RunId = current.Id, TenantId = current.TenantId, Status = RunStatus.Canceled, Row = current },
                CancellationToken.None).ConfigureAwait(false))
        {
            return await EndedFirstAsync(current).ConfigureAwait(false);
        }

        await WriteAuditAsync(tenantId, current.Id, reason).ConfigureAwait(false);

        return new RunCancellationResult
        {
            Outcome = RunCancellationOutcome.Canceled,
            Run = await ReadClosedAsync(current with { Status = RunStatus.Canceled, CompletedAt = now, CancelRequestedAt = current.CancelRequestedAt ?? now })
                .ConfigureAwait(false),
        };
    }

    /// <summary>Reads the row this call just closed, so the result is the run as the call left it.</summary>
    /// <param name="expected">What the row is expected to hold; returned when the read fails or finds nothing.</param>
    /// <returns>The stored row; <paramref name="expected"/> when it cannot be read.</returns>
    /// <remarks>
    /// The close adds its event to the run's count and stamps the end with its own clock, so a row built before it differs
    /// from the stored one. The read has a budget of its own, not the caller's token: the run is closed, and a caller that
    /// went away must not turn that into a failure (a repeat would read <see cref="RunCancellationOutcome.AlreadyEnded"/>).
    /// A row another closer wrote last is what is returned: the stored row is the answer, whoever wrote it.
    /// </remarks>
    private async ValueTask<RunRecord> ReadClosedAsync(RunRecord expected)
    {
        using var budget = new CancellationTokenSource(AfterCloseBudget, Clock);

        try
        {
            if (await _runs.GetRunAsync(expected.Id, budget.Token).ConfigureAwait(false) is { } stored)
            {
                return stored;
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Run {RunId} was cancelled, but its closed row could not be read back.", expected.Id);

            return expected;
        }

        _logger.LogWarning("Run {RunId} was cancelled, but its closed row was not found when it was read back.", expected.Id);

        return expected;
    }

    /// <summary>The answer to a close the store left alone: another party closed the run first, and the stored row says how.</summary>
    /// <param name="read">The row as this call read it before the close; returned when the stored one cannot be read.</param>
    /// <returns>An <see cref="RunCancellationOutcome.AlreadyEnded"/> result with the stored row.</returns>
    private async ValueTask<RunCancellationResult> EndedFirstAsync(RunRecord read)
        => new() { Outcome = RunCancellationOutcome.AlreadyEnded, Run = await ReadClosedAsync(read).ConfigureAwait(false) };

    private static int Rank(RunCancellationOutcome outcome) => outcome switch
    {
        RunCancellationOutcome.NotReachable => 3,
        RunCancellationOutcome.Requested => 2,
        RunCancellationOutcome.Canceled => 1,
        _ => 0,
    };

    /// <summary>Closes the open requests of a waiting workflow, and the steps that wait for a tool approval nobody answered.</summary>
    private async ValueTask CloseWorkflowRequestsAsync(
        RunRecord run,
        string tenantId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_requests is null)
        {
            return;
        }

        // The rows and the steps are read through the tenant context, which is the run's tenant: the run was found in it.
        var rows = await _requests.ListByRunAsync(run.Id, cancellationToken).ConfigureAwait(false);

        await _requests.CloseByRunAsync(run.Id, now, cancellationToken).ConfigureAwait(false);

        // A step whose approval nobody answered would stay AwaitingApproval for good, though the workflow that waited for it
        // is over. It is closed before the run, so that a close that fails is tried again while the run still waits.
        await WorkflowWaitingSteps
            .CloseAsync(_runs, closure, tenantId, run.Id, rows, RunStatus.Canceled, error: null, cancelRequestedAt: now, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels the runs that answers to the cancelled run started and that are still in flight: an answer that was recorded a
    /// moment before the run was closed has opened its run, and that run would continue work nobody wants any more.
    /// </summary>
    private async ValueTask CancelStartedAnswersAsync(Guid sourceRunId, string tenantId)
    {
        // The run is closed already: the sweep is not the caller's to abandon. It has a budget of its own.
        using var budget = new CancellationTokenSource(AfterCloseBudget, Clock);
        var cancellationToken = budget.Token;

        try
        {
            var answers = await _responses.ListBySourceRunAsync(sourceRunId, cancellationToken).ConfigureAwait(false);

            foreach (var answer in answers)
            {
                if (answer.Status == WorkflowResponseStatus.Abandoned)
                {
                    continue;
                }

                var started = await _runs.GetRunAsync(answer.ResponseRunId, cancellationToken).ConfigureAwait(false);

                if (started is { Status: RunStatus.Queued or RunStatus.Running })
                {
                    var result = await CancelActiveAsync(started, tenantId, reason: null, cancellationToken).ConfigureAwait(false);

                    if (result.Outcome == RunCancellationOutcome.NotReachable)
                    {
                        _logger.LogWarning(
                            "Run {RunId} was cancelled, but the run {StartedRunId} its answer started is held by no process that this one can reach.",
                            sourceRunId,
                            started.Id);
                    }
                }
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken) || budget.IsCancellationRequested)
        {
            // The run is closed already. A failure here leaves an answer's run to its own end; it is not the caller's to retry.
            _logger.LogWarning(
                exception,
                "Run {RunId} was cancelled, but the runs its answers started could not all be cancelled.",
                sourceRunId);
        }
    }

    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    private DateTimeOffset Now() => Clock.GetUtcNow();

    /// <summary>Whether this process executes the run, asked without cancelling it; <see langword="false"/> when the registry cannot say.</summary>
    private bool HeldHere(Guid runId, string tenantId)
        => cancellations is RunCancellationRegistry registry && registry.Holds(runId, tenantId);

    /// <summary>
    /// Writes on the run's row that somebody asked for the cancellation, so that a sink or a reader of the closed run can tell
    /// it from a stop nobody asked for. The store keeps the first time.
    /// </summary>
    /// <returns><see langword="true"/> when the row carries the request.</returns>
    /// <remarks>
    /// The stamp is a record, not the cancellation: a store that cannot write it is logged and the cancel goes on. A store
    /// that answers <see langword="false"/> holds a run that has ended already; the close that follows finds that out itself.
    /// It runs on a budget of its own and not on the caller's token: it comes after the job may be cancelled and before the
    /// row is closed, and a caller that goes away in between must not leave a cancelled job beside a row that stays open.
    /// </remarks>
    private async ValueTask<bool> TryStampCancelRequestedAsync(Guid runId, string tenantId, DateTimeOffset at)
    {
        using var budget = new CancellationTokenSource(AfterCloseBudget, Clock);

        try
        {
            return await _runs.RequestCancellationAsync(runId, tenantId, at, budget.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, budget.Token) || budget.IsCancellationRequested)
        {
            _logger.LogWarning(
                exception,
                "Could not record on run {RunId} that its cancellation was requested; the run is canceled anyway.",
                runId);

            return false;
        }
    }

    /// <summary>Writes the audit entry on the budget of what follows a close, not on the caller's token: the run is cancelled already.</summary>
    private async ValueTask WriteAuditAsync(string tenantId, Guid runId, string? reason)
    {
        if (reason is not null && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Run {RunId} cancellation requested. Reason: {Reason}", runId, reason);
        }

        using var budget = new CancellationTokenSource(AfterCloseBudget, Clock);

        try
        {
            await AuditRecorder.WriteAsync(
                audit.Log,
                audit.Actors,
                _logger,
                audit.Metrics,
                tenantId,
                action: AuditAction,
                entity: $"run:{runId}",
                before: null,
                after: reason is null ? null : ReasonJson(reason),
                budget.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, budget.Token) || budget.IsCancellationRequested)
        {
            // The run is cancelled and cannot be asked again: a call that throws here would tell the caller it failed, and the
            // retry would find the run over and write nothing. The entry is lost, and the log says so.
            _logger.LogWarning(
                exception,
                "Run {RunId} was cancelled, but its audit entry was not written within {Budget}.",
                runId,
                AfterCloseBudget);
        }
    }

    /// <summary>Writes <c>{"reason":"..."}</c> by hand: this assembly serializes without reflection.</summary>
    private static string ReasonJson(string reason)
    {
        var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("reason", reason);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

/// <summary>The stores a cancellation reads and closes through.</summary>
/// <param name="Runs">The run store.</param>
/// <param name="Jobs">The queue: the job of a queued run carries the run's identifier.</param>
/// <param name="Approvals">The pending tool approvals of a run that waits.</param>
/// <param name="Responses">The answers a waiting workflow run was given.</param>
/// <param name="Requests">The inbox of a workflow's open requests; <see langword="null"/> when none is registered.</param>
internal sealed record RunCancellationStores(
    IRunStore Runs,
    IJobStore Jobs,
    IPendingApprovalStore Approvals,
    IWorkflowResponseStore Responses,
    IWorkflowRequestStore? Requests);

/// <summary>What the audit entry of a cancellation is written with.</summary>
/// <param name="Log">The audit log.</param>
/// <param name="Actors">The resolver of the actor the entry names.</param>
/// <param name="Metrics">The metric set that counts a failed write.</param>
internal sealed record RunCancellationAudit(IAuditLog Log, IAuditActorResolver Actors, TraconMetrics Metrics);
