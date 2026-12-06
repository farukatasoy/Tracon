using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tracon;

// Drops due schedules into the job queue.
internal sealed partial class JobWorkerBackgroundService
{
    private async Task DispatchDueSchedulesAsync(CancellationToken stoppingToken)
    {
        var now = _clock.GetUtcNow();
        var budget = CallBudgetOf(optionsMonitor.CurrentValue.LeaseDuration);
        var due = await CallWithinAsync(job: null, "due-schedule list", ct => scheduleStore.ListDueAsync(now, ct), budget, stoppingToken).ConfigureAwait(false);

        foreach (var schedule in due)
        {
            // 🚨 The catch is PER ROW. The due list spans every tenant and a store gives it in no particular
            // order, so one row the worker cannot advance, with the failure thrown out of the loop, kept every row
            // behind it from dispatching on every tick: another tenant's schedules stopped for as long as the row
            // stayed. A row that fails costs that row its tick and nothing else.
            try
            {
                await DispatchScheduleAsync(schedule, now, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
            {
                if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(exception, "Schedule '{Name}' failed to dispatch; the other due schedules are unaffected.", schedule.Name);
                }
            }
        }
    }

    private async Task DispatchScheduleAsync(JobSchedule schedule, DateTimeOffset now, CancellationToken stoppingToken)
    {
        if (schedule.NextRunAt is not { } nextRunAt || schedule.Cron is not { Length: > 0 } cron)
        {
            return;
        }

        DateTimeOffset newNextRunAt;

        try
        {
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZone);
            newNextRunAt = CronExpression.Parse(cron).GetNextOccurrence(now, timeZone);
        }
        catch (Exception exception) when (
            exception is FormatException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Schedule '{Name}' could not be resolved; skipping this tick.", schedule.Name);
            }

            return;
        }

        // Another instance may have claimed the same schedule at the same
        // time; the job is only created if this instance's claim wins.
        var budget = CallBudgetOf(optionsMonitor.CurrentValue.LeaseDuration);
        var claimed = await CallWithinAsync(
            job: null,
            "schedule claim",
            ct => scheduleStore.TryClaimNextRunAsync(schedule.Id, nextRunAt, newNextRunAt, now, ct),
            budget,
            stoppingToken).ConfigureAwait(false);

        if (!claimed)
        {
            return;
        }

