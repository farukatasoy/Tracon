using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

// Runs one leased attempt: opens the job's scope and run, and closes a job that
// cannot run (unregistered handler, open queued run, open eval run).
internal sealed partial class JobWorkerBackgroundService
{
    private async Task ExecuteAttemptAsync(
        JobRecord job,
        TraconSchedulingOptions options,
        long leaseRequestedAt,
        CancellationToken stoppingToken)
    {
        // 🚨 The attempt's span is opened HERE, in the body that owns the attempt, never in a helper: an Activity written
        // to Activity.Current by an async helper does not flow back to its caller, so a span opened there would be gone
        // before the handler ran and the runs the handler starts would begin their own trace. Everything below runs under
        // this span, the handler among it.
        //
        // The span is a ROOT on purpose: Activity.Current here is whatever the worker's own loop inherited when the host
        // started, and a job is not that caller's work. The trace the job was queued under is not kept. Clearing the
        // ambient span is the only way to start a root: a default parent context means "none given", and the current span
        // is used. The write stays inside this method's own flow; the lease loop that called it keeps its value.
        Activity.Current = null;

        using var span = ActivitySource.StartActivity(TraconDiagnostics.JobActivityName, ActivityKind.Consumer);

        JobSpan.Describe(span, job, registry.TryGetHandlerType(job.HandlerKey, out _) ? job.HandlerKey : UnregisteredHandlerKeyTag);

        try
        {
            await ExecuteJobAsync(job, options, leaseRequestedAt, span, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            // An attempt that left no outcome (a store that did not answer, a stop in the middle of the write) still ends
            // with one, so no span reads as a job that is still running.
            JobSpan.Seal(span);
        }
    }

    private async Task ExecuteJobAsync(
        JobRecord job,
        TraconSchedulingOptions options,
        long leaseRequestedAt,
        Activity? span,
        CancellationToken stoppingToken)
    {
        var now = _clock.GetUtcNow();

        // MONOTONIC clock, not the wall clock: a clock adjustment mid-attempt
        // must not be able to produce a negative duration.
        var startedAt = _clock.GetTimestamp();

        if (!registry.TryGetHandlerType(job.HandlerKey, out var handlerType))
        {
            var unknownKeyRef = SafeErrorText.NewCorrelationId();

            // 🚨 The raw key goes to the LOG, never to the persisted message:
            // a key nobody registered may have come from an untrusted source,
            // and ErrorMessage is read back over HTTP and shown in the UI.
            if (logger is not null && logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(
                    "Job {JobId} carries the handler key '{HandlerKey}', which no IJobHandler is registered for. (ref: {CorrelationId})",
                    job.Id,
                    job.HandlerKey,
                    unknownKeyRef);
            }

            // 🚨 The metric tag is a CONSTANT here, not the key. The registered
            // key set is fixed at host start and therefore bounded, but a key
            // nobody registered is arbitrary text from an untrusted source --
            // publishing it would give the tag unbounded cardinality, the same
            // hazard ResolveLaneTag guards for lanes. The raw key is in the log,
            // under the same correlation id.
            await FailWithoutRunningAsync(
                job,
                span,
                JobErrorCodes.UnknownHandlerKey,
                unknownKeyRef,
                now,
                startedAt,
                UnregisteredHandlerKeyTag,
                CallBudgetOf(options.LeaseDuration),
                stoppingToken).ConfigureAwait(false);

            return;
        }

        // The lease query re-leases a job whose lease ran out and
        // counts the attempt, but only the handler-failure path below compared
        // the count with the limit. A worker that died mid-job (crash, SIGKILL,
        // a lost lease) therefore had its job run again with no limit — even
        // under MaxAttempts = 1, the promise a queued agent run is made with.
        // The check sits here, in the worker, not in each store's lease query:
        // the global default is not in the database, and a third-party store
        // gets the same guarantee.
        var maxAttempts = EffectiveMaxAttempts(job, options);

        if (job.Attempt > maxAttempts)
        {
            var exhaustedRef = SafeErrorText.NewCorrelationId();

            if (logger is not null && logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(
                    "Job {JobId} was leased again after its lease ran out, and attempt {Attempt} is past its limit of {MaxAttempts}; it is failed without running. (ref: {CorrelationId})",
                    job.Id,
                    job.Attempt,
                    maxAttempts,
                    exhaustedRef);
            }

            await FailWithoutRunningAsync(
                job,
                span,
                JobErrorCodes.AttemptsExhausted,
                exhaustedRef,
                now,
                startedAt,
                job.HandlerKey,
                CallBudgetOf(options.LeaseDuration),
                stoppingToken).ConfigureAwait(false);

            return;
        }

        // 🚨 The ambient tenant is opened HERE, in the method that owns the
        // whole execution, not inside the helper below: an AsyncLocal write
        // made in an async helper does not flow back to its caller. It also has
        // to precede the container call -- a scoped dependency may read
        // ITenantContext while it is being constructed.
        using var tenantScope = AmbientTenantScope.Begin(job.TenantId);

        // The host's own tenant scope, opened next to Tracon's, in this same body for the same reason: a value the host
        // writes to an AsyncLocal does not come back from an async helper. A host that throws leaves nobody to own the
        // job's outcome, so it is closed here as a job that never reached its handler.
        //
        // Host code runs off the lease loop: this method starts on the loop's thread, and a Begin that waits (a tenant
        // lookup) would hold every lane and every tenant behind it. The yield moves the rest of this job's flow to the
        // pool with the values already written, Tracon's own scope among them, so nothing else changes.
        IDisposable? hostScope = null;

        try
        {
            if (tenancy?.HostScope is { } hostTenantScope)
            {
                await Task.Yield();

                // The canonical form Tracon's own scope holds, whatever spelling the store handed back.
                hostScope = hostTenantScope.Begin(AmbientTenantScope.Normalize(job.TenantId));
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
        {
            var scopeRef = SafeErrorText.NewCorrelationId();

            if (logger is not null && logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(
                    exception,
                    "The host's tenant scope could not be opened for job {JobId}. (ref: {CorrelationId})",
                    job.Id,
                    scopeRef);
            }

            await FailWithoutRunningAsync(
                job,
                span,
                JobErrorCodes.HostTenantScopeFailed,
                scopeRef,
                _clock.GetUtcNow(),
                startedAt,
                job.HandlerKey,
                CallBudgetOf(options.LeaseDuration),
                stoppingToken).ConfigureAwait(false);

            return;
        }

        using var hostScopeEnd = new HostScopeEnd(hostScope, logger, job.Id, stoppingToken);

        // 🚨 One scope per EXECUTION, not per process: two jobs running in
        // parallel, and two attempts of the same job, each get their own
        // handler instance and their own scoped dependencies. The scope stays
        // open until ExecuteAsync returns.
        var scope = scopeFactory.CreateAsyncScope();

        await using (scope.ConfigureAwait(false))
        {
            IJobHandler handler;

            try
            {
                handler = (IJobHandler)scope.ServiceProvider.GetRequiredService(handlerType);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
            {
                // 🚨 Before the handler resolves, NOTHING owns the job's outcome:
                // the attempt limit lives in ExecuteWithHandlerAsync's catch, and
                // the caller of this method only logs. Letting an activation
                // failure escape would leave the job re-leased forever, once per
                // lease expiry, with no terminal status. A missing dependency is a
                // configuration mistake, so retrying cannot help either — fail it.
                var activationRef = SafeErrorText.NewCorrelationId();

                if (logger is not null && logger.IsEnabled(LogLevel.Error))
                {
                    logger.LogError(
                        exception,
                        "The job handler registered for '{HandlerKey}' could not be constructed. (ref: {CorrelationId})",
                        job.HandlerKey,
                        activationRef);
                }

                await FailWithoutRunningAsync(
                    job,
                    span,
                    JobErrorCodes.HandlerActivationFailed,
                    activationRef,
                    _clock.GetUtcNow(),
                    startedAt,
                    job.HandlerKey,
                    CallBudgetOf(options.LeaseDuration),
                    stoppingToken).ConfigureAwait(false);

                return;
            }

            await ExecuteWithHandlerAsync(job, handler, options, startedAt, leaseRequestedAt, span, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Closes a job that never reached its handler, and counts the attempt.
    /// </summary>
    /// <param name="job">The leased job.</param>
    /// <param name="span">The attempt's span; it is given its outcome here.</param>
    /// <param name="code">The stable code the job's error message starts with.</param>
    /// <param name="correlationId">The id of the log entry that carries the cause.</param>
    /// <param name="completedAt">The wall-clock completion time.</param>
    /// <param name="startedAt">The monotonic timestamp taken when the attempt started.</param>
    /// <param name="handlerKeyTag">
    /// The value to publish as the handler-key metric tag. The job's own key
    /// when it is registered; <see cref="UnregisteredHandlerKeyTag"/> when it
    /// is not, so an arbitrary key cannot give the tag unbounded cardinality.
    /// </param>
    /// <param name="callBudget">
    /// How long each store call may take (<see cref="CallBudgetOf"/>): no renewal runs here, so a call that never answers
    /// would hold the worker's slot for ever; see <see cref="CallWithinAsync{T}"/>.
    /// </param>
    /// <param name="stoppingToken">The worker's shutdown token.</param>
    private async Task FailWithoutRunningAsync(
        JobRecord job,
        Activity? span,
        string code,
        string correlationId,
        DateTimeOffset completedAt,
        long startedAt,
        string handlerKeyTag,
        TimeSpan callBudget,
        CancellationToken stoppingToken)
    {
        var errorMessage = JobErrorCodes.Format(code, correlationId);
        var completion = new JobCompletion
        {
            Status = JobStatus.Failed,
            CompletedAt = completedAt,
            ErrorMessage = errorMessage,
        };

        var closed = await CallWithinAsync(
            job,
            "completion without running",
            ct => jobStore.CompleteAsync(LeaseOf(job), completion, ct),
            callBudget,
            stoppingToken).ConfigureAwait(false);

        if (!closed)
        {
            // Not closed: the job was cancelled in the meantime, or its lease went to
            // another worker, which counts and publishes the outcome itself.
            if (await IsCancelledAfterRefusalAsync(job, "fail it", callBudget, stoppingToken).ConfigureAwait(false))
            {
                JobSpan.End(span, JobSpan.Cancelled);
                RecordJobMetric(job, JobStatus.Cancelled, startedAt, handlerKeyTag);
                await CloseOpenEvalRunAsync(job, EvalRunStatus.Cancelled).ConfigureAwait(false);
            }
            else
            {
                JobSpan.End(span, JobSpan.LeaseLost);
            }

            return;
        }

        JobSpan.End(span, JobSpan.Failed, errorCode: code);
        RecordJobMetric(job, JobStatus.Failed, startedAt, handlerKeyTag);

        // The handler is what moves a queued run's row on and closes it when it fails; this job never reached it.
        await CloseQueuedRunAsync(job, code, correlationId).ConfigureAwait(false);
        await CloseOpenEvalRunAsync(job, EvalRunStatus.Failed).ConfigureAwait(false);
        await PublishJobOutcomeAsync(job, JobStatus.Failed, errorMessage, stoppingToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes the <see cref="RunStatus.Queued"/> row of the run a job carried when the worker failed that job without
    /// calling its handler, so a run the <c>202</c> promised does not stay <c>Queued</c> for ever.
    /// </summary>
    /// <param name="job">The job just failed.</param>
    /// <param name="code">The job error code.</param>
    /// <param name="correlationId">The id of the log entry that carries the cause.</param>
    private async Task CloseQueuedRunAsync(JobRecord job, string code, string correlationId)
    {
        try
        {
            var scope = scopeFactory.CreateAsyncScope();

            await using (scope.ConfigureAwait(false))
            {
                // A host without a run store (a unit test of the worker) has no row to close. The container registers the
                // closer that reaches the sinks; a host that registered only a run store gets one that writes the store alone.
                var closure = scope.ServiceProvider.GetService<RunClosure>()
                    ?? (scope.ServiceProvider.GetService<IRunStore>() is { } runStore ? RunClosure.For(runStore, _clock, logger) : null);

                if (closure is not null)
                {
                    await QueuedRunPlaceholder
                        .CloseWhenJobFailsWithoutRunningAsync(closure, job, code, correlationId, logger)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Job {JobId} failed without running; its queued run row could not be looked up. (ref: {CorrelationId})", job.Id, correlationId);
            }
        }
    }

    /// <summary>
    /// Closes the eval run of an eval job the worker ended for good while the run was still open, so a client that polls it
    /// does not wait for ever.
    /// </summary>
    /// <param name="job">The job just ended.</param>
    /// <param name="status">The status the run closes with: failed, or cancelled.</param>
    /// <remarks>
    /// An attempt the worker retries leaves its eval run open, because the next attempt may still complete it. The handler
    /// closes the run on its last attempt, but not every last attempt reaches the handler: the worker fails a job whose
    /// attempts ran out without calling it, and a time limit or a stop ends the handler before its own close. A job cancelled
    /// while it was leased or running is closed here as cancelled on every path that sees the cancel: the handler saw it
    /// only as its token falling and wrote nothing. A run that is already closed (the handler's own close, a completed
    /// retry) is left as it is. A failure here is logged and changes nothing about the job.
    /// </remarks>
    private async Task CloseOpenEvalRunAsync(JobRecord job, EvalRunStatus status)
    {
        if (!string.Equals(job.HandlerKey, JobHandlerKeys.Eval, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var scope = scopeFactory.CreateAsyncScope();

            await using (scope.ConfigureAwait(false))
            {
                if (scope.ServiceProvider.GetService<IEvalStore>() is not { } evalStore
                    || await evalStore.GetRunByJobIdAsync(job.TenantId, job.Id, CancellationToken.None).ConfigureAwait(false)
                        is not { Status: EvalRunStatus.Pending or EvalRunStatus.Running } open)
                {
                    return;
                }

                await evalStore.CompleteRunAsync(
                    new EvalRunCompletion
                    {
                        EvalRunId = open.Id,
                        Status = status,
                        CompletedAt = _clock.GetUtcNow(),
                        Total = open.Total,
                        Passed = 0,
                        Failed = status == EvalRunStatus.Failed ? open.Total : 0,
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Job {JobId} ended; its open eval run could not be closed.", job.Id);
            }
        }
    }

    /// <summary>
    /// Ends the host's scope when the job's execution ends. A scope that throws on <c>Dispose</c> is logged and changes
    /// nothing about the job: the host's mistake must not undo a result the job already wrote.
    /// </summary>
    private sealed class HostScopeEnd(IDisposable? scope, ILogger? logger, Guid jobId, CancellationToken stoppingToken) : IDisposable
    {
        public void Dispose()
        {
            if (scope is null)
            {
                return;
            }

            try
            {
                scope.Dispose();
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
            {
                if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(exception, "The host's tenant scope threw when it ended for job {JobId}.", jobId);
                }
            }
        }
    }
}
