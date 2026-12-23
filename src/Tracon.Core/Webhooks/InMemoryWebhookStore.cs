using System.Collections.Concurrent;

namespace Tracon;

/// <summary>
/// The default implementation that keeps webhook subscriptions and delivery history
/// in process memory.
/// </summary>
/// <remarks>
/// For single-process deployments and tests. <c>UsePostgreSql()</c> replaces it
/// with <c>PostgresWebhookStore</c>.
/// </remarks>
internal sealed class InMemoryWebhookStore : IWebhookStore
{
    // A subscription and the delivery whose failure its counter counted last are one value: the counter's update reads and
    // replaces both in one compare-and-swap, which two dictionaries could not do.
    private readonly ConcurrentDictionary<Guid, Entry> _subscriptions = new();
    private readonly Lock _saveGate = new();
    private readonly ConcurrentDictionary<Guid, WebhookDelivery> _deliveries = new();

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WebhookSubscription>> ListSubscriptionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        tenantId = AmbientTenantScope.Normalize(tenantId);

        IReadOnlyList<WebhookSubscription> result = _subscriptions.Values
            .Select(static entry => entry.Subscription)
            .Where(subscription => string.Equals(subscription.TenantId, tenantId, StringComparison.Ordinal))
            .OrderBy(subscription => subscription.Name, StringComparer.Ordinal)
            .ToList();

