using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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

        var queued = new JobRecord
        {
            Id = TraconId.NewId(),
            TenantId = schedule.TenantId,
            ScheduleId = schedule.Id,
            HandlerKey = schedule.HandlerKey,
            Lane = LaneOf(schedule),
            TargetName = schedule.TargetName,
            Status = JobStatus.Pending,
            Payload = schedule.Payload,
            ScheduledFor = nextRunAt,
            CreatedAt = now,
        };

        // The schedule's payload is copied as written; an attribution envelope in it travels to the handler with the job.
        var items = JobPayload.Read(schedule.HandlerKey, schedule.Payload).Items;

        _ = await CallWithinAsync(job: null, "schedule enqueue", ct => jobStore.EnqueueAsync(queued, items, ct), budget, stoppingToken).ConfigureAwait(false);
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
