using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A delivery that failed or was dropped is sent again on request: the same row, the same delivery id, and only for
/// the caller's own subscription.
/// </summary>
/// <remarks>
/// The receiver is a real HTTP server on loopback: what proves a redelivery is what reaches the other side, the
/// delivery id and the signature included.
/// </remarks>
public sealed class WebhookRedeliveryTests
{
    private const string SecretKey = "Tracon:WebhookSecrets:RedeliveryKey";
    private const string SecretValue = "redelivery-signing-value";

    [Fact]
    public async Task A_failed_delivery_is_sent_again_with_the_same_id_and_a_valid_signature()
    {
        await using var receiver = await Receiver.StartAsync();
        await using var host = await StartAsync();
        await SubscribeAsync(host, receiver.Hook);

        receiver.Status = StatusCodes.Status500InternalServerError;

        using (var test = await host.Client.PostAsync(Relative("/tracon/api/webhooks/orders/test"), content: null))
        {
            test.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var failed = await WaitForStatusAsync(host, WebhookDeliveryStatus.Failed);

        receiver.Status = StatusCodes.Status200OK;

        using (var response = await RedeliverAsync(host, "orders", failed.Id))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());

            var body = await TraconTestHost.ReadJsonAsync(response);
            body.GetProperty("id").GetGuid().ShouldBe(failed.Id);
            body.GetProperty("status").GetString().ShouldBe("Pending");
        }

        var delivered = await WaitForStatusAsync(host, WebhookDeliveryStatus.Delivered);

        delivered.Id.ShouldBe(failed.Id);
        delivered.Error.ShouldBeNull();
        delivered.Payload.ShouldBe(failed.Payload);

        var requests = receiver.Requests;
        requests.Count.ShouldBe(2);

        foreach (var request in requests)
        {
            request.Headers["X-Tracon-Delivery"].ShouldBe(failed.Id.ToString());
            request.Body.ShouldBe(failed.Payload);

            var timestamp = DateTimeOffset.FromUnixTimeSeconds(long.Parse(request.Headers["X-Tracon-Timestamp"], CultureInfo.InvariantCulture));
            WebhookSigner.Verify(request.Body, timestamp, SecretValue, request.Headers["X-Tracon-Signature"]).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task A_dropped_delivery_is_delivered_once_its_subscription_is_repaired()
    {
        await using var receiver = await Receiver.StartAsync();
        await using var host = await StartAsync();

        // Written past the HTTP validation: the delivery job refuses a header key outside the tenant and drops.
        var broken = await SubscribeAsync(host, receiver.Hook, headerKeys: new(StringComparer.OrdinalIgnoreCase) { ["X-Api-Key"] = "Tracon:WebhookSecrets:globex:Key" });

        using (var test = await host.Client.PostAsync(Relative("/tracon/api/webhooks/orders/test"), content: null))
        {
            test.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var dropped = await WaitForStatusAsync(host, WebhookDeliveryStatus.Dropped);
        receiver.Requests.ShouldBeEmpty();

        await host.Services.GetRequiredService<IWebhookStore>().SaveSubscriptionAsync(
            broken with { HeaderConfigurationKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) });

        using (var response = await RedeliverAsync(host, "orders", dropped.Id))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        }

        (await WaitForStatusAsync(host, WebhookDeliveryStatus.Delivered)).Id.ShouldBe(dropped.Id);
        receiver.Requests.ShouldHaveSingleItem().Headers["X-Tracon-Delivery"].ShouldBe(dropped.Id.ToString());
    }

