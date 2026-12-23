using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The <c>workflow.request.pending</c> webhook is queued before the first sink hears that the run waits, so an answer a
/// sink queues at once can never be recorded ahead of the notice that the request was open.
/// </summary>
/// <remarks>
/// <para>
/// Before, the webhook went out after the sinks: a host that answered from its sink ran the answer's run first and queued
/// "waiting for you" afterwards, for a request that was already answered.
/// </para>
/// <para>
/// What is promised is the order of the delivery RECORD. The HTTP delivery runs on its own and a client that polls the
/// inbox row can still answer before the receiver hears of it.
/// </para>
/// </remarks>
public sealed class WorkflowRequestWebhookOrderTests
{
    [Fact]
    public async Task The_delivery_is_recorded_when_the_first_sink_hears_the_run_waits_and_only_once()
    {
        var sink = new DeliveryReadingSink(Default);
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(configureServices: services => services.AddSingleton<IRunEventSink>(provider => sink.Attach(provider)));
        await SubscribeAsync(host, Default);

        var (runId, requestId) = await RunToAwaitAsync(host, BranchFlow);

        var heard = sink.Heard.ShouldHaveSingleItem();

        heard.RunId.ShouldBe(runId);
        heard.Failure.ShouldBeNull();
        heard.Deliveries.ShouldBe(1, "the delivery row is written before the sinks hear the run waits");

        await WaitForStatusAsync(host, heard.Answer.ShouldNotBeNull().RunId, RunStatus.Completed);

        // One notice for one request: the step that published it after the run closed publishes it no more.
        (await DeliveriesAsync(host, Default)).ShouldHaveSingleItem().Payload.ShouldContain(requestId, Case.Sensitive);
    }

