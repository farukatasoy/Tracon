using System.Text.Json;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Quotas;

/// <summary>Tests of the event publisher.</summary>
public sealed class WebhookPublisherTests
{
    private const string Tenant = "acme";

    [Fact]
    public async Task No_event_is_published_when_there_are_no_subscribers()
    {
        var (publisher, _, jobs) = Build();

        (await publisher.PublishAsync(Tenant, WebhookEvents.RunCompleted, Payload())).ShouldBe(0);
        (await jobs.QueryAsync(new JobQuery { TenantId = Tenant })).ShouldBeEmpty();
    }

    [Fact]
    public async Task Delivery_and_job_are_created_when_a_subscriber_exists()
    {
        var (publisher, store, jobs) = Build();

        await SubscribeAsync(store);

        (await publisher.PublishAsync(Tenant, WebhookEvents.RunCompleted, Payload())).ShouldBe(1);

        var deliveries = await store.QueryDeliveriesAsync(new WebhookDeliveryQuery { TenantId = Tenant });
        deliveries.Count.ShouldBe(1);
        deliveries[0].Status.ShouldBe(WebhookDeliveryStatus.Pending);
        deliveries[0].EventType.ShouldBe(WebhookEvents.RunCompleted);

        // The delivery is written into the SAME queue; there is no second queue.
        var queued = await jobs.QueryAsync(new JobQuery { TenantId = Tenant });
        queued.Count.ShouldBe(1);
        queued[0].HandlerKey.ShouldBe(JobHandlerKeys.WebhookDelivery);
    }

    [Fact]
    public async Task Job_written_to_the_queue_carries_a_serializable_payload()
    {
        // 🚨 Regression: if Payload is left unassigned, the field
        // becomes default(JsonElement) (ValueKind = Undefined) and
        // JsonElementConverter cannot serialize it — GET /api/jobs would
        // return the whole list with a 500. Unit and functional tests missed
        // this; the sample app caught it.
        var (publisher, store, jobs) = Build();

        await SubscribeAsync(store);
        await publisher.PublishAsync(Tenant, WebhookEvents.RunCompleted, Payload());

        var queued = await jobs.QueryAsync(new JobQuery { TenantId = Tenant });

        queued[0].Payload.ValueKind.ShouldNotBe(JsonValueKind.Undefined);

        // Serialization must actually work; the ValueKind check alone might
        // not catch the same bug again.
        Should.NotThrow(() => JsonSerializer.Serialize(queued[0].Payload));

        // The payload carries the same delivery id as the job item.
        JobPayload.ExtractItems(queued[0].Payload).ShouldBe(
            (await jobs.ListItemsAsync(queued[0].Id)).Select(item => item.Input).ToList());
    }

    [Fact]
    public async Task Retry_limit_matches_the_length_of_the_delay_ladder()
    {
        var (publisher, store, jobs) = Build(options =>
        {
            options.RetryDelays.Clear();
            options.RetryDelays.Add(TimeSpan.FromMinutes(1));
            options.RetryDelays.Add(TimeSpan.FromMinutes(5));
        });

        await SubscribeAsync(store);
        await publisher.PublishAsync(Tenant, WebhookEvents.RunCompleted, Payload());

        var queued = await jobs.QueryAsync(new JobQuery { TenantId = Tenant });

        queued[0].MaxAttempts.ShouldBe(2);
    }

    [Fact]
    public async Task Nothing_is_created_while_publishing_is_disabled()
    {
        var (publisher, store, jobs) = Build(options => options.Enabled = false);

        await SubscribeAsync(store);

        (await publisher.PublishAsync(Tenant, WebhookEvents.RunCompleted, Payload())).ShouldBe(0);
        (await jobs.QueryAsync(new JobQuery { TenantId = Tenant })).ShouldBeEmpty();
    }

    [Fact]
    public async Task Has_subscribers_answers_only_for_a_subscription_to_the_event()
    {
        var (publisher, store, _) = Build();

        (await publisher.HasSubscribersAsync(Tenant, WebhookEvents.QuotaThreshold)).ShouldBeFalse();

        await SubscribeAsync(store, events: [WebhookEvents.RunCompleted]);

        (await publisher.HasSubscribersAsync(Tenant, WebhookEvents.QuotaThreshold)).ShouldBeFalse();

        await SubscribeAsync(store, events: [WebhookEvents.QuotaThreshold]);

        (await publisher.HasSubscribersAsync(Tenant, WebhookEvents.QuotaThreshold)).ShouldBeTrue();
        (await publisher.HasSubscribersAsync("globex", WebhookEvents.QuotaThreshold)).ShouldBeFalse();
    }

    [Fact]
    public async Task Has_subscribers_is_false_when_the_subscriptions_cannot_be_read()
    {
        // Unknown is answered as "no one hears": a quota writer with no stream then leaves the
        // threshold for a writer that can announce it, instead of claiming it into silence.
        var publisher = new WebhookPublisher(
            new UnreadableWebhookStore(new InMemoryWebhookStore()),
            new InMemoryJobStore(),
            new StaticMonitor<TraconWebhookOptions>(new TraconWebhookOptions()));

        (await publisher.HasSubscribersAsync(Tenant, WebhookEvents.QuotaThreshold)).ShouldBeFalse();
    }

    [Fact]
    public async Task Has_subscribers_is_false_while_publishing_is_disabled()
    {
        var (publisher, store, _) = Build(options => options.Enabled = false);

        await SubscribeAsync(store, events: [WebhookEvents.QuotaThreshold]);

        (await publisher.HasSubscribersAsync(Tenant, WebhookEvents.QuotaThreshold)).ShouldBeFalse();
    }