    [Fact]
    public async Task Two_requests_at_the_same_time_send_the_delivery_once()
    {
        var arrived = 0;

        await using var receiver = await Receiver.StartAsync();

        // Both requests have read the Failed row and passed every check before either reopens it: only the store's
        // conditional write can tell them apart.
        await using var host = await StartAsync(builder => builder.Services.RunBefore<IWebhookStore>(
            nameof(IWebhookStore.TryReopenDeliveryAsync),
            () =>
            {
                Interlocked.Increment(ref arrived);

                return WaitUntil.TrueAsync(() => Volatile.Read(ref arrived) == 2, "both requests to reach the reopen");
            },
            times: 2));
        var subscription = await SubscribeAsync(host, receiver.Hook);
        var failed = await SeedAsync(host, subscription, WebhookDeliveryStatus.Failed);

        var answers = await Task.WhenAll(RedeliverAsync(host, "orders", failed.Id), RedeliverAsync(host, "orders", failed.Id));

        try
        {
            answers.Select(static answer => answer.StatusCode).Order().ShouldBe([HttpStatusCode.Accepted, HttpStatusCode.Conflict]);
        }
        finally
        {
            foreach (var answer in answers)
            {
                answer.Dispose();
            }
        }

        await WaitForStatusAsync(host, WebhookDeliveryStatus.Delivered);
        (await DeliveryJobsAsync(host)).Count.ShouldBe(1);
        receiver.Requests.Count.ShouldBe(1);
    }

    /// <summary>
    /// The delivery is read by identifier alone, so the endpoint compares both its subscription and its tenant with
    /// the subscription the caller named.
    /// </summary>
    [Fact]
    public async Task A_delivery_of_another_subscription_or_tenant_is_not_found_and_stays()
    {
        await using var receiver = await Receiver.StartAsync();
        await using var host = await StartAsync();

        var mine = await SubscribeAsync(host, receiver.Hook);
        var other = await SubscribeAsync(host, receiver.Hook, name: "billing");
        var theirs = await SubscribeAsync(host, receiver.Hook, name: "theirs", tenantId: "globex");

        var ofAnotherSubscription = await SeedAsync(host, other, WebhookDeliveryStatus.Failed);
        var ofAnotherTenant = await SeedAsync(host, theirs, WebhookDeliveryStatus.Failed);

        // A store that filed another tenant's delivery under this subscription's id: the tenant alone must refuse it.
        var crossTenant = await SeedAsync(host, mine, WebhookDeliveryStatus.Failed, tenantId: "globex");

        foreach (var (name, id) in new[]
        {
            ("orders", ofAnotherSubscription.Id),
            ("orders", ofAnotherTenant.Id),
            ("orders", crossTenant.Id),
            ("orders", Guid.NewGuid()),
            ("theirs", ofAnotherTenant.Id),
        })
        {
            using var response = await RedeliverAsync(host, name, id);

            response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"{name}/{id}");
        }

        var store = host.Services.GetRequiredService<IWebhookStore>();

        foreach (var delivery in new[] { ofAnotherSubscription, ofAnotherTenant, crossTenant })
        {
            (await store.GetDeliveryAsync(delivery.Id)).ShouldBe(delivery);
        }

