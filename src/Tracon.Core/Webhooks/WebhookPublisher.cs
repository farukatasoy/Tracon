using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Publishes an event to its matching subscriptions. It creates the delivery record
/// and writes the delivery to the job queue.
/// </summary>
/// <remarks>
/// <para>
/// Delivery does <strong>not occur inside the request</strong>. A slow or unavailable
/// recipient must not slow the main run path, so publishing writes only two rows,
/// the delivery record and queue job, then returns.
/// </para>
/// <para>
/// The observability rule applies. If publishing fails, the caller is unaffected,
/// the error is logged, and the method returns <c>0</c>.
/// </para>
/// </remarks>
internal sealed class WebhookPublisher(
    IWebhookStore store,
    IJobStore jobStore,
    IOptionsMonitor<TraconWebhookOptions> optionsMonitor,
    TimeProvider? timeProvider = null,
    ILogger<WebhookPublisher>? logger = null) : IWebhookPublisher
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public async ValueTask<int> PublishAsync(
        string tenantId,
        string eventType,
        WebhookEventPayload payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(payload);

        var options = optionsMonitor.CurrentValue;

        if (!options.Enabled)
        {
            return 0;
        }

        try
        {
            var subscriptions = await store
                .FindForEventAsync(tenantId, eventType, cancellationToken)
                .ConfigureAwait(false);

            if (subscriptions.Count == 0)
            {
                return 0;
            }

            var now = _clock.GetUtcNow();
            var published = 0;

            foreach (var subscription in subscriptions)
            {
                var deliveryId = TraconId.NewId();

                var body = JsonSerializer.Serialize(
                    payload with
                    {
                        Event = eventType,
                        DeliveryId = deliveryId.ToString(),
                        TenantId = tenantId,
                        OccurredAt = payload.OccurredAt ?? now,
                    },
                    WebhookEventPayloadJsonContext.Default.WebhookEventPayload);

                var delivery = new WebhookDelivery
                {
                    Id = deliveryId,
                    SubscriptionId = subscription.Id,
                    TenantId = tenantId,
                    EventType = eventType,
                    Payload = body,
                    Status = WebhookDeliveryStatus.Pending,
                    CreatedAt = now,
                };

                await WebhookDeliveryQueue.RetryWriteAsync(
                    async ct => { _ = await store.CreateDeliveryAsync(delivery, ct).ConfigureAwait(false); },
                    cancellationToken).ConfigureAwait(false);

                await WebhookDeliveryQueue
                    .EnqueueAsync(jobStore, tenantId, subscription.Name, deliveryId, options, now, cancellationToken)
                    .ConfigureAwait(false);

                published++;
            }

            return published;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Could not publish webhook event: {EventType}/{TenantId}.", eventType, tenantId);
            }

            return 0;
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> HasSubscribersAsync(
        string tenantId,
        string eventType,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);

        if (!optionsMonitor.CurrentValue.Enabled)
        {
            return false;
        }

        try
        {
            var subscriptions = await store
                .FindForEventAsync(tenantId, eventType, cancellationToken)
                .ConfigureAwait(false);

            return subscriptions.Count > 0;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            // Unknown is answered as "no one hears": the caller then leaves its claim for a writer that can deliver it.
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Could not read the webhook subscriptions: {EventType}/{TenantId}.", eventType, tenantId);
            }

            return false;
        }
    }
}
