using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The jobs screen: schedules and batch runs.
/// </summary>
public sealed class JobTests(BrowserFixture browsers)
{
    /// <summary>Pattern that matches the job detail heading.</summary>
    private static readonly Regex JobHeadingPattern =
        new("^Job ", RegexOptions.None, TimeSpan.FromSeconds(1));

    [Fact]
    public async Task Schedule_is_created_triggered_and_job_completes()
    {
        await using var host = await UiHost.StartAsync(
            configureTracon: tracon => tracon.UseScheduling(options =>
            {
                // The test does not need to wait in real time; the worker polls immediately.
                options.PollInterval = TimeSpan.FromMilliseconds(200);
                options.LeaseDuration = TimeSpan.FromSeconds(10);
            }));
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync($"{host.UiAddress}/jobs");
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Jobs", Exact = true })).ToBeVisibleAsync();

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "New schedule" }).ClickAsync();

        await session.Page.GetByPlaceholder("nightly-report", new() { Exact = true }).FillAsync("e2e-batch-job");

        // The handler is picked from the server's own allow-list, not
        // from two hard-coded options. Leaving it blank is a 400, so the screen
        // must actually offer the built-in key here.
        await session.Page.GetByTestId("schedule-handler-key").SelectOptionAsync(JobHandlerKeys.AgentBatch);

        await session.Page.GetByPlaceholder("summarizer", new() { Exact = true }).FillAsync("support");
        // The lane field. Left blank on a fresh row, "default" is
        // shown; here it is set so the column's actual value can be asserted.
        await session.Page.GetByPlaceholder("default", new() { Exact = true }).FillAsync("media");
        await session.Page.Locator("textarea").FillAsync("[\"hello\"]");

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Expect(session.Page.GetByText("e2e-batch-job")).ToBeVisibleAsync();

        // The schedule row's lane column shows the value just saved.
        await Expect(session.Page.Locator("table").First.Locator("tbody tr", new() { HasText = "e2e-batch-job" })
            .GetByText("media", new() { Exact = true })).ToBeVisibleAsync();

        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Trigger" }).ClickAsync();

        // The worker leases and runs the job on its fast poll interval; the
        // completion badge appears in the "Recent jobs" panel.
        await Expect(session.Page.GetByText("completed", new() { Exact = true }).First).ToBeVisibleAsync();

        // The triggered job's own row also carries the schedule's lane
        // (a cron/trigger-dispatched job inherits it from the schedule).
        await Expect(session.Page.Locator("table").Last.Locator("tbody tr").First
            .GetByText("media", new() { Exact = true })).ToBeVisibleAsync();

        // Navigate to the job detail: the item input and run link appear.
        // "Recent jobs" is the SECOND table on the page (Schedules comes
        // first); the first row's link goes to the job id.
        await session.Page.Locator("table").Last.Locator("tbody tr").First
            .GetByRole(AriaRole.Link).First.ClickAsync();

        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { NameRegex = JobHeadingPattern })).ToBeVisibleAsync();
        await Expect(session.Page.GetByText("hello")).ToBeVisibleAsync();
    }

    /// <summary>
    /// The job of a webhook delivery names its subscription, not an agent: its detail screen leads to the subscription's
    /// delivery history, where the failed delivery can be sent again.
    /// </summary>
    [Fact]
    public async Task A_failed_webhook_job_leads_to_the_subscription_and_its_failed_delivery()
    {
        IServiceProvider? services = null;
        await using var host = await UiHost.StartAsync(
            configureServices: static collection =>
            {
                collection.Configure<TraconWebhookOptions>(static options =>
                {
                    options.AllowInsecureHttp = true;

                    // One entry is one attempt: the first failure is final, and nothing waits for a retry.
                    options.RetryDelays.Clear();
                    options.RetryDelays.Add(TimeSpan.FromMinutes(1));
                });
                collection.Configure<TraconSchedulingOptions>(static options => options.PollInterval = TimeSpan.FromMilliseconds(50));
            },
            configureApp: app =>
            {
                services = app.Services;
                app.MapPost("/receiver", static () => Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
            });
        var webhooks = services!.GetRequiredService<IWebhookStore>();
        var subscription = await webhooks.SaveSubscriptionAsync(new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            TenantId = "default",
            Name = "order-service",
            Url = $"{host.BaseAddress}/receiver",
            Events = ["run.failed"],
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        var delivery = await webhooks.CreateDeliveryAsync(new WebhookDelivery
        {
            Id = Guid.NewGuid(),
            SubscriptionId = subscription.Id,
            TenantId = "default",
            EventType = "run.failed",
            Payload = "{}",
            Status = WebhookDeliveryStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await webhooks.RecordDeliveryResultAsync(new WebhookDeliveryResult
        {
            DeliveryId = delivery.Id,
            Status = WebhookDeliveryStatus.Failed,
            Attempt = 5,
            ResponseCode = 503,
            Error = "HTTP 503",
            RecordedAt = DateTimeOffset.UtcNow,
        });

        // Sending it again queues a real delivery job; the receiver refuses it, so the job ends as failed.
        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };
        using var redelivery = await api.PostAsync($"api/webhooks/order-service/deliveries/{delivery.Id}/redeliver", content: null);
        redelivery.EnsureSuccessStatusCode();
        var jobs = services!.GetRequiredService<IJobStore>();
        JobRecord? job = null;
        await WaitUntil.TrueAsync(
            async () =>
            {
                var queued = await jobs.QueryAsync(new JobQuery { TenantId = "default", HandlerKey = JobHandlerKeys.WebhookDelivery });
                job = queued.FirstOrDefault(candidate => candidate.Status == JobStatus.Failed);
                return job is not null;
            },
            "the delivery job to fail");

        await using var session = await Session.OpenAsync(browsers, host);
        await session.Page.GotoAsync($"{host.UiAddress}/jobs/{job!.Id}");
        await Expect(session.Page.GetByRole(AriaRole.Link, new() { Name = "order-service", Exact = true })).ToBeVisibleAsync();

        await session.Page.GetByRole(AriaRole.Link, new() { Name = "Redeliver from the webhook", Exact = true }).ClickAsync();

        await Expect(session.Page).ToHaveURLAsync($"{host.UiAddress}/settings?webhook=order-service");
        var row = session.Page.GetByTestId("webhook-row");
        await Expect(row.GetByTestId("webhook-delivery-error")).ToContainTextAsync("503");
        await Expect(row.GetByTestId("webhook-redeliver")).ToBeInViewportAsync();
    }
}