    [Fact]
    public async Task Subscriber_of_a_different_event_receives_no_delivery()
    {
        var (publisher, store, jobs) = Build();

        await SubscribeAsync(store, events: [WebhookEvents.QuotaThreshold]);

        (await publisher.PublishAsync(Tenant, WebhookEvents.RunCompleted, Payload())).ShouldBe(0);
        (await jobs.QueryAsync(new JobQuery { TenantId = Tenant })).ShouldBeEmpty();
    }

    [Fact]
    public async Task Payload_fills_the_envelope_fields()
    {
        var (publisher, store, _) = Build();

        await SubscribeAsync(store);
        await publisher.PublishAsync(Tenant, WebhookEvents.RunCompleted, Payload());

        var delivery = (await store.QueryDeliveriesAsync(new WebhookDeliveryQuery { TenantId = Tenant }))[0];
        using var document = JsonDocument.Parse(delivery.Payload);

        document.RootElement.GetProperty("event").GetString().ShouldBe(WebhookEvents.RunCompleted);
        document.RootElement.GetProperty("tenantId").GetString().ShouldBe(Tenant);
        document.RootElement.GetProperty("deliveryId").GetString().ShouldBe(delivery.Id.ToString());
        document.RootElement.GetProperty("run").GetProperty("runId").GetString().ShouldBe("run-1");
    }

    [Fact]
    public async Task Payload_does_not_carry_message_content()
    {
        // Summary only. A recipient that wants the content calls /api/runs/{id}.
        var (publisher, store, _) = Build();

        await SubscribeAsync(store);
        await publisher.PublishAsync(Tenant, WebhookEvents.RunCompleted, Payload());

        var delivery = (await store.QueryDeliveriesAsync(new WebhookDeliveryQuery { TenantId = Tenant }))[0];

        delivery.Payload.ShouldNotContain("messages");
        delivery.Payload.ShouldNotContain("\"text\"");
    }

    private static (IWebhookPublisher Publisher, IWebhookStore Store, IJobStore Jobs) Build(
        Action<TraconWebhookOptions>? configure = null)
    {
        var options = new TraconWebhookOptions();
        configure?.Invoke(options);

        var store = new InMemoryWebhookStore();
        var jobs = new InMemoryJobStore();
        var clock = new ManualClock(new DateTimeOffset(2026, 8, 3, 9, 0, 0, TimeSpan.Zero));

        return (
            new WebhookPublisher(store, jobs, new StaticMonitor<TraconWebhookOptions>(options), clock),
            store,
            jobs);
    }

    private static async Task SubscribeAsync(IWebhookStore store, IReadOnlyList<string>? events = null)
        => await store.SaveSubscriptionAsync(new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            Name = "orders",
            Url = "https://example.com/hook",
            Events = events ?? [WebhookEvents.RunCompleted],
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    private static WebhookEventPayload Payload()
        => new()
        {
            Run = new WebhookRunSummary
            {
                RunId = "run-1",
                AgentName = "support",
                Status = "Completed",
                InputTokens = 10,
                OutputTokens = 5,
            },
        };

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    /// <summary>A webhook store whose subscriptions cannot be read; every other call goes through.</summary>
    private sealed class UnreadableWebhookStore(IWebhookStore inner) : IWebhookStore
    {
        public ValueTask<IReadOnlyList<WebhookSubscription>> FindForEventAsync(string tenantId, string eventType, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the subscriptions cannot be read");

        public ValueTask<bool> RecordSubscriptionOutcomeAsync(
            Guid subscriptionId,
            Guid deliveryId,
            bool succeeded,
            int disableThreshold,
            DateTimeOffset updatedAt,
            CancellationToken cancellationToken = default)
            => inner.RecordSubscriptionOutcomeAsync(subscriptionId, deliveryId, succeeded, disableThreshold, updatedAt, cancellationToken);

        public ValueTask<IReadOnlyList<WebhookSubscription>> ListSubscriptionsAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.ListSubscriptionsAsync(tenantId, cancellationToken);

        public ValueTask<WebhookSubscription?> GetSubscriptionAsync(string tenantId, string name, CancellationToken cancellationToken = default)
            => inner.GetSubscriptionAsync(tenantId, name, cancellationToken);

        public ValueTask<WebhookSubscription> SaveSubscriptionAsync(WebhookSubscription subscription, CancellationToken cancellationToken = default)
            => inner.SaveSubscriptionAsync(subscription, cancellationToken);

        public ValueTask<bool> DeleteSubscriptionAsync(string tenantId, string name, CancellationToken cancellationToken = default)
            => inner.DeleteSubscriptionAsync(tenantId, name, cancellationToken);

        public ValueTask<WebhookDelivery> CreateDeliveryAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default)
            => inner.CreateDeliveryAsync(delivery, cancellationToken);

        public ValueTask<WebhookDelivery?> GetDeliveryAsync(Guid deliveryId, CancellationToken cancellationToken = default)
            => inner.GetDeliveryAsync(deliveryId, cancellationToken);

        public ValueTask RecordDeliveryResultAsync(WebhookDeliveryResult result, CancellationToken cancellationToken = default)
            => inner.RecordDeliveryResultAsync(result, cancellationToken);

        public ValueTask<bool> TryReopenDeliveryAsync(string tenantId, Guid deliveryId, CancellationToken cancellationToken = default)
            => inner.TryReopenDeliveryAsync(tenantId, deliveryId, cancellationToken);

        public ValueTask<IReadOnlyList<WebhookDelivery>> QueryDeliveriesAsync(WebhookDeliveryQuery query, CancellationToken cancellationToken = default)
            => inner.QueryDeliveriesAsync(query, cancellationToken);
    }
}