    [Fact]
    public async Task A_publisher_that_throws_keeps_neither_the_sink_nor_the_run_from_the_end()
    {
        var publisher = new RecordingWebhookPublisher { Throws = true };
        var sink = new DeliveryReadingSink(Default);
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(configureServices: services =>
        {
            services.AddSingleton<IWebhookPublisher>(publisher);
            services.AddSingleton<IRunEventSink>(provider => sink.Attach(provider));
        });

        var (runId, _) = await RunToAwaitAsync(host, BranchFlow);

        sink.Heard.ShouldHaveSingleItem().RunId.ShouldBe(runId);
        await WaitForStatusAsync(host, sink.Heard[0].Answer.ShouldNotBeNull().RunId, RunStatus.Completed);
        (await RunAsync(host, runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.AwaitingInput);
    }

    [Fact]
    public async Task The_publisher_is_handed_a_token_the_caller_cannot_cancel()
    {
        var publisher = new TokenRecordingPublisher();
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(configureServices: services => services.AddSingleton<IWebhookPublisher>(publisher));

        await RunToAwaitAsync(host, BranchFlow);

        // The run is over and the request is open: a caller that stops reading must not lose the notice of it.
        publisher.Cancelable.ShouldHaveSingleItem().ShouldBeFalse();
    }

    [Fact]
    public async Task A_close_another_party_made_first_publishes_no_request_webhook()
    {
        var publisher = new RecordingWebhookPublisher();
        var harness = new WorkflowResponseHarness();
        TraconTestHost? started = null;
        RunCompletion? closing = null;

        await using var host = await harness.StartAsync(
            configureTracon: builder => builder.Services.RunBefore<IRunStore>(
                nameof(IRunStore.CompleteRunAsync),
                async () => await started!.Services.GetRequiredService<IRunStore>()
                    .CompleteRunAsync(closing! with { Status = RunStatus.Canceled }),
                when: arguments =>
                {
                    if (arguments[0] is not RunCompletion { Status: RunStatus.AwaitingInput } completion)
                    {
                        return false;
                    }

                    closing = completion;

                    return true;
                }),
            configureServices: services => services.AddSingleton<IWebhookPublisher>(publisher));
        started = host;

        var runId = await RunUntilClosedAsync(host, BranchFlow);

        (await RunAsync(host, runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
        publisher.Events.ShouldNotContain(static entry => entry.EventType == WebhookEvents.WorkflowRequestPending);
    }

    [Fact]
    public async Task The_delivery_is_recorded_for_the_runs_tenant_only()
    {
        var sink = new DeliveryReadingSink("tenant-a") { Answer = false };
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(
            tenancy: true,
            configureServices: services => services.AddSingleton<IRunEventSink>(provider => sink.Attach(provider)));
        await SubscribeAsync(host, "tenant-a");
        await SubscribeAsync(host, "tenant-b");

        await RunToAwaitAsync(host, BranchFlow, tenant: "tenant-a");

        sink.Heard.ShouldHaveSingleItem().Deliveries.ShouldBe(1);
        (await DeliveriesAsync(host, "tenant-b")).ShouldBeEmpty();
    }

    private const string Default = "default";

    private static async Task SubscribeAsync(TraconTestHost host, string tenant)
    {
        using var ambient = AmbientTenantScope.Begin(tenant);

        await host.Services.GetRequiredService<IWebhookStore>().SaveSubscriptionAsync(new WebhookSubscription
        {
            Id = TraconId.NewId(),
            TenantId = tenant,
            Name = "waiting",
            Url = "https://hooks.example.test/waiting",
            Events = [WebhookEvents.WorkflowRequestPending],
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
    }

    private static async Task<IReadOnlyList<WebhookDelivery>> DeliveriesAsync(TraconTestHost host, string tenant)
    {
        using var ambient = AmbientTenantScope.Begin(tenant);

        return await host.Services.GetRequiredService<IWebhookStore>()
            .QueryDeliveriesAsync(new WebhookDeliveryQuery { TenantId = tenant });
    }

    /// <summary>Runs a graph whose end another party writes first; the run never reports that it waits.</summary>
    private static async Task<Guid> RunUntilClosedAsync(TraconTestHost host, string workflow)
    {
        using var response = await host.Client.PostAsJsonAsync(
            $"/tracon/api/workflows/{workflow}/run",
            new WorkflowRunHttpRequest { Message = "the draft" });

        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync());

        return RunIdOf(frames);
    }

    /// <summary>What the sink found when it heard a run waits.</summary>
    private sealed record Heard(Guid RunId, int Deliveries, WorkflowQueuedRun? Answer, Exception? Failure);

    /// <summary>Counts the recorded deliveries and then answers the request at once, inline in the sink.</summary>
    private sealed class DeliveryReadingSink(string tenant) : IRunEventSink
    {
        private readonly List<Heard> _heard = [];
        private IServiceProvider? _services;

        public bool Answer { get; init; } = true;

        public IReadOnlyList<Heard> Heard
        {
            get
            {
                lock (_heard)
                {
                    return [.. _heard];
                }
            }
        }

        public DeliveryReadingSink Attach(IServiceProvider services)
        {
            _services = services;

            return this;
        }

        public async ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            if (runEvent.Type != RunEventType.RunAwaitingInput)
            {
                return;
            }

            await using var scope = _services!.CreateAsyncScope();
            using var ambient = AmbientTenantScope.Begin(tenant);

            var deliveries = 0;
            WorkflowQueuedRun? answer = null;
            Exception? failure = null;

            try
            {
                deliveries = (await scope.ServiceProvider.GetRequiredService<IWebhookStore>()
                    .QueryDeliveriesAsync(new WebhookDeliveryQuery { TenantId = tenant }, CancellationToken.None)).Count;

                if (Answer)
                {
                    var requests = await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>()
                        .ListPendingRequestsAsync(runEvent.RunId, CancellationToken.None);

                    answer = await scope.ServiceProvider.GetRequiredService<IWorkflowRunQueue>().EnqueueRespondAsync(
                        new WorkflowEnqueueRespondRequest { RunId = runEvent.RunId, RequestId = requests[0].RequestId, Approved = true },
                        CancellationToken.None);
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            lock (_heard)
            {
                _heard.Add(new Heard(runEvent.RunId, deliveries, answer, failure));
            }
        }
    }

    /// <summary>Records whether the publish could be canceled.</summary>
    private sealed class TokenRecordingPublisher : IWebhookPublisher
    {
        private readonly List<bool> _cancelable = [];

        public IReadOnlyList<bool> Cancelable
        {
            get
            {
                lock (_cancelable)
                {
                    return [.. _cancelable];
                }
            }
        }

        public ValueTask<int> PublishAsync(string tenantId, string eventType, WebhookEventPayload payload, CancellationToken cancellationToken = default)
        {
            if (string.Equals(eventType, WebhookEvents.WorkflowRequestPending, StringComparison.Ordinal))
            {
                lock (_cancelable)
                {
                    _cancelable.Add(cancellationToken.CanBeCanceled);
                }
            }

            return ValueTask.FromResult(0);
        }
    }
}
