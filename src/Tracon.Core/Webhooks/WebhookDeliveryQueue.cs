using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>The source-generated JSON context for a webhook delivery job payload.</summary>
/// <remarks>
/// It is required for AOT compatibility. <c>Tracon.Core</c> does not use
/// reflection-based serialization.
/// </remarks>
[JsonSerializable(typeof(string[]))]
internal sealed partial class WebhookJobPayloadJsonContext : JsonSerializerContext;

/// <summary>Queues the job that sends one webhook delivery.</summary>
/// <remarks>
/// The publisher queues a delivery it has just created, and a redelivery queues one it has reopened. Delivery uses
/// the job queue, not a queue of its own, and a job that ended stays as it is: a redelivery is a new job.
/// </remarks>
internal static class WebhookDeliveryQueue
{
    private const int MaxWriteAttempts = 3;

    /// <summary>Writes the job for one delivery.</summary>
    /// <param name="jobStore">The job queue.</param>
    /// <param name="tenantId">The tenant of the delivery.</param>
    /// <param name="subscriptionName">The subscription the delivery goes to.</param>
    /// <param name="deliveryId">The delivery.</param>
    /// <param name="options">The webhook options; the retry ladder is the attempt limit.</param>
    /// <param name="now">The time the job is created and due.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    public static async ValueTask EnqueueAsync(
        IJobStore jobStore,
        string tenantId,
        string subscriptionName,
        Guid deliveryId,
        TraconWebhookOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Assign the payload. Otherwise, the field becomes `default(JsonElement)`
        // with ValueKind Undefined. `JsonElementConverter.Write` cannot serialize it
        // and throws InvalidOperationException, causing GET /api/jobs to return 500
        // for the full job list. This was detected by running the sample application.
        var jobPayload = JsonSerializer.SerializeToElement(
            new[] { deliveryId.ToString() },
            WebhookJobPayloadJsonContext.Default.StringArray);

        var job = new JobRecord
        {
            Id = TraconId.NewId(),
            TenantId = tenantId,
            HandlerKey = JobHandlerKeys.WebhookDelivery,
            TargetName = subscriptionName,
            Status = JobStatus.Pending,
            Payload = jobPayload,
            ScheduledFor = now,
            CreatedAt = now,
            MaxAttempts = Math.Max(1, options.RetryDelays.Count),
        };

        await RetryWriteAsync(
            async ct => { await jobStore.EnqueueAsync(job, [deliveryId.ToString()], ct).ConfigureAwait(false); },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs a store write, and runs it again at once when it fails for a reason other than cancellation.</summary>
    /// <param name="write">The write.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    public static async ValueTask RetryWriteAsync(
        Func<CancellationToken, ValueTask> write,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await write(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (attempt < MaxWriteAttempts && OperationCancellation.IsFailure(exception, cancellationToken))
            {
                // Retry immediately for transient store glitches without blocking on a timer.
            }
        }
    }
}