        // 🚨 Claimed first, so nextRunAt moves on and the row is not due again on the next tick; then nothing is queued. A
        // row for one of these keys was saved before the endpoint refused them, or written by code: either way it would run
        // one already-gated run again under the identity that run carries. The row is kept, for a person to delete.
        if (NeverSchedulableHandlerKeys.Contains(schedule.HandlerKey))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Schedule '{Name}' names the handler key '{HandlerKey}', which no schedule may fire; no job was queued. Delete the schedule.",
                    schedule.Name,
                    schedule.HandlerKey);
            }

            return;
        }

        // An eval job runs one item per case of its suite and needs its eval run row written before it: the eval run
        // endpoint's own start, not the payload's items.
        if (string.Equals(schedule.HandlerKey, JobHandlerKeys.Eval, StringComparison.Ordinal))
        {
            await DispatchEvalScheduleAsync(schedule, nextRunAt, budget, stoppingToken).ConfigureAwait(false);

            return;
        }

        // The user the schedule records is written over any user its payload names; its labels travel as written.
        var payload = JobPayload.Stamp(schedule.HandlerKey, schedule.Payload, schedule.UserId);

        var queued = new JobRecord
        {
            Id = TraconId.NewId(),
            TenantId = schedule.TenantId,
            ScheduleId = schedule.Id,
            HandlerKey = schedule.HandlerKey,
            Lane = LaneOf(schedule),
            TargetName = schedule.TargetName,
            Status = JobStatus.Pending,
            Payload = payload,
            ScheduledFor = nextRunAt,
            CreatedAt = now,
        };

        var items = JobPayload.Read(schedule.HandlerKey, payload).Items;

        _ = await CallWithinAsync(job: null, "schedule enqueue", ct => jobStore.EnqueueAsync(queued, items, ct), budget, stoppingToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts the eval run a claimed eval schedule fires (<see cref="EvalRunStarter"/>): its row first, then its job with one
    /// item per case. A refusal (no such suite, no cases, a payload with no suite name) costs the schedule this tick and is
    /// logged; <c>nextRunAt</c> has already moved on with the claim.
    /// </summary>
    /// <param name="schedule">The claimed schedule.</param>
    /// <param name="nextRunAt">The occurrence the claim took; the job is due then.</param>
    /// <param name="budget">How long the start may take.</param>
    /// <param name="stoppingToken">The worker's shutdown token.</param>
    /// <remarks>
    /// The schedule's tenant is opened HERE, in the method that makes the start's calls, not in a helper: an
    /// <c>AsyncLocal</c> write made in an async helper does not flow back to its caller, and the agent definition store
    /// reads the tenant from it (a version would be looked up in another tenant). The host's own tenant scope is opened next
    /// to it, as for a job, and the container scope after both, so a scoped dependency built from it sees the tenant.
    /// </remarks>
    private async Task DispatchEvalScheduleAsync(JobSchedule schedule, DateTimeOffset nextRunAt, TimeSpan budget, CancellationToken stoppingToken)
    {
        using var tenantScope = AmbientTenantScope.Begin(schedule.TenantId);

        IDisposable? hostScope = null;

        try
        {
            if (tenancy?.HostScope is { } hostTenantScope)
            {
                // Host code runs off the schedule loop, as for a job: a Begin that waits would hold every due schedule.
                await Task.Yield();

                hostScope = hostTenantScope.Begin(AmbientTenantScope.Normalize(schedule.TenantId));
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    exception,
                    "Eval schedule '{Name}': the host's tenant scope could not be opened; this tick is skipped.",
                    schedule.Name);
            }

            return;
        }

        try
        {
            var scope = scopeFactory.CreateAsyncScope();

            await using (scope.ConfigureAwait(false))
            {
                var services = scope.ServiceProvider;
                var payload = EvalJobPayload.TryRead(schedule.Payload);

                var started = await CallWithinAsync(
                    job: null,
                    "eval schedule start",
                    ct => EvalRunStarter.StartAsync(
                        schedule.TenantId,
                        payload,
                        schedule.UserId,
                        schedule.Id,
                        LaneOf(schedule),
                        nextRunAt,
                        services.GetRequiredService<IEvalStore>(),
                        jobStore,
                        services.GetRequiredService<IAgentCatalog>(),
                        services.GetRequiredService<IAgentDefinitionStore>(),
                        optionsMonitor.CurrentValue.MaxItemsPerJob,
                        _clock,
                        (ILogger?)logger ?? NullLogger.Instance,
                        ct),
                    budget,
                    stoppingToken).ConfigureAwait(false);

                if (started.Refusal is { } refusal && logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        "Eval schedule '{Name}' did not start a run of suite '{SuiteName}' ({Refusal}): {Detail} This tick is skipped.",
                        schedule.Name,
                        payload?.SuiteName,
                        refusal,
                        started.Detail);
                }
            }
        }
        finally
        {
            EndHostScope(hostScope, schedule, stoppingToken);
        }
    }

    /// <summary>Ends the host's tenant scope around an eval schedule's start; a scope that throws is logged.</summary>
    private void EndHostScope(IDisposable? hostScope, JobSchedule schedule, CancellationToken stoppingToken)
    {
        try
        {
            hostScope?.Dispose();
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "The host's tenant scope threw when it ended for eval schedule '{Name}'.", schedule.Name);
            }
        }
    }

    /// <summary>
    /// The lane a schedule's job is queued under (<see cref="ScheduledJobLane"/>): the schedule's own when it names one, and for
    /// a workflow schedule left in the default lane, the lane the host mapped the workflow to.
    /// </summary>
    /// <param name="schedule">The schedule that fired.</param>
    /// <returns>The lane to write on the job.</returns>
    /// <remarks>
    /// The map is reached through the container: the worker's constructor does not take it. The scope is built only for a
    /// schedule the map can change.
    /// </remarks>
    private string LaneOf(JobSchedule schedule)
    {
        if (!ScheduledJobLane.UsesWorkflowMap(schedule))
        {
            return schedule.Lane;
        }

        using var scope = scopeFactory.CreateScope();

        return ScheduledJobLane.Of(schedule, scope.ServiceProvider.GetService<IWorkflowLaneSource>());
    }
}
