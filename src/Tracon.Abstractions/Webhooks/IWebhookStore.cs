namespace Tracon;

/// <summary>The store for webhook subscriptions and delivery history.</summary>
/// <remarks>
/// <strong>Delivery guarantee — AT-LEAST-ONCE.</strong> A row created by
/// <see cref="CreateDeliveryAsync"/> can be attempted more than once: the
/// delivery job (an <c>IJobHandler</c>, itself at-least-once — see
/// <c>IJobHandler.ExecuteAsync</c>'s own remarks) retries a failed HTTP POST
/// against the SAME <see cref="WebhookDelivery.Id"/>, and each attempt is
/// recorded with its own <see cref="RecordDeliveryResultAsync"/> call rather
/// than overwriting the last one. This store neither deduplicates nor
/// collapses those attempts — it is the recipient's job to do so. Every
/// attempt, the original, every retry and every redelivery (see
/// <see cref="TryReopenDeliveryAsync"/>), carries the SAME delivery id in the
/// <c>X-Tracon-Delivery</c> header; a recipient that wants exactly-once
/// processing MUST deduplicate on that header's value.
/// </remarks>
public interface IWebhookStore
{
    /// <summary>Lists a tenant's subscriptions.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The subscriptions.</returns>
    ValueTask<IReadOnlyList<WebhookSubscription>> ListSubscriptionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Fetches a single subscription by name.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="name">The subscription name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The subscription; <see langword="null"/> if it does not exist.</returns>
    ValueTask<WebhookSubscription?> GetSubscriptionAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches all enabled subscriptions subscribed to a specific event.
    /// </summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="eventType">The event name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The matching subscriptions. An empty list if none.</returns>
    ValueTask<IReadOnlyList<WebhookSubscription>> FindForEventAsync(
        string tenantId,
        string eventType,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or updates a subscription.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The saved subscription.</returns>
    /// <remarks>
    /// <see cref="WebhookSubscription.ConsecutiveFailures"/> is written as the
    /// subscription carries it, not kept from the stored row. The management API
    /// saves it as zero, so a subscription disabled for failing gets its whole
    /// threshold back once it is fixed and enabled again. Saving does not make the
    /// store forget the delivery whose failure it counted last (see
    /// <see cref="RecordSubscriptionOutcomeAsync"/>): that delivery is not counted again.
    /// </remarks>
    ValueTask<WebhookSubscription> SaveSubscriptionAsync(
        WebhookSubscription subscription,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a subscription and its delivery history.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="name">The subscription name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> if the delete happened.</returns>
    ValueTask<bool> DeleteSubscriptionAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a subscription's consecutive-failure counter, and disables the
    /// subscription if the threshold is exceeded.
    /// </summary>
    /// <param name="subscriptionId">The subscription identifier.</param>
    /// <param name="deliveryId">
    /// The delivery whose outcome this is. A failure of the delivery whose failure the counter counted last is not
    /// counted again, so a call repeated after its answer was lost leaves the counter as the first call left it. Only
    /// that last delivery is remembered: a failure repeated after another delivery's failure was counted is counted
    /// again. A success is not deduplicated; it sets the counter to zero and leaves the remembered delivery as it is.
    /// </param>
    /// <param name="succeeded">Whether the most recent delivery succeeded.</param>
    /// <param name="disableThreshold">
    /// The subscription is disabled after this many consecutive failures.
    /// </param>
    /// <param name="updatedAt">The update time (UTC).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> if this call switched the subscription from enabled to disabled. A failure recorded on a
    /// subscription that was already disabled (by an earlier failure or by an administrator) is counted and answers
    /// <see langword="false"/>, as does an outcome for a subscription that does not exist. Of several concurrent
    /// failures that cross the threshold, exactly one answers <see langword="true"/>. A failure repeated for the
    /// delivery already counted changes nothing, its update time included, and answers <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="deliveryId"/> is <see cref="Guid.Empty"/>.</exception>
    ValueTask<bool> RecordSubscriptionOutcomeAsync(
        Guid subscriptionId,
        Guid deliveryId,
        bool succeeded,
        int disableThreshold,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a delivery record.</summary>
    /// <param name="delivery">The delivery.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The created record, as the store holds it: the same record <see cref="GetDeliveryAsync"/> reports an instant later.
    /// </returns>
    ValueTask<WebhookDelivery> CreateDeliveryAsync(
        WebhookDelivery delivery,
        CancellationToken cancellationToken = default);

    /// <summary>Fetches a single delivery record.</summary>
    /// <param name="deliveryId">The delivery identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The record; <see langword="null"/> if it does not exist.</returns>
    /// <remarks>
    /// The read takes no tenant. Code that takes the identifier from a caller must compare the record's
    /// <see cref="WebhookDelivery.TenantId"/> with the caller's tenant before it shows or changes anything.
    /// </remarks>
    ValueTask<WebhookDelivery?> GetDeliveryAsync(
        Guid deliveryId,
        CancellationToken cancellationToken = default);

    /// <summary>Writes a delivery attempt's result.</summary>
    /// <param name="result">The result.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    ValueTask RecordDeliveryResultAsync(
        WebhookDeliveryResult result,
        CancellationToken cancellationToken = default);

    /// <summary>Makes a delivery that failed or was dropped pending again, so that it can be sent again.</summary>
    /// <param name="tenantId">The tenant identifier. A delivery of another tenant is not changed.</param>
    /// <param name="deliveryId">The delivery identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> if this call made the delivery <see cref="WebhookDeliveryStatus.Pending"/>;
    /// <see langword="false"/> if it does not exist, belongs to another tenant, or is neither
    /// <see cref="WebhookDeliveryStatus.Failed"/> nor <see cref="WebhookDeliveryStatus.Dropped"/>. Of several concurrent
    /// calls for one delivery, exactly one answers <see langword="true"/>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Only the status changes. The identifier and the payload stay as they are, so the recipient sees the delivery it
    /// was sent before; the attempt count, response code and error keep the last attempt's values until the next one
    /// records its own.
    /// </para>
    /// <para>
    /// The check and the change are one conditional step (in SQL, one <c>UPDATE</c> whose <c>WHERE</c> names the tenant
    /// and the two statuses): a store that reads the status and writes it afterwards lets two callers each queue the
    /// delivery, and the recipient receives it twice. The method writes no job; the caller queues the delivery, and
    /// records the previous status with <see cref="RecordDeliveryResultAsync"/> if it cannot.
    /// </para>
    /// </remarks>
    ValueTask<bool> TryReopenDeliveryAsync(
        string tenantId,
        Guid deliveryId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists delivery history. The newest record is returned first.</summary>
    /// <param name="query">The filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The records.</returns>
    ValueTask<IReadOnlyList<WebhookDelivery>> QueryDeliveriesAsync(
        WebhookDeliveryQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The component that publishes an event to its subscriptions.
/// </summary>
/// <remarks>
/// <para>
/// Core code calls this; delivery <strong>does not happen in the request</strong>,
/// it is written to a queue. This way a slow or unreachable recipient does
/// not slow down the main path.
/// </para>
/// <para>
/// The observability rule applies here too: if publishing fails, the run
/// <strong>continues</strong>, the error is only logged.
/// </para>
/// <para>
/// <strong>Delivery guarantee — AT-LEAST-ONCE.</strong> Each subscriber may
/// receive the SAME event more than once: the delivery job retries a failed
/// HTTP POST against the same <see cref="WebhookDelivery.Id"/> (see
/// <see cref="IWebhookStore"/>'s remarks). Every attempt — the original and
/// every retry — carries the SAME delivery id in the
/// <c>X-Tracon-Delivery</c> header; a recipient that wants exactly-once
/// processing MUST deduplicate on that header's value itself. Tracon
/// does not deduplicate on the recipient's behalf.
/// </para>
/// </remarks>
internal interface IWebhookPublisher
{
    /// <summary>Writes an event to the queue.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="eventType">The event name. See <see cref="WebhookEvents"/>.</param>
    /// <param name="payload">The event summary. Serialized and written to the body.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of deliveries created. 0 if there is no subscriber.</returns>
    ValueTask<int> PublishAsync(
        string tenantId,
        string eventType,
        WebhookEventPayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>Reports whether an event published now would reach at least one subscriber.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <param name="eventType">The event name. See <see cref="WebhookEvents"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when publishing is on and a subscription of the tenant listens to the event;
    /// <see langword="false"/> otherwise, and when the subscriptions cannot be read.
    /// </returns>
    /// <remarks>
    /// A writer with no stream of its own asks this before it claims a quota threshold: a claim no one hears
    /// silences the threshold for the rest of its period. The answer is a moment's: a subscription made or removed
    /// right after it is not seen. The default answers <see langword="true"/>, which keeps the claim as it was for
    /// a publisher that does not know.
    /// </remarks>
    ValueTask<bool> HasSubscribersAsync(
        string tenantId,
        string eventType,
        CancellationToken cancellationToken = default)
        => new(true);
}