        (await DeliveryJobsAsync(host)).ShouldBeEmpty();
        receiver.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(WebhookDeliveryStatus.Pending)]
    [InlineData(WebhookDeliveryStatus.Delivered)]
    public async Task A_waiting_or_accepted_delivery_is_refused_with_409(WebhookDeliveryStatus status)
    {
        await using var host = await StartAsync();
        var subscription = await SubscribeAsync(host, new Uri("http://127.0.0.1:9/hook"));
        var delivery = await SeedAsync(host, subscription, status);

        using var response = await RedeliverAsync(host, "orders", delivery.Id);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ProblemDetailAsync(response)).ShouldContain(status.ToString());
        (await host.Services.GetRequiredService<IWebhookStore>().GetDeliveryAsync(delivery.Id)).ShouldBe(delivery);
        (await DeliveryJobsAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_paused_subscription_is_refused_with_400()
    {
        await using var host = await StartAsync();
        var subscription = await SubscribeAsync(host, new Uri("http://127.0.0.1:9/hook"), enabled: false);
        var delivery = await SeedAsync(host, subscription, WebhookDeliveryStatus.Dropped);

        using var response = await RedeliverAsync(host, "orders", delivery.Id);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ProblemDetailAsync(response)).ShouldContain("disabled");
        (await host.Services.GetRequiredService<IWebhookStore>().GetDeliveryAsync(delivery.Id)).ShouldBe(delivery);
    }

    [Fact]
    public async Task Publishing_switched_off_is_refused_with_409()
    {
        await using var host = await StartAsync(
            configure: static options => options.Enabled = false);
        var subscription = await SubscribeAsync(host, new Uri("http://127.0.0.1:9/hook"));
        var delivery = await SeedAsync(host, subscription, WebhookDeliveryStatus.Failed);

        using var response = await RedeliverAsync(host, "orders", delivery.Id);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ProblemDetailAsync(response)).ShouldContain("Tracon:Webhooks:Enabled");
        (await host.Services.GetRequiredService<IWebhookStore>().GetDeliveryAsync(delivery.Id)).ShouldBe(delivery);
    }

    [Theory]
    [InlineData(WebhookDeliveryStatus.Failed)]
    [InlineData(WebhookDeliveryStatus.Dropped)]
    public async Task A_queue_that_refuses_the_job_puts_the_delivery_back(WebhookDeliveryStatus ended)
    {
        await using var host = await StartAsync(static builder => builder.Services.ThrowFrom<IJobStore>(
            nameof(IJobStore.EnqueueAsync),
            static () => new InvalidOperationException("the queue is unavailable")));
        var subscription = await SubscribeAsync(host, new Uri("http://127.0.0.1:9/hook"));
        var delivery = await SeedAsync(host, subscription, ended);

        using var response = await RedeliverAsync(host, "orders", delivery.Id);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await ProblemDetailAsync(response)).ShouldContain(ended.ToString());

        // Back as it was, the last attempt's count, code and error included, so it can be asked for again.
        (await host.Services.GetRequiredService<IWebhookStore>().GetDeliveryAsync(delivery.Id)).ShouldBe(delivery);
        (await AuditAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_queue_and_a_store_that_both_fail_leave_the_delivery_pending_and_say_so()
    {
        var storeIsDown = false;

        await using var host = await StartAsync(builder =>
        {
            builder.Services.ThrowFrom<IJobStore>(
                nameof(IJobStore.EnqueueAsync),
                static () => new InvalidOperationException("the queue is unavailable"));
            builder.Services.ThrowFrom<IWebhookStore>(
                nameof(IWebhookStore.RecordDeliveryResultAsync),
                static () => new InvalidOperationException("the store is unavailable"),
                when: _ => Volatile.Read(ref storeIsDown));
        });
        var subscription = await SubscribeAsync(host, new Uri("http://127.0.0.1:9/hook"));
        var delivery = await SeedAsync(host, subscription, WebhookDeliveryStatus.Failed);
        Volatile.Write(ref storeIsDown, true);

        using var response = await RedeliverAsync(host, "orders", delivery.Id);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await ProblemDetailAsync(response)).ShouldContain("may stay Pending");
        (await host.Services.GetRequiredService<IWebhookStore>().GetDeliveryAsync(delivery.Id))
            .ShouldNotBeNull().Status.ShouldBe(WebhookDeliveryStatus.Pending);
        host.Logs.AllText.ShouldContain("it stays Pending");
        (await AuditAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_queue_write_that_committed_and_reported_an_error_does_not_undo_the_delivery_its_job_made()
    {
        await using var receiver = await Receiver.StartAsync();
        IWebhookStore? store = null;
        var deliveryId = Guid.Empty;

        // The job is queued and the worker runs it to its end before the queue reports the error.
        await using var host = await StartAsync(builder => builder.Services.AddSingleton<IJobStore>(_ => new RefusingJobStore(
            new InMemoryJobStore(),
            JobHandlerKeys.WebhookDelivery,
            afterCommit: () => WaitUntil.TrueAsync(
                async () => (await store!.GetDeliveryAsync(deliveryId))?.Status == WebhookDeliveryStatus.Delivered,
                "the queued job to deliver"))));
        store = host.Services.GetRequiredService<IWebhookStore>();
        var subscription = await SubscribeAsync(host, receiver.Hook);
        var failed = await SeedAsync(host, subscription, WebhookDeliveryStatus.Failed);
        deliveryId = failed.Id;

        using var response = await RedeliverAsync(host, "orders", failed.Id);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await ProblemDetailAsync(response)).ShouldContain("has changed since");
        var after = (await store.GetDeliveryAsync(failed.Id)).ShouldNotBeNull();
        after.Status.ShouldBe(WebhookDeliveryStatus.Delivered);
        after.Error.ShouldBeNull();
        receiver.Requests.ShouldHaveSingleItem();
        (await AuditAsync(host)).ShouldHaveSingleItem().After.ShouldNotBeNull().ShouldContain(failed.Id.ToString());
    }

    [Fact]
    public async Task A_delivery_put_back_keeps_the_attempt_its_queued_job_recorded()
    {
        await using var receiver = await Receiver.StartAsync();
        receiver.Status = StatusCodes.Status500InternalServerError;
        IWebhookStore? store = null;
        var deliveryId = Guid.Empty;

        // The job is queued, fails its first attempt and waits for the next one: the row is still Pending, with that
        // attempt's code and error, when the queue reports the error.
        await using var host = await StartAsync(
            builder => builder.Services.AddSingleton<IJobStore>(_ => new RefusingJobStore(
                new InMemoryJobStore(),
                JobHandlerKeys.WebhookDelivery,
                afterCommit: () => WaitUntil.TrueAsync(
                    async () => (await store!.GetDeliveryAsync(deliveryId))?.ResponseCode == StatusCodes.Status500InternalServerError,
                    "the queued job's first attempt"))),
            static options => options.RetryDelays.Add(TimeSpan.FromHours(1)));
        store = host.Services.GetRequiredService<IWebhookStore>();
        var subscription = await SubscribeAsync(host, receiver.Hook);
        var failed = await SeedAsync(host, subscription, WebhookDeliveryStatus.Failed);
        deliveryId = failed.Id;

        using var response = await RedeliverAsync(host, "orders", failed.Id);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        var after = (await store.GetDeliveryAsync(failed.Id)).ShouldNotBeNull();
        after.Status.ShouldBe(WebhookDeliveryStatus.Failed);
        after.ResponseCode.ShouldBe(StatusCodes.Status500InternalServerError);
        after.Error.ShouldBe("HTTP 500");
        (await AuditAsync(host)).ShouldHaveSingleItem("the receiver was asked again");
    }

    [Fact]
    public async Task A_delivery_that_fails_again_is_not_counted_twice()
    {
        await using var receiver = await Receiver.StartAsync();
        await using var host = await StartAsync();
        await SubscribeAsync(host, receiver.Hook);
        receiver.Status = StatusCodes.Status500InternalServerError;

        using (var test = await host.Client.PostAsync(Relative("/tracon/api/webhooks/orders/test"), content: null))
        {
            test.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        // The counter is written before the job ends, so a finished job means a counted failure.
        await WaitForFailedJobsAsync(host, 1);
        var failed = await WaitForStatusAsync(host, WebhookDeliveryStatus.Failed);

        using (var response = await RedeliverAsync(host, "orders", failed.Id))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        await WaitForFailedJobsAsync(host, 2);

        receiver.Requests.Count.ShouldBe(2);
        var subscription = await host.Services.GetRequiredService<IWebhookStore>().GetSubscriptionAsync("default", "orders");
        subscription.ShouldNotBeNull().ConsecutiveFailures.ShouldBe(1);
    }

    [Fact]
    public async Task An_address_that_is_no_longer_allowed_drops_the_delivery_without_a_request()
    {
        await using var receiver = await Receiver.StartAsync();
        await using var host = await StartAsync();
        var subscription = await SubscribeAsync(host, receiver.Hook);
        var failed = await SeedAsync(host, subscription, WebhookDeliveryStatus.Failed);

        // The address now names a private host, which the delivery resolves and refuses again.
        await host.Services.GetRequiredService<IWebhookStore>().SaveSubscriptionAsync(subscription with { Url = "https://10.0.0.1/hook" });

        using (var response = await RedeliverAsync(host, "orders", failed.Id))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        var dropped = await WaitForStatusAsync(host, WebhookDeliveryStatus.Dropped);
        dropped.Error.ShouldNotBeNull().ShouldContain("10.0.0.1");
        receiver.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_caller_that_leaves_after_the_row_is_reopened_does_not_strand_it()
    {
        await using var receiver = await Receiver.StartAsync();
        using var caller = new CancellationTokenSource();

        // The caller goes away between the reopen and the queue write: a write that honored the request's token would
        // be abandoned here and leave a Pending row that no job ever sends.
        await using var host = await StartAsync(builder => builder.Services.RunBefore<IJobStore>(
            nameof(IJobStore.EnqueueAsync),
            () => caller.CancelAsync()));
        var subscription = await SubscribeAsync(host, receiver.Hook);
        var failed = await SeedAsync(host, subscription, WebhookDeliveryStatus.Failed);

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            using var response = await host.Client.PostAsync(RedeliverUri("orders", failed.Id), content: null, caller.Token);
        });

        (await WaitForStatusAsync(host, WebhookDeliveryStatus.Delivered)).Id.ShouldBe(failed.Id);
        receiver.Requests.ShouldHaveSingleItem();
        await WaitUntil.TrueAsync(async () => (await AuditAsync(host)).Count == 1, "the audit entry of the redelivery");
    }

    [Fact]
    public async Task A_redelivery_is_audited_with_the_delivery_id_and_without_the_payload()
    {
        await using var receiver = await Receiver.StartAsync();
        await using var host = await StartAsync();
        var subscription = await SubscribeAsync(host, receiver.Hook);
        var failed = await SeedAsync(host, subscription, WebhookDeliveryStatus.Failed);

        using (var response = await RedeliverAsync(host, "orders", failed.Id))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        var entry = (await AuditAsync(host)).ShouldHaveSingleItem();
        entry.Action.ShouldBe("webhook.redelivered");
        entry.Entity.ShouldBe("webhook:orders");

        var after = JsonDocument.Parse(entry.After.ShouldNotBeNull()).RootElement;
        after.GetProperty("name").GetString().ShouldBe("orders");
        after.GetProperty("deliveryId").GetGuid().ShouldBe(failed.Id);
        $"{entry.Before}{entry.After}".ShouldNotContain("payload-marker");
    }

    [Fact]
    public async Task An_audit_store_that_fails_does_not_stop_the_redelivery()
    {
        await using var receiver = await Receiver.StartAsync();
        await using var host = await StartAsync(static builder => builder.Services.ThrowFrom<IAuditLog>(
            nameof(IAuditLog.WriteAsync),
            static () => new InvalidOperationException("the audit store is unavailable")));
        var subscription = await SubscribeAsync(host, receiver.Hook);
        var failed = await SeedAsync(host, subscription, WebhookDeliveryStatus.Failed);

        using (var response = await RedeliverAsync(host, "orders", failed.Id))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        await WaitForStatusAsync(host, WebhookDeliveryStatus.Delivered);
    }

    private static Task<TraconTestHost> StartAsync(
        Action<ITraconBuilder>? configureTracon = null,
        Action<TraconWebhookOptions>? configure = null)
        => TraconTestHost.StartAsync(
            configureTracon,
            configureServices: services =>
            {
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                    .AddInMemoryCollection([new(SecretKey, SecretValue)])
                    .Build());
                services.Configure<TraconWebhookOptions>(options =>
                {
                    options.AllowInsecureHttp = true;

                    // One attempt: a failed send ends the delivery at once.
                    options.RetryDelays.Clear();
                    options.RetryDelays.Add(TimeSpan.FromMinutes(1));
                    configure?.Invoke(options);
                });
                services.Configure<TraconSchedulingOptions>(static options => options.PollInterval = TimeSpan.FromMilliseconds(50));
            });

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private static Uri RedeliverUri(string name, Guid deliveryId)
        => Relative($"/tracon/api/webhooks/{name}/deliveries/{deliveryId}/redeliver");

    private static Task<HttpResponseMessage> RedeliverAsync(TraconTestHost host, string name, Guid deliveryId)
        => host.Client.PostAsync(RedeliverUri(name, deliveryId), content: null);

    private static async Task<string> ProblemDetailAsync(HttpResponseMessage response)
        => (await TraconTestHost.ReadJsonAsync(response)).GetProperty("detail").GetString().ShouldNotBeNull();

    private static async Task<WebhookSubscription> SubscribeAsync(
        TraconTestHost host,
        Uri url,
        string name = "orders",
        string tenantId = "default",
        bool enabled = true,
        Dictionary<string, string>? headerKeys = null)
        => await host.Services.GetRequiredService<IWebhookStore>().SaveSubscriptionAsync(new WebhookSubscription
        {
            Id = TraconId.NewId(),
            TenantId = tenantId,
            Name = name,
            Url = url.ToString(),
            Events = [WebhookEvents.Test],
            SecretConfigurationKey = string.Equals(tenantId, "default", StringComparison.Ordinal) ? SecretKey : null,
            HeaderConfigurationKeys = headerKeys ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Enabled = enabled,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    /// <summary>Writes a delivery straight into the store, with no job, in the state one attempt would leave it.</summary>
    private static async Task<WebhookDelivery> SeedAsync(
        TraconTestHost host,
        WebhookSubscription subscription,
        WebhookDeliveryStatus status,
        string? tenantId = null)
    {
        var store = host.Services.GetRequiredService<IWebhookStore>();
        var created = await store.CreateDeliveryAsync(new WebhookDelivery
        {
            Id = TraconId.NewId(),
            SubscriptionId = subscription.Id,
            TenantId = tenantId ?? subscription.TenantId,
            EventType = WebhookEvents.Test,
            Payload = """{"note":"payload-marker"}""",
            Status = WebhookDeliveryStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        if (status != WebhookDeliveryStatus.Pending)
        {
            await store.RecordDeliveryResultAsync(new WebhookDeliveryResult
            {
                DeliveryId = created.Id,
                Status = status,
                Attempt = 1,
                ResponseCode = status == WebhookDeliveryStatus.Delivered ? 204 : 503,
                Error = status == WebhookDeliveryStatus.Delivered ? null : "HTTP 503",
                RecordedAt = DateTimeOffset.UtcNow,
            });
        }

        return (await store.GetDeliveryAsync(created.Id)).ShouldNotBeNull();
    }

    private static Task<WebhookDelivery> WaitForStatusAsync(TraconTestHost host, WebhookDeliveryStatus status)
        => WaitUntil.ValueAsync(
            async () => (await host.Services.GetRequiredService<IWebhookStore>().QueryDeliveriesAsync(
                new WebhookDeliveryQuery { TenantId = "default" })) is [var only] ? only : null,
            delivery => delivery?.Status == status,
            $"the delivery to be {status}")!;

    private static async Task<IReadOnlyList<JobRecord>> DeliveryJobsAsync(TraconTestHost host)
        => [.. (await host.Services.GetRequiredService<IJobStore>().QueryAsync(new JobQuery { TenantId = "default" }))
            .Where(static job => string.Equals(job.HandlerKey, JobHandlerKeys.WebhookDelivery, StringComparison.Ordinal))];

    private static Task WaitForFailedJobsAsync(TraconTestHost host, int count)
        => WaitUntil.TrueAsync(
            async () => (await DeliveryJobsAsync(host)).Count(static job => job.Status == JobStatus.Failed) == count,
            $"{count} delivery jobs to end");

    private static async Task<IReadOnlyList<AuditEntry>> AuditAsync(TraconTestHost host)
        => [.. (await host.Services.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery { Entity = "webhook:orders" }))
            .Where(static entry => string.Equals(entry.Action, "webhook.redelivered", StringComparison.Ordinal))];

    /// <summary>A webhook receiver on loopback that answers with <see cref="Status"/> and keeps what it was sent.</summary>
    private sealed class Receiver : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentQueue<Received> _requests;

        private Receiver(WebApplication app, ConcurrentQueue<Received> requests, Uri hook)
        {
            _app = app;
            _requests = requests;
            Hook = hook;
        }

        public Uri Hook { get; }

        public int Status { get; set; } = StatusCodes.Status200OK;

        public IReadOnlyList<Received> Requests => [.. _requests];

        public static async Task<Receiver> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();

            var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");

            var requests = new ConcurrentQueue<Received>();
            Receiver? receiver = null;

            app.MapPost("/hook", async (HttpContext context) =>
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync(context.RequestAborted);

                requests.Enqueue(new Received(
                    context.Request.Headers.ToDictionary(static header => header.Key, static header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                    body));

                return Results.StatusCode(receiver!.Status);
            });

            await app.StartAsync();

            receiver = new Receiver(app, requests, new Uri(app.Urls.First().TrimEnd('/') + "/hook"));

            return receiver;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed record Received(IReadOnlyDictionary<string, string> Headers, string Body);
}
