using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.NodeUsageHost;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A threshold that a workflow root's own share crosses is either announced or left for the next run to claim: the root
/// writes no notice into its own stream, so with no webhook subscriber its claim would be heard by no one.
/// </summary>
/// <remarks>
/// <para>
/// The root claimed the threshold and dropped what it claimed, so with no subscriber the threshold was silent for the rest
/// of its period, although <see cref="TraconQuotaOptions.PublishThresholdToRunStream"/> promises a notice in the stream of
/// the run that crossed it. The root now claims only when a subscriber listens.
/// </para>
/// <para>
/// The threshold is crossed by what a function node reported: 0.4 of a 0.5 daily limit of the tenant, past 80%.
/// </para>
/// </remarks>
public sealed class WorkflowRootQuotaThresholdTests
{
    private const decimal CostLimit = 0.5m;

    [Fact]
    public async Task A_threshold_the_workflow_root_crosses_with_no_subscriber_is_announced_by_the_next_run()
    {
        await using var host = await StartHostAsync(publisher: null);

        var workflowFrames = await RunWorkflowAsync(host, Function("speak"));

        QuotaNotices(workflowFrames).ShouldBeEmpty("the root writes no notice into its own stream");
        (await TenantCostAsync(host)).ShouldBe(0.4m);

        (await QuotaNoticesOfNextAgentRunAsync(host)).ShouldHaveSingleItem("the threshold the root crossed is announced once, by the next run");
    }

    [Fact]
    public async Task A_threshold_the_workflow_root_crosses_with_a_subscriber_is_published_once()
    {
        var publisher = new ThresholdRecordingPublisher();

        await using var host = await StartHostAsync(publisher);

        await RunWorkflowAsync(host, Function("speak"));

        publisher.Thresholds.ShouldHaveSingleItem().ThresholdPercent.ShouldBe(80);

        (await QuotaNoticesOfNextAgentRunAsync(host)).ShouldBeEmpty("the webhook announced it; the next run's stream does not repeat it");
        publisher.Thresholds.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_threshold_the_workflow_root_left_open_is_announced_in_the_stream_of_a_later_workflows_agent_step()
    {
        // What a later workflow does with the open threshold: its agent step is a run of its own, with a stream that is
        // still open when it writes its entry, so the step claims the threshold and writes the notice into the step's
        // own stream (GET /api/runs/{step}/events), as a child agent run does. The workflow's stream does not carry it.
        await using var host = await StartHostAsync(publisher: null);

        await RunWorkflowAsync(host, Function("speak"));

        var later = await RunWorkflowAsync(host, Agent("writer"));
        var workflowRunId = JsonDocument.Parse(later.First(static frame => string.Equals(frame.Event, "run", StringComparison.Ordinal)).Data)
            .RootElement.GetProperty("runId").GetGuid();

        QuotaNotices(later).ShouldBeEmpty("a step's notice is in the step's stream, not the workflow's");

        var step = (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { OnlyRootRuns = false, Take = 50 }))
            .Single(run => run.ParentRunId == workflowRunId && run.Kind == RunKind.Agent);

        using var events = await host.Client.GetAsync(
            new Uri($"/tracon/api/runs/{step.Id}/events", UriKind.Relative),
            HttpCompletionOption.ResponseHeadersRead);

        QuotaNotices(await SseReader.ReadAllAsync(await events.Content.ReadAsStreamAsync()))
            .ShouldHaveSingleItem("the agent step claimed the threshold the root left open and wrote it into its own stream");
    }

    private static Task<TraconTestHost> StartHostAsync(IWebhookPublisher? publisher)
        => NodeUsageHost.StartAsync(
            builder => builder
                .AddModelProvider(PricedProvider())
                .AddAgent(Writer())
                .AddWorkflowFunction<List<Microsoft.Extensions.AI.ChatMessage>, List<Microsoft.Extensions.AI.ChatMessage>>(
                    "speak",
                    _ => async (messages, context, _) =>
                    {
                        (await context.ReportUsageAsync(Speech(0.4m))).ShouldBeTrue();

                        return messages;
                    }),
            configureServices: services =>
            {
                services.Configure<TraconQuotaOptions>(static options => options.PublishThresholdToRunStream = true);

                if (publisher is not null)
                {
                    services.AddSingleton(publisher);
                }
            });

    private static async Task<List<SseFrame>> RunWorkflowAsync(TraconTestHost host, params WorkflowNodeReference[] nodes)
    {
        var name = $"wf-{Guid.NewGuid():N}";

        await SaveAsync(host, name, nodes);
        await SaveTenantCostRuleAsync(host);

        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/workflows/{name}/run", UriKind.Relative),
            new WorkflowRunHttpRequest { Message = "go" });

        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync());
    }

    /// <summary>Saves the tenant-wide cost rule once; saving it again keeps the one rule.</summary>
    private static async Task SaveTenantCostRuleAsync(TraconTestHost host)
    {
        using (var listed = await host.Client.GetAsync(new Uri("/tracon/api/quotas", UriKind.Relative)))
        {
            var rules = await TraconTestHost.ReadJsonAsync(listed);

            if (rules.GetArrayLength() > 0)
            {
                return;
            }
        }

        using var response = await host.Client.PutAsJsonAsync(
            new Uri("/tracon/api/quotas", UriKind.Relative),
            new QuotaSaveRequest { AgentName = null, Period = QuotaPeriod.Daily, MaxCost = CostLimit, Enabled = true });

        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static async Task<decimal> TenantCostAsync(TraconTestHost host)
    {
        using var response = await host.Client.GetAsync(new Uri("/tracon/api/quotas/usage?agentName=&period=Daily", UriKind.Relative));
        var body = await TraconTestHost.ReadJsonAsync(response);

        return body.GetProperty("usage").EnumerateArray()
            .Where(static record => record.GetProperty("agentName").GetString() is null or "")
            .Select(static record => record.GetProperty("cost").GetDecimal())
            .Single();
    }

    private static async Task<List<SseFrame>> QuotaNoticesOfNextAgentRunAsync(TraconTestHost host)
    {
        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/writer/run", UriKind.Relative),
            new AgentRunRequest { Message = "next" });

        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync());

        frames[^1].Event.ShouldBe("done");

        return QuotaNotices(frames);
    }

    private static List<SseFrame> QuotaNotices(List<SseFrame> frames)
        => [.. frames.Where(static frame => string.Equals(frame.Event, "custom", StringComparison.Ordinal)
            && frame.Data.Contains(RunEventCustomTypes.QuotaThreshold, StringComparison.Ordinal))];

    /// <summary>A webhook publisher that keeps the quota thresholds it is given; a subscriber always listens.</summary>
    private sealed class ThresholdRecordingPublisher : IWebhookPublisher
    {
        private readonly List<WebhookQuotaSummary> _thresholds = [];

        public IReadOnlyList<WebhookQuotaSummary> Thresholds
        {
            get
            {
                lock (_thresholds)
                {
                    return [.. _thresholds];
                }
            }
        }

        public ValueTask<int> PublishAsync(string tenantId, string eventType, WebhookEventPayload payload, CancellationToken cancellationToken = default)
        {
            if (string.Equals(eventType, WebhookEvents.QuotaThreshold, StringComparison.Ordinal) && payload.Quota is { } quota)
            {
                lock (_thresholds)
                {
                    _thresholds.Add(quota);
                }
            }

            return new ValueTask<int>(1);
        }
    }
}