        return new ValueTask<IReadOnlyList<WebhookSubscription>>(result);
    }

    /// <inheritdoc />
    public ValueTask<WebhookSubscription?> GetSubscriptionAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();

        tenantId = AmbientTenantScope.Normalize(tenantId);

        var found = _subscriptions.Values.Select(static entry => entry.Subscription).FirstOrDefault(subscription =>
            string.Equals(subscription.TenantId, tenantId, StringComparison.Ordinal)
            && string.Equals(subscription.Name, name, StringComparison.Ordinal));

        return new ValueTask<WebhookSubscription?>(found);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WebhookSubscription>> FindForEventAsync(
        string tenantId,
        string eventType,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        cancellationToken.ThrowIfCancellationRequested();

        tenantId = AmbientTenantScope.Normalize(tenantId);

        IReadOnlyList<WebhookSubscription> result = _subscriptions.Values
            .Select(static entry => entry.Subscription)
            .Where(subscription =>
                subscription.Enabled
                && string.Equals(subscription.TenantId, tenantId, StringComparison.Ordinal)
                && subscription.Events.Contains(eventType, StringComparer.Ordinal))
            .OrderBy(subscription => subscription.Name, StringComparer.Ordinal)
            .ToList();

        return new ValueTask<IReadOnlyList<WebhookSubscription>>(result);
    }

    /// <inheritdoc />
    public ValueTask<WebhookSubscription> SaveSubscriptionAsync(
        WebhookSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        cancellationToken.ThrowIfCancellationRequested();

        subscription = subscription with { TenantId = AmbientTenantScope.Normalize(subscription.TenantId) };

        // The look-up and the write are one step: writers that save one name at the same time must not each find none and
        // each add a subscription.
        WebhookSubscription saved;

        lock (_saveGate)
        {
            var existing = _subscriptions.Values.FirstOrDefault(candidate =>
                string.Equals(candidate.Subscription.TenantId, subscription.TenantId, StringComparison.Ordinal)
                && string.Equals(candidate.Subscription.Name, subscription.Name, StringComparison.Ordinal));

            // The subscription keeps the identifier and the creation time of the one it replaces, as the SQL upserts do (they
            // leave created_at out of the update): the identifier is what its deliveries name, and the creation time says
            // when the name first got a subscription.
            saved = existing is null
                ? subscription
                : subscription with { Id = existing.Subscription.Id, CreatedAt = existing.Subscription.CreatedAt };

            // The delivery the counter counted last is the store's own, not the subscription's: a save does not carry it,
            // so it keeps what the store holds (the SQL upserts leave the column out of the update). A new subscription has
            // none. The swap reads the entry again if a failure is counted in between, so the delivery that failure names is
            // kept; the counter is the save's, as it always is.
            if (existing is null)
            {
                _subscriptions[saved.Id] = new Entry(saved, LastFailureDeliveryId: null);
            }
            else
            {
                _subscriptions.TryReplace(saved.Id, entry => entry with { Subscription = saved });
            }
        }

        return new ValueTask<WebhookSubscription>(saved);
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteSubscriptionAsync(
        string tenantId,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();

        tenantId = AmbientTenantScope.Normalize(tenantId);

        lock (_saveGate)
        {
            var existing = _subscriptions.Values.Select(static entry => entry.Subscription).FirstOrDefault(candidate =>
                string.Equals(candidate.TenantId, tenantId, StringComparison.Ordinal)
                && string.Equals(candidate.Name, name, StringComparison.Ordinal));

            if (existing is null || !_subscriptions.TryRemove(existing.Id, out _))
            {
                return new ValueTask<bool>(false);
            }

            // Persistence uses ON DELETE CASCADE. The in-memory store does this manually.
            foreach (var delivery in _deliveries.Values.Where(item => item.SubscriptionId == existing.Id))
            {
                _deliveries.TryRemove(delivery.Id, out _);
            }

            return new ValueTask<bool>(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> RecordSubscriptionOutcomeAsync(
        Guid subscriptionId,
        Guid deliveryId,
        bool succeeded,
        int disableThreshold,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken = default)
    {
        if (deliveryId == Guid.Empty)
        {
            throw new ArgumentException("A delivery id is required: an empty one would make every delivery the same one.", nameof(deliveryId));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var disabledNow = false;

        // The counter is read, raised and written back as one step: deliveries of one subscription run on
        // several job slots at once, and a lost update would count fewer consecutive failures than happened.
        // A failure of the delivery counted last is that same failure written again (its first answer was lost):
        // it declines the change and leaves the entry as it is.
        _subscriptions.TryReplace(
            subscriptionId,
            entry =>
            {
                disabledNow = false;

                if (!succeeded && entry.LastFailureDeliveryId == deliveryId)
                {
                    return null;
                }

                var subscription = entry.Subscription;
                var failures = succeeded ? 0 : subscription.ConsecutiveFailures + 1;
                var shouldDisable = !succeeded && disableThreshold > 0 && failures >= disableThreshold;

                disabledNow = shouldDisable && subscription.Enabled;

                return new Entry(
                    subscription with
                    {
                        ConsecutiveFailures = failures,
                        Enabled = subscription.Enabled && !shouldDisable,
                        UpdatedAt = updatedAt,
                    },
                    succeeded ? entry.LastFailureDeliveryId : deliveryId);
            });

        return new ValueTask<bool>(disabledNow);
    }

    /// <inheritdoc />
    public ValueTask<WebhookDelivery> CreateDeliveryAsync(
        WebhookDelivery delivery,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        cancellationToken.ThrowIfCancellationRequested();

        delivery = delivery with { TenantId = AmbientTenantScope.Normalize(delivery.TenantId) };
        _deliveries[delivery.Id] = delivery;

        return new ValueTask<WebhookDelivery>(delivery);
    }

    /// <inheritdoc />
    public ValueTask<WebhookDelivery?> GetDeliveryAsync(
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return new(_deliveries.TryGetValue(deliveryId, out var delivery) ? delivery : null);
    }

    /// <inheritdoc />
    public ValueTask RecordDeliveryResultAsync(
        WebhookDeliveryResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        cancellationToken.ThrowIfCancellationRequested();

        _deliveries.TryReplace(
            result.DeliveryId,
            delivery => delivery with
            {
                Status = result.Status,
                Attempt = result.Attempt,
                ResponseCode = result.ResponseCode,
                Error = result.Error,
                DeliveredAt = result.Status == WebhookDeliveryStatus.Delivered
                    ? result.RecordedAt
                    : delivery.DeliveredAt,
            });

        return default;
    }

    /// <inheritdoc />
    public ValueTask<bool> TryReopenDeliveryAsync(
        string tenantId,
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        tenantId = AmbientTenantScope.Normalize(tenantId);

        // Checked and changed in one compare-and-swap: of two callers, the second reads the first's Pending and declines.
        return new ValueTask<bool>(_deliveries.TryReplace(
            deliveryId,
            delivery => string.Equals(delivery.TenantId, tenantId, StringComparison.Ordinal)
                && delivery.Status is WebhookDeliveryStatus.Failed or WebhookDeliveryStatus.Dropped
                    ? delivery with { Status = WebhookDeliveryStatus.Pending }
                    : null));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WebhookDelivery>> QueryDeliveriesAsync(
        WebhookDeliveryQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var tenantId = AmbientTenantScope.Normalize(query.TenantId);

        var matches = _deliveries.Values
            .Where(delivery => string.Equals(delivery.TenantId, tenantId, StringComparison.Ordinal));

        if (query.SubscriptionId is { } subscriptionId)
        {
            matches = matches.Where(delivery => delivery.SubscriptionId == subscriptionId);
        }

        if (query.Status is { } status)
        {
            matches = matches.Where(delivery => delivery.Status == status);
        }

        IReadOnlyList<WebhookDelivery> result = matches
            .OrderByDescending(delivery => delivery.CreatedAt)
            .Skip(Math.Max(0, query.Skip))
            .Take(Math.Max(1, query.Take))
            .ToList();

        return new ValueTask<IReadOnlyList<WebhookDelivery>>(result);
    }

    /// <summary>A subscription and the delivery whose failure its counter counted last.</summary>
    /// <param name="Subscription">The subscription, as reads report it.</param>
    /// <param name="LastFailureDeliveryId">The delivery whose failure was counted last; <see langword="null"/> before the first.</param>
    private sealed record Entry(WebhookSubscription Subscription, Guid? LastFailureDeliveryId);
}
