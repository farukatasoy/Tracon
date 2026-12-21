using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.NodeUsageHost;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A tenant's quota is read where a workflow's work begins, over the real host: a chain of paid nodes or
/// agent steps stops once the tenant's cost quota is spent, and another tenant's quota is another counter.
/// </summary>
/// <remarks>
/// <para>
/// The quota used to be read at the door only, so a workflow that waited for a person, or ran for hours, passed a
/// quota that was spent in its first minutes. The runner-level cases (<c>TreeQuotaGateTests</c>) prove the rules; these
/// prove the boundaries that carry them: the HTTP tenant, the container-built enforcer and store, the agent step's real
/// model pipeline, and the webhook the counter's threshold still publishes.
/// </para>
/// </remarks>
public sealed class TreeQuotaHostTests
{
    private const string TenantHeader = "X-Tracon-Tenant";

    [Fact]
    public async Task A_chain_of_paid_nodes_stops_at_the_tenants_cost_quota_and_the_threshold_webhook_still_comes()
    {
        var publisher = new RecordingPublisher();
        var synthesized = new Calls();

        await using var host = await StartAsync(
            builder => builder
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("speak", Speaks(5m))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("synthesize", Counts(synthesized)),
            services => services.AddSingleton<IWebhookPublisher>(publisher));

        await SaveRuleAsync(host, DefaultTenant(host), maxCost: 5m);
        await SaveAsync(host, Workflow, Function("speak"), Function("synthesize"));

        var run = await RecordAsync(host, await RunAsync(host));

        run.Status.ShouldBe(RunStatus.Failed);

        var error = run.Error.ShouldNotBeNull();

        error.Type.ShouldBe(TraconTenantQuotaExceededException.TenantQuotaExceededErrorType);
        error.Class.ShouldBe(RunErrorClass.QuotaExceeded);
        error.Message.ShouldContain("Could not start function node 'synthesize'", Case.Sensitive);
        error.Message.ShouldContain("daily cost quota for the whole tenant has been exceeded (5/5)", Case.Sensitive);
        synthesized.Count.ShouldBe(0);

        // The refusal does not lose what the first node spent, and the counter is written once.
        var counter = await DailyCounterAsync(host, Workflow);

        counter.Cost.ShouldBe(5m);
        counter.Runs.ShouldBe(1);

        // The threshold the counter crossed is announced as it always was.
        publisher.Events.ShouldContain(static entry => string.Equals(entry.EventType, WebhookEvents.QuotaThreshold, StringComparison.Ordinal));
        publisher.Events.ShouldContain(static entry => string.Equals(entry.EventType, WebhookEvents.RunFailed, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_agent_step_is_refused_once_the_step_before_it_spent_the_quota()
    {
        await using var host = await StartAsync(
            builder => builder
                .AddModelProvider(PricedProvider())
                .AddAgent(Writer("first-writer"))
                .AddAgent(Writer("second-writer")));

        // One turn of the priced model costs 0.016: the first step writes it when it ends.
        await SaveRuleAsync(host, DefaultTenant(host), maxCost: TurnCost);
        await SaveAsync(host, Workflow, Agent("first-writer"), Agent("second-writer"));

        var run = await RecordAsync(host, await RunAsync(host));

        run.Status.ShouldBe(RunStatus.Failed);

        var error = run.Error.ShouldNotBeNull();

        error.Type.ShouldBe(TraconTenantQuotaExceededException.TenantQuotaExceededErrorType);
        error.Message.ShouldContain("Could not call agent 'second-writer'", Case.Sensitive);

        var runs = await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { OnlyRootRuns = false, Take = 100 });

        runs.ShouldNotContain(static record => string.Equals(record.AgentName, "second-writer", StringComparison.Ordinal), "the refused step opened a run");

        var counter = await DailyCounterAsync(host, Workflow);

        counter.Cost.ShouldBe(TurnCost, "the first step's turn, written once by the step that spent it");
        counter.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task Another_tenants_quota_is_another_counter()
    {
        var synthesized = new Calls();

        await using var host = await StartAsync(
            builder =>
            {
                builder
                    .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("speak", Speaks(5m))
                    .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("synthesize", Counts(synthesized));

                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                });
            });

        // Poor has a quota of 1 and rich has none. The same workflow, saved for each.
        await SaveRuleAsync(host, "poor", maxCost: 1m);
        await SaveForAsync(host, "poor");
        await SaveForAsync(host, "rich");

        var spent = await RecordForAsync(host, "poor", await RunAsync(host, tenant: "poor"));

        spent.Error.ShouldNotBeNull().Type.ShouldBe(TraconTenantQuotaExceededException.TenantQuotaExceededErrorType);
        synthesized.Count.ShouldBe(0);

        // Poor's counter is spent, so poor's next run is refused at the door, as it always was.
        using var door = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/workflows/{Workflow}/run")
        {
            Content = JsonContent.Create(new WorkflowRunHttpRequest { Message = "go" }),
        };

        door.Headers.Add(TenantHeader, "poor");

        using var refused = await host.Client.SendAsync(door);

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        // The same host, another tenant: poor's counter is not rich's.
        var rich = await RecordForAsync(host, "rich", await RunAsync(host, tenant: "rich"));

        rich.Status.ShouldBe(RunStatus.Completed, rich.Error?.Message);
        synthesized.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_quota_that_is_off_never_refuses_a_node()
    {
        var synthesized = new Calls();

        await using var host = await StartAsync(
            builder => builder
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("speak", Speaks(5m))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("synthesize", Counts(synthesized)),
            services => services.Configure<TraconQuotaOptions>(options => options.Enabled = false));

        await SaveRuleAsync(host, DefaultTenant(host), maxCost: 1m);
        await SaveAsync(host, Workflow, Function("speak"), Function("synthesize"));

        (await RecordAsync(host, await RunAsync(host))).Status.ShouldBe(RunStatus.Completed);
        synthesized.Count.ShouldBe(1);
    }

    /// <summary>
    /// 🚨 A node's code that runs a catalog agent below the workflow joins the workflow's tree; it asked no quota, so a
    /// tenant whose token quota was spent kept calling the model from a function node. It is asked now, with the limits an
    /// agent step has: tokens and cost.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_agent_run_a_nodes_code_starts_below_the_workflow_is_refused_once_the_token_quota_is_spent(bool passesTheBudget)
    {
        // Passing the tree's budget is what the documentation tells a caller to do (a loop evaluator does): it is asked too.
        var calls = new Calls();

        await using var host = await StartAsync(
            builder => builder
                .AddModelProvider(PricedProvider())
                .AddAgent(Writer("first-writer"))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("ask-first", AsksWriter(calls, passesTheBudget))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("ask-second", AsksWriter(calls, passesTheBudget)));

        await SaveTokenRuleAsync(host, DefaultTenant(host), maxTokens: 1);
        await SaveAsync(host, Workflow, Function("ask-first"), Function("ask-second"));

        var run = await RecordAsync(host, await RunAsync(host));

        run.Status.ShouldBe(RunStatus.Failed);

        var error = run.Error.ShouldNotBeNull();

        error.Type.ShouldBe(TraconTenantQuotaExceededException.TenantQuotaExceededErrorType);
        error.Message.ShouldContain("Could not start agent 'first-writer'", Case.Sensitive);
        error.Message.ShouldContain("token quota", Case.Insensitive);
        calls.Count.ShouldBe(1, "the second node's agent run was refused before it started");

        // The refused child left no row: the tree holds the workflow and the one child that ran.
        var children = await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { ParentRunId = run.Id }, TestContext.Current.CancellationToken);
        children.ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task An_agent_run_a_nodes_code_starts_runs_while_the_token_quota_has_room()
    {
        var calls = new Calls();

        await using var host = await StartAsync(
            builder => builder
                .AddModelProvider(PricedProvider())
                .AddAgent(Writer("first-writer"))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("ask-first", AsksWriter(calls))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("ask-second", AsksWriter(calls)));

        await SaveTokenRuleAsync(host, DefaultTenant(host), maxTokens: 1_000_000);
        await SaveAsync(host, Workflow, Function("ask-first"), Function("ask-second"));

        (await RecordAsync(host, await RunAsync(host))).Status.ShouldBe(RunStatus.Completed);
        calls.Count.ShouldBe(2);
    }

    /// <summary>
    /// A child whose own token is cancelled after the counter took its entry, while it claims the thresholds that entry
    /// crossed, leaves the entry counted once: the tree's next start is asked against 10 of 15 tokens, not 20.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The cancellation used to come out of the quota write, and the tree took the entry back as if the counter did not
    /// have it. The counter did, so the next start counted the child's tokens twice and refused a start the quota allows.
    /// </para>
    /// <para>
    /// The same cancellation then made the run complete a second time, as cancelled, and that completion wrote the entry
    /// again: the counter itself held 20. A stop that lands after the entry is written now ends neither in a withdrawn
    /// ledger nor in a second entry.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task A_child_cancelled_while_it_claims_its_thresholds_does_not_make_the_tree_refuse_an_allowed_start()
    {
        var calls = new Calls();
        var quota = new CancelDuringClaimQuotaStore();
        var outcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await StartAsync(
            builder => builder
                .AddModelProvider(PricedProvider())
                .AddAgent(Writer("first-writer"))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("ask-cancelled", AsksWriterAndIsCancelledDuringItsClaim(quota, outcome))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("ask-second", AsksWriter(calls)),
            services =>
            {
                services.AddSingleton<IQuotaStore>(quota);
                services.Configure<TraconQuotaOptions>(static options => options.PublishThresholdToRunStream = true);
            });

        // One turn of the priced model spends 4 + 6 = 10 tokens.
        await SaveTokenRuleAsync(host, DefaultTenant(host), maxTokens: 15);
        await SaveAsync(host, Workflow, Function("ask-cancelled"), Function("ask-second"));

        var run = await RecordAsync(host, await RunAsync(host));

        quota.Cancelled.ShouldBeTrue("the child's token was cancelled during its threshold claims");

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        calls.Count.ShouldBe(1, "the second child started: 10 of 15 tokens were spent");
        (await outcome.Task).ShouldBe("cancelled", "the first child's own token stopped it");

        (await DailyCounterAsync(host, Workflow)).Tokens.ShouldBe(10, "the cancelled child's 10 tokens, written once");

        // The cancelled child completed a second time, as cancelled, and did not write its entry again.
        quota.Entries.Count(static entry => entry.Tokens == 10).ShouldBe(1, "one entry for the cancelled child");
    }

    /// <summary>
    /// A child whose own token is cancelled right after it claimed a threshold still writes the notice into its own
    /// stream: the threshold is claimed for the period, and the completion that follows the stop does not write again.
    /// </summary>
    [Fact]
    public async Task A_child_cancelled_after_it_claimed_a_threshold_still_writes_the_notice_into_its_stream()
    {
        var quota = new CancelDuringClaimQuotaStore { CancelAfterClaim = true };
        var outcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await StartAsync(
            builder => builder
                .AddModelProvider(PricedProvider())
                .AddAgent(Writer("first-writer"))
                .AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("ask-cancelled", AsksWriterAndIsCancelledDuringItsClaim(quota, outcome)),
            services =>
            {
                services.AddSingleton<IQuotaStore>(quota);
                services.Configure<TraconQuotaOptions>(static options => options.PublishThresholdToRunStream = true);
            });

        // The child's 10 tokens reach the limit: the 100% threshold is claimed by the child.
        await SaveTokenRuleAsync(host, DefaultTenant(host), maxTokens: 10);
        await SaveAsync(host, Workflow, Function("ask-cancelled"));

        var run = await RecordAsync(host, await RunAsync(host));

        quota.Cancelled.ShouldBeTrue("the child's token was cancelled after its claim");
        (await outcome.Task).ShouldBe("cancelled");

        var child = (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { ParentRunId = run.Id }, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        using var events = await host.Client.GetAsync(
            new Uri($"/tracon/api/runs/{child.Id}/events", UriKind.Relative),
            HttpCompletionOption.ResponseHeadersRead);
        var frames = await SseReader.ReadAllAsync(await events.Content.ReadAsStreamAsync());

        frames.Count(static frame => string.Equals(frame.Event, "custom", StringComparison.Ordinal)
                && frame.Data.Contains(RunEventCustomTypes.QuotaThreshold, StringComparison.Ordinal))
            .ShouldBe(1, "the threshold the child claimed is announced in its stream once");
    }

    /// <summary>
    /// A node whose code runs the writer with a token of its own, which the quota store cancels once the child's entry is
    /// written and the child reads the rules to claim its thresholds.
    /// </summary>
    private static Func<IServiceProvider, Func<List<ChatMessage>, Microsoft.Agents.AI.Workflows.IWorkflowContext, CancellationToken, ValueTask<List<ChatMessage>>>> AsksWriterAndIsCancelledDuringItsClaim(
        CancelDuringClaimQuotaStore quota,
        TaskCompletionSource<string> outcome)
        => provider => async (messages, _, token) =>
        {
            var agent = (await provider.GetRequiredService<IAgentCatalog>().ResolveAsync("first-writer", cancellationToken: token))
                .ShouldNotBeNull();

            using var childStop = CancellationTokenSource.CreateLinkedTokenSource(token);
            quota.CancelDuringNextChildClaim(childStop);

            try
            {
                await agent.RunAsync("Write.", options: new TraconRunOptions { ParentRunId = TraconRunContext.CurrentRunId }, cancellationToken: childStop.Token);
                outcome.TrySetResult("completed");
            }
            catch (OperationCanceledException) when (childStop.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // The child's own stop; the workflow goes on.
                outcome.TrySetResult("cancelled");
            }

            return messages;
        };

    /// <summary>
    /// The in-memory quota store, which cancels a child's token once: when the rules are read right after the child's entry
    /// (no run, some tokens) was written. That read is the first step of the child's threshold claims.
    /// </summary>
    private sealed class CancelDuringClaimQuotaStore : IQuotaStore
    {
        private readonly InMemoryQuotaStore _inner = new();
        private CancellationTokenSource? _armed;
        private int _childWritten;
        private int _cancelled;

        public bool Cancelled => Volatile.Read(ref _cancelled) == 1;

        /// <summary>Gets whether the child is stopped right after its first threshold claim instead of at the rule read.</summary>
        public bool CancelAfterClaim { get; init; }

        /// <summary>The entries written so far, in order.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<QuotaConsumption> Entries { get; } = new();

        public void CancelDuringNextChildClaim(CancellationTokenSource source) => Volatile.Write(ref _armed, source);

        public ValueTask AddUsageAsync(
            QuotaConsumption consumption,
            IReadOnlyDictionary<QuotaPeriod, DateOnly> periodStarts,
            CancellationToken cancellationToken = default)
        {
            Entries.Enqueue(consumption);
            var written = _inner.AddUsageAsync(consumption, periodStarts, cancellationToken);

            if (consumption is { Runs: 0, Tokens: > 0 } && Volatile.Read(ref _armed) is not null)
            {
                Volatile.Write(ref _childWritten, 1);
            }

            return written;
        }

        public async ValueTask<IReadOnlyList<QuotaDefinition>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            if (!CancelAfterClaim && Interlocked.Exchange(ref _childWritten, 0) == 1 && Interlocked.Exchange(ref _armed, null) is { } source)
            {
                await source.CancelAsync();
                Volatile.Write(ref _cancelled, 1);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return await _inner.ListAsync(tenantId, cancellationToken);
        }

        public ValueTask<QuotaDefinition?> GetAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => _inner.GetAsync(tenantId, id, cancellationToken);

        public ValueTask<QuotaDefinition> SaveAsync(QuotaDefinition definition, CancellationToken cancellationToken = default)
            => _inner.SaveAsync(definition, cancellationToken);

        public ValueTask<bool> DeleteAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => _inner.DeleteAsync(tenantId, id, cancellationToken);

        public ValueTask<IReadOnlyList<QuotaUsageRecord>> GetUsageAsync(QuotaUsageQuery query, CancellationToken cancellationToken = default)
            => _inner.GetUsageAsync(query, cancellationToken);

        public async ValueTask<bool> TryClaimThresholdNotificationAsync(
            string tenantId,
            string agentName,
            QuotaPeriod period,
            DateOnly periodStart,
            QuotaMetric metric,
            int thresholdPercent,
            CancellationToken cancellationToken = default)
        {
            var claimed = await _inner.TryClaimThresholdNotificationAsync(tenantId, agentName, period, periodStart, metric, thresholdPercent, cancellationToken);

            // The claim is made; the child is stopped before it can write the notice.
            if (CancelAfterClaim && claimed && Interlocked.Exchange(ref _childWritten, 0) == 1 && Interlocked.Exchange(ref _armed, null) is { } source)
            {
                await source.CancelAsync();
                Volatile.Write(ref _cancelled, 1);
            }

            return claimed;
        }
    }

    private static async Task SaveTokenRuleAsync(TraconTestHost host, string tenant, long maxTokens)
        => await host.Services.GetRequiredService<IQuotaStore>().SaveAsync(new QuotaDefinition
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            Period = QuotaPeriod.Daily,
            MaxTokens = maxTokens,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    /// <summary>A node whose code runs the catalog's writer below the workflow, as a code-defined executor does.</summary>
    private static Func<IServiceProvider, Func<List<ChatMessage>, Microsoft.Agents.AI.Workflows.IWorkflowContext, CancellationToken, ValueTask<List<ChatMessage>>>> AsksWriter(Calls calls, bool passesTheBudget = false)
        => provider => async (messages, _, token) =>
        {
            var agent = (await provider.GetRequiredService<IAgentCatalog>().ResolveAsync("first-writer", cancellationToken: token))
                .ShouldNotBeNull();

            await agent.RunAsync(
                "Write.",
                options: new TraconRunOptions
                {
                    ParentRunId = TraconRunContext.CurrentRunId,
                    Budget = passesTheBudget ? TraconRunContext.Current?.Budget : null,
                },
                cancellationToken: token);

            calls.Hit();

            return messages;
        };

    /// <summary>The run's record, read as the tenant it belongs to.</summary>
    private static async Task<RunRecord> RecordForAsync(TraconTestHost host, string tenant, Guid runId)
    {
        using var scope = AmbientTenantScope.Begin(tenant);

        return (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();
    }

    private static string DefaultTenant(TraconTestHost host)
        => host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<TraconOptions>>().Value.DefaultTenantId;

    private static async Task SaveRuleAsync(TraconTestHost host, string tenant, decimal maxCost)
        => await host.Services.GetRequiredService<IQuotaStore>().SaveAsync(new QuotaDefinition
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            Period = QuotaPeriod.Daily,
            MaxCost = maxCost,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    private static async Task SaveForAsync(TraconTestHost host, string tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/tracon/api/workflows/{Workflow}")
        {
            Content = JsonContent.Create(new WorkflowSaveRequest
            {
                Kind = WorkflowKind.Sequential,
                Nodes = [Function("speak"), Function("synthesize")],
            }),
        };

        request.Headers.Add(TenantHeader, tenant);

        using var saved = await host.Client.SendAsync(request);

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    private static Func<IServiceProvider, Func<List<ChatMessage>, Microsoft.Agents.AI.Workflows.IWorkflowContext, CancellationToken, ValueTask<List<ChatMessage>>>> Speaks(decimal amount)
        => _ => async (messages, context, _) =>
        {
            (await context.ReportUsageAsync(Speech(amount))).ShouldBeTrue();

            return messages;
        };

    private static Func<IServiceProvider, Func<List<ChatMessage>, Microsoft.Agents.AI.Workflows.IWorkflowContext, CancellationToken, ValueTask<List<ChatMessage>>>> Counts(Calls calls)
        => _ => (messages, _, _) =>
        {
            calls.Hit();

            return new ValueTask<List<ChatMessage>>(messages);
        };

    private sealed class Calls
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Hit() => Interlocked.Increment(ref _count);
    }

    private sealed class RecordingPublisher : IWebhookPublisher
    {
        private readonly List<(string EventType, WebhookEventPayload Payload)> _events = [];

        public IReadOnlyList<(string EventType, WebhookEventPayload Payload)> Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public ValueTask<int> PublishAsync(
            string tenantId,
            string eventType,
            WebhookEventPayload payload,
            CancellationToken cancellationToken = default)
        {
            lock (_events)
            {
                _events.Add((eventType, payload));
            }

            return new ValueTask<int>(1);
        }
    }
}
