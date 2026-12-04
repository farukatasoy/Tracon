using Microsoft.Extensions.Logging;

namespace Tracon;

// Publishes the outcome of a job as a webhook and records it as a metric.
internal sealed partial class JobWorkerBackgroundService
{
    /// <summary>
    /// Publishes <c>job.completed</c> or <c>job.failed</c> for a job that just
    /// reached that status.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A cancelled job publishes nothing, the same as a cancelled run. A
    /// webhook delivery job publishes nothing either: its own event would queue
    /// another delivery job for it, without end.
    /// </para>
    /// <para>
    /// The item counts come from a fresh read of the job; when that read fails
    /// the leased copy's counts are sent. A failure here is logged and changes
    /// nothing about the job (observability must not break functionality).
    /// </para>
    /// </remarks>
    // The job.* events were documented and accepted on subscribe, but no
    // code published them.
    private async Task PublishJobOutcomeAsync(JobRecord job, JobStatus status, string? errorMessage, CancellationToken stoppingToken, bool stopping = false)
    {
        if (webhookPublisher is null ||
            status is not (JobStatus.Completed or JobStatus.Failed) ||
            string.Equals(job.HandlerKey, JobHandlerKeys.WebhookDelivery, StringComparison.Ordinal))
        {
            return;
        }

        // A worker that is stopping publishes the event of a job it just completed (see FinalizeSucceededAsync) under a token
        // the stop did not cancel, bounded by StopCallBudget: the publisher takes no time limit of its own.
        var budget = stopping
            ? StopBudgetOf(CallBudgetOf(optionsMonitor.CurrentValue.LeaseDuration))
            : CallBudgetOf(optionsMonitor.CurrentValue.LeaseDuration);
        using var shutdownBound = stopping ? new CancellationTokenSource(budget, _clock) : null;
        var token = shutdownBound?.Token ?? stoppingToken;

        try
        {
            JobRecord latest;

            try
            {
                // No renewal runs any more: a read that never answered would hold the worker's slot for ever.
                latest = await CallWithinAsync(
                    job,
                    "outcome read",
                    ct => jobStore.GetAsync(job.TenantId, job.Id, ct),
                    budget,
                    token).ConfigureAwait(false) ?? job;
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, token))
            {
                latest = job;
            }

            var eventType = status == JobStatus.Completed ? WebhookEvents.JobCompleted : WebhookEvents.JobFailed;
            var payload = new WebhookEventPayload
            {
                OccurredAt = _clock.GetUtcNow(),
                Job = new WebhookJobSummary
                {
                    JobId = job.Id.ToString(),
                    Kind = job.HandlerKey,
                    TargetName = job.TargetName,
                    Status = status.ToString(),
                    TotalItems = latest.TotalItems,
                    DoneItems = latest.DoneItems,
                    FailedItems = latest.FailedItems,
                    Error = errorMessage,
                },
            };

            if (stopping)
            {
                // The publisher takes no time limit of its own, and a stopping worker cannot wait for one that does not
                // answer: the call is waited for as long as a store call of the stop is, and let go of after that.
                _ = await CallWithinAsync(
                    job,
                    "webhook publish",
                    ct => webhookPublisher.PublishAsync(job.TenantId, eventType, payload, ct),
                    budget,
                    token).ConfigureAwait(false);
            }
            else
            {
                await webhookPublisher.PublishAsync(job.TenantId, eventType, payload, token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, token) || shutdownBound is { IsCancellationRequested: true })
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "The webhook of job {JobId} could not be published.", job.Id);
            }
        }
    }

    /// <summary>
    /// Writes this attempt's outcome to <c>tracon.job.executions</c> and
    /// <c>tracon.job.duration</c>.
    /// </summary>
    /// <param name="job">The job whose attempt finished.</param>
    /// <param name="status">The terminal status reached.</param>
    /// <param name="startedAt">The monotonic timestamp taken when the attempt started.</param>
    /// <param name="handlerKeyTag">
    /// Overrides the handler-key tag. <see langword="null"/> publishes the job's
    /// own key, which is what every path that actually reached a handler does.
    /// </param>
    /// <remarks>
    /// Observability must not break functionality. The job is ALREADY finalized
    /// in the store by the time this runs; a listener callback that throws is
    /// logged and swallowed, never surfaced to the caller. The metric is
    /// written after the store call for the same reason: a job's completion
    /// never depends on a measurement succeeding.
    /// </remarks>
    private void RecordJobMetric(JobRecord job, JobStatus status, long startedAt, string? handlerKeyTag = null)
    {
        if (metrics is null)
        {
            return;
        }

        try
        {
            metrics.RecordJob(
                job.Lane,
                handlerKeyTag ?? job.HandlerKey,
                status,
                job.TenantId,
                _clock.GetElapsedTime(startedAt));
        }
        catch (Exception exception)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Could not record the job metric for {JobId}.", job.Id);
            }
        }
    }
}
