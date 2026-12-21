using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
// The same alias reason as ApprovalAnsweredAfterDisconnectTests.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A workflow run or an agent run that an interruption closed has its own share in the quota counter, once.
/// </summary>
/// <remarks>
/// <para>
/// The share of a workflow root (one run and what its function nodes reported beyond tokens) is written when the run ends:
/// by the process that ran it. A process that died never wrote it, and the rows that close such a run (the recovery that
/// continues it and the reconciliation that claims it) wrote nothing, so the counter stayed below what the run had spent.
/// The closers now write it, after the row is closed, from the items the run reported. A closer that crashes between the two
/// steps loses the share; it never writes it twice.
/// </para>
/// <para>
/// The recovery cases play the crash the way <see cref="WorkflowRecoveryBudgetTests"/> does: a worker leases the job, its
/// second step hangs and ignores the run's token, and its lease is not renewed. The assertions come before the probe is
/// disposed, because disposing it lets the hung attempt finish, and that attempt has its own end.
/// </para>
/// </remarks>
public sealed class WorkflowInterruptionQuotaTests
{
    private const string User = "ada";
    private static readonly TimeSpan DeadLease = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task The_run_that_a_recovery_closed_writes_its_run_and_what_it_reported_to_the_counter_and_the_continuation_its_own()
    {
        var probe = new RecoveryProbe { FirstAmount = 0.3m, SecondAmount = 0.2m };
        var quota = new EntryRecordingQuotaStore();

        await using var host = await StartWithQuotaAsync(probe, quota);
        await using var lifetime = probe;
        await SaveRecoverableAsync(host);

        var headId = await EnqueueAsync(host);

        await StartDoomedAttemptAsync(host, probe, DeadLease);

        var job = await LeaseAsync(host, "survivor", TimeSpan.FromMinutes(5));
        await RunAttemptAsync(host, job, "survivor");

        var continuation = (await WorkflowRunsAsync(host)).Single(run => run.Id != headId);

        continuation.Status.ShouldBe(RunStatus.Completed, continuation.Error?.Message);

        var interrupted = EntriesOf(quota, headId);

        var entry = interrupted.ShouldHaveSingleItem("the run the recovery closed has one entry in the counter");

        entry.Runs.ShouldBe(1);
        entry.Tokens.ShouldBe(0);
        entry.Cost.ShouldBe(0.5m, "the two steps reported 0.3 and 0.2 before the process died");
        entry.AgentName.ShouldBe(Recoverable);
        entry.UserId.ShouldBe(User);

        var next = EntriesOf(quota, continuation.Id).ShouldHaveSingleItem();

        next.Runs.ShouldBe(1);
        next.Cost.ShouldBe(0.2m, "the continuation writes its own share, as it did before");
    }

    [Fact]
    public async Task A_process_that_comes_back_after_the_recovery_closed_its_run_does_not_write_the_run_again()
    {
        var probe = new RecoveryProbe { FirstAmount = 0.3m, SecondAmount = 0.2m };
        var quota = new EntryRecordingQuotaStore();

        await using var host = await StartWithQuotaAsync(probe, quota);
        var lifetime = probe;
        await SaveRecoverableAsync(host);

        var headId = await EnqueueAsync(host);

        await StartDoomedAttemptAsync(host, probe, DeadLease);

        var job = await LeaseAsync(host, "survivor", TimeSpan.FromMinutes(5));
        await RunAttemptAsync(host, job, "survivor");

        EntriesOf(quota, headId).Count.ShouldBe(1, "the recovery wrote the run");

        // The old process was not dead, only silent: it goes on and ends its run, which closes the row a second time.
        await lifetime.DisposeAsync();

        var after = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(headId)).ShouldNotBeNull();

        after.Status.ShouldNotBe(RunStatus.Running, "the old attempt ended and closed its row, the case this test is about");
        EntriesOf(quota, headId).Count.ShouldBe(1, "a run is counted once, by whoever closed it first");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_workflow_root_that_the_reconciliation_claimed_writes_its_run_and_what_it_reported_with_its_user(bool sqlite)
    {
        var quota = new EntryRecordingQuotaStore();
        using var database = sqlite ? new TempSqliteDatabase("interruption-quota") : null;
        await using var host = await StartReconcilingAsync(quota, database);

        var runId = await SeedOrphanAsync(host, kind: RunKind.Workflow, parent: null, events: true, amounts: [0.3m, 0.2m]);

        await WaitForReconciliationPassAsync(host, runId);

        var entry = EntriesOf(quota, runId).ShouldHaveSingleItem();

        entry.Runs.ShouldBe(1);
        entry.Tokens.ShouldBe(0);
        entry.Cost.ShouldBe(0.5m);
        entry.AgentName.ShouldBe(Orphan);
        entry.UserId.ShouldBe(User, "the claim of a SQL store does not return the user: the closer reads the row");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_agent_root_that_the_reconciliation_claimed_writes_its_run_and_what_its_tools_measured_with_its_user(bool sqlite)
    {
        var quota = new EntryRecordingQuotaStore();
        using var database = sqlite ? new TempSqliteDatabase("interruption-quota-agent") : null;
        await using var host = await StartReconcilingAsync(quota, database);

        // What an agent's tool reports sits on the call's own row; an agent writes no item of a function node.
        var runId = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: null, events: true, amounts: [], tools: [0.3m, 0.2m]);

        await WaitForReconciliationPassAsync(host, runId);

        var entry = EntriesOf(quota, runId).ShouldHaveSingleItem();

        entry.Runs.ShouldBe(1);
        entry.Tokens.ShouldBe(0, "the tokens of the run were on its own process, which is gone");
        entry.Cost.ShouldBe(0.5m);
        entry.AgentName.ShouldBe(Orphan);
        entry.UserId.ShouldBe(User, "the claim of a SQL store does not return the user: the closer reads the row");
    }

    [Fact]
    public async Task An_agent_run_that_ends_after_the_reconciliation_closed_its_row_adds_its_tokens_and_not_the_run_again()
    {
        // A process that was only silent: the reconciliation closes its row and counts the run, and the process then ends its
        // run. The run is in the counter once, and what only the process knows (its tokens) is added. The row keeps the close
        // the reconciliation wrote: a closed row is not written over, so the process's own end is in its events only.
        var quota = new EntryRecordingQuotaStore();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .AddModelProvider(new FakeModelProvider("quota-model")
                    .CallsTool("hold", new { }, inputTokens: 40, outputTokens: 12)
                    .RespondsWith("done", inputTokens: 55, outputTokens: 4))
                .AddTool(
                    (Func<CancellationToken, Task<string>>)(async cancellationToken =>
                    {
                        started.TrySetResult();
                        await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                        return "held";
                    }),
                    name: "hold",
                    description: "Waits until the test lets it go.")
                .AddAgent(new AgentDefinition
                {
                    Name = "slow-agent",
                    Instructions = "Give a short answer.",
                    Model = new ModelBinding { Provider = "quota-model", Model = "quota-1" },
                    ToolNames = ["hold"],
                }),
            configureServices: services =>
            {
                services.Configure<TraconOptions>(static options => options.Pricing.Currency = "USD");
                services.Configure<RunReconciliationOptions>(static options =>
                {
                    options.Enabled = true;

                    // The test claims the row itself, once.
                    options.ScanInterval = TimeSpan.FromHours(1);
                });
                services.AddSingleton<IQuotaStore>(quota);
                services.AddSingleton<IRunAttributionContext>(new SettableAttribution { UserId = User });
            });

        var call = host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/slow-agent/run", UriKind.Relative),
            new AgentRunRequest { Message = "go" },
            TestContext.Current.CancellationToken);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var runs = host.Services.GetRequiredService<IRunStore>();
        // The run beat its heart when it started, and the tool body signals a moment later. A claim that asks for one
        // millisecond of silence can land inside that moment on a fast machine and find nothing: it is repeated until the
        // run has been silent for the threshold. A claim that finds nothing changes nothing, so asking again is safe.
        var claimed = (await WaitUntil.ValueAsync(
                async () => await runs.ClaimOrphanedRunsAsync(TimeSpan.FromMilliseconds(1), 10, TestContext.Current.CancellationToken),
                static rows => rows.Count > 0,
                "the run that waits in its tool to be silent for the threshold"))
            .ShouldHaveSingleItem("the run that waits in its tool is the one the reconciliation claims");

        await host.Services.GetRequiredService<InterruptedRunQuotaWriter>().RecordAsync(claimed, ran: null, TestContext.Current.CancellationToken);

        EntriesOf(quota, claimed.Id).ShouldHaveSingleItem("the closer counted the run").Runs.ShouldBe(1);

        release.TrySetResult();
        using (await call)
        {
        }

        await WaitUntil.TrueAsync(
            () => Task.FromResult(EntriesOf(quota, claimed.Id).Any(static entry => entry.Tokens > 0)),
            "the run that was only silent to end its own run");

        var row = (await runs.GetRunAsync(claimed.Id)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Failed, "the first close is the one on record");
        row.Error.ShouldNotBeNull().Type.ShouldBe(TraconErrorTypes.Orphaned);

        var entries = EntriesOf(quota, claimed.Id);

        entries.Sum(static entry => entry.Runs).ShouldBe(1, "a run is counted once, by whoever closed it first");
        entries.Single(static entry => entry.Tokens > 0).Runs.ShouldBe(0, "the process adds what only it knows: its tokens");
        entries.Sum(static entry => entry.Tokens).ShouldBe(40 + 12 + 55 + 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_row_that_the_reconciliation_claimed_is_counted_when_it_ran_and_is_a_root_or_an_agent_below_one(bool sqlite)
    {
        var quota = new EntryRecordingQuotaStore();
        using var database = sqlite ? new TempSqliteDatabase("interruption-quota-scope") : null;
        await using var host = await StartReconcilingAsync(quota, database);

        var parent = await SeedOrphanAsync(host, kind: RunKind.Workflow, parent: null, events: true, amounts: []);
        var step = await SeedOrphanAsync(host, kind: RunKind.Workflow, parent: parent, events: true, amounts: [0.4m]);
        var agentStep = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: parent, events: true, amounts: [], tools: [0.4m]);
        var silentStep = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: parent, events: false, amounts: [], tools: [0.4m]);
        var neverRan = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: null, events: false, amounts: [], tools: [0.4m]);

        await WaitForReconciliationPassAsync(host, neverRan);

        quota.Entries.Select(static entry => entry.RunId).ShouldBe(
            [parent, agentStep],
            ignoreOrder: true,
            "a root that ran writes its run even with nothing reported, and an agent below it what its tools reported; a step of a " +
            "workflow and a row that never wrote an event write nothing");
        EntriesOf(quota, parent).Single().Cost.ShouldBeNull();

        var child = EntriesOf(quota, agentStep).Single();

        child.Runs.ShouldBe(0, "the run is the root's to count");
        child.Tokens.ShouldBe(0);
        child.Cost.ShouldBe(0.4m);
        child.AgentName.ShouldBe(Orphan, "the share lands in the root's counter");
        child.UserId.ShouldBe(User);

        _ = (step, silentStep);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_agent_that_was_claimed_writes_what_its_tools_reported_to_its_roots_counter_once(bool sqlite)
    {
        // A workflow [function that reports 0.10 -> agent]; the agent's first tool reports 0.30 and its second never returns, as
        // if the process had died in it. The claim closes both rows. Then the process, which was only silent, ends the run.
        var quota = new EntryRecordingQuotaStore();
        var held = new HeldTool();
        using var database = sqlite ? new TempSqliteDatabase("interruption-quota-child") : null;
        await using var host = await StartLiveAsync(quota, held, database);
        await SaveLiveWorkflowAsync(host);

        var call = host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/workflows/{LiveWorkflow}/run", UriKind.Relative),
            new WorkflowRunHttpRequest { Message = "go" },
            TestContext.Current.CancellationToken);

        await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var claimed = await ClaimSilentRunsAsync(host, count: 2);
        var root = claimed.Single(static row => row.ParentRunId is null);
        var child = claimed.Single(static row => row.ParentRunId is not null);

        root.Kind.ShouldBe(RunKind.Workflow);
        child.Kind.ShouldBe(RunKind.Agent);

        var writer = host.Services.GetRequiredService<InterruptedRunQuotaWriter>();

        foreach (var row in claimed)
        {
            await writer.RecordAsync(row, ran: null, TestContext.Current.CancellationToken);
        }

        var rootEntry = EntriesOf(quota, root.Id).ShouldHaveSingleItem();

        rootEntry.Runs.ShouldBe(1);
        rootEntry.Cost.ShouldBe(0.1m, "the function step reported 0.10");

        var childEntry = EntriesOf(quota, child.Id).ShouldHaveSingleItem("the claim writes the child's share");

        childEntry.Runs.ShouldBe(0);
        childEntry.Tokens.ShouldBe(0, "the tokens of the child were in its process");
        childEntry.Cost.ShouldBe(0.3m, "the paid tool settled before the process went silent");
        childEntry.AgentName.ShouldBe(LiveWorkflow, "the share lands in the root's counter");
        childEntry.UserId.ShouldBe(User);

        (await HttpCostAsync(host, LiveWorkflow)).ShouldBe(0.4m);

        // The process was only silent: it ends the child and the workflow.
        held.Release.TrySetResult();
        using (await call)
        {
        }

        await WaitUntil.TrueAsync(
            () => Task.FromResult(EntriesOf(quota, child.Id).Any(static entry => entry.Tokens > 0)),
            "the process that was only silent to end its child");

        var childEntries = EntriesOf(quota, child.Id);

        childEntries.Sum(static entry => entry.Cost ?? 0m).ShouldBe(0.3m, "the tool amount is counted once, by the claim");
        childEntries.Sum(static entry => entry.Runs).ShouldBe(0);
        EntriesOf(quota, root.Id).Sum(static entry => entry.Runs).ShouldBe(1, "the workflow is counted once");
        (await HttpCostAsync(host, LiveWorkflow)).ShouldBe(0.4m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_agent_root_that_does_not_stream_and_was_claimed_writes_what_its_tools_reported_once(bool sqlite)
    {
        // The rows of a run that does not stream used to be written when the run ended, so a claim found none and counted 0.
        var quota = new EntryRecordingQuotaStore();
        var held = new HeldTool();
        using var database = sqlite ? new TempSqliteDatabase("interruption-quota-root") : null;
        await using var host = await StartLiveAsync(quota, held, database);

        var agent = (await host.Services.GetRequiredService<IAgentCatalog>()
                .ResolveAsync(LiveAgent, cancellationToken: TestContext.Current.CancellationToken))
            .ShouldNotBeNull();

        var run = agent.RunAsync("go", cancellationToken: TestContext.Current.CancellationToken);

        await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var claimed = (await ClaimSilentRunsAsync(host, count: 1)).ShouldHaveSingleItem();

        await host.Services.GetRequiredService<InterruptedRunQuotaWriter>().RecordAsync(claimed, ran: null, TestContext.Current.CancellationToken);

        var entry = EntriesOf(quota, claimed.Id).ShouldHaveSingleItem();

        entry.Runs.ShouldBe(1);
        entry.Cost.ShouldBe(0.3m, "the paid tool settled before the process went silent");
        (await HttpCostAsync(host, LiveAgent)).ShouldBe(0.3m);

        held.Release.TrySetResult();
        _ = await run;

        await WaitUntil.TrueAsync(
            () => Task.FromResult(EntriesOf(quota, claimed.Id).Any(static entry => entry.Tokens > 0)),
            "the process that was only silent to end its run");

        var entries = EntriesOf(quota, claimed.Id);

        entries.Sum(static entry => entry.Runs).ShouldBe(1);
        entries.Sum(static entry => entry.Cost ?? 0m).ShouldBe(0.3m, "the tool amount is counted once, by the claim");
        (await host.Services.GetRequiredService<IRunStore>().ListToolInvocationsAsync(claimed.Id, TestContext.Current.CancellationToken))
            .Count(static row => string.Equals(row.ToolName, Paid, StringComparison.Ordinal))
            .ShouldBe(1, "the row written when the call settled is not written again when the run ends");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_share_of_a_claimed_child_lands_in_its_own_tenants_root_counter(bool sqlite)
    {
        // The claim has no tenant of its own: each child is read under its row's tenant and written to its root's counter.
        var quota = new EntryRecordingQuotaStore();
        using var database = sqlite ? new TempSqliteDatabase("interruption-quota-tenants") : null;
        await using var host = await StartReconcilingAsync(quota, database);

        var ownRoot = await SeedOrphanAsync(host, kind: RunKind.Workflow, parent: null, events: true, amounts: [], name: "own-root");
        var ownChild = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: ownRoot, events: true, amounts: [], tools: [0.3m], name: "own-step");
        var otherRoot = await SeedOrphanAsync(host, kind: RunKind.Workflow, parent: null, events: true, amounts: [], name: "other-root", tenant: OtherTenant);
        var otherChild = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: otherRoot, events: true, amounts: [], tools: [0.5m], name: "other-step", tenant: OtherTenant);

        await WaitForReconciliationPassAsync(host, otherChild, OtherTenant);

        var tenant = host.Services.GetRequiredService<ITenantContext>().TenantId;
        var own = EntriesOf(quota, ownChild).ShouldHaveSingleItem();

        own.TenantId.ShouldBe(tenant);
        own.AgentName.ShouldBe("own-root");
        own.Cost.ShouldBe(0.3m);

        var other = EntriesOf(quota, otherChild).ShouldHaveSingleItem();

        other.TenantId.ShouldBe(OtherTenant);
        other.AgentName.ShouldBe("other-root");
        other.Cost.ShouldBe(0.5m);
    }

    [Fact]
    public async Task A_claimed_child_whose_root_row_is_gone_attributes_to_the_child_and_the_pass_goes_on()
    {
        var quota = new EntryRecordingQuotaStore();
        using var logs = new RecordingLoggerProvider();
        await using var host = await StartReconcilingAsync(quota, database: null, logs: logs);

        // A root that the retention removed: the child names it and nothing else does.
        var orphanChild = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: TraconId.NewId(), events: true, amounts: [], tools: [0.3m]);
        var root = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: null, events: true, amounts: [], tools: [0.2m]);

        await WaitForReconciliationPassAsync(host, root);

        EntriesOf(quota, orphanChild).ShouldHaveSingleItem().Cost.ShouldBe(0.3m, "child tool spend is not dropped when the root row is gone");
        EntriesOf(quota, root).ShouldHaveSingleItem().Cost.ShouldBe(0.2m, "the same pass goes on to the next row");
        logs.AllText.ShouldContain($"The root of interrupted run {orphanChild} is gone", Case.Sensitive);
    }

    [Fact]
    public async Task A_threshold_the_share_of_a_claimed_agent_root_crosses_with_no_subscriber_is_announced_by_the_next_run()
    {
        // A closed run has no stream, and no webhook subscriber listens: a claim here would silence the threshold for the
        // rest of the day. It is left open, and the next run of the same counter claims it into its own stream.
        var quota = new EntryRecordingQuotaStore();
        await using var host = await StartReconcilingAsync(quota, database: null, publishToRunStream: true);
        await SaveTenantCostRuleAsync(host, maxCost: 0.5m);

        var runId = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: null, events: true, amounts: [], tools: [0.4m]);

        await WaitForReconciliationPassAsync(host, runId);

        EntriesOf(quota, runId).ShouldHaveSingleItem().Cost.ShouldBe(0.4m, "the closed run's share is in the counter: 0.4 of 0.5");

        (await QuotaNoticesOfNextRunAsync(host)).ShouldHaveSingleItem("the threshold the closed run crossed is announced once, by the next run");
    }

    [Fact]
    public async Task A_threshold_the_share_of_a_claimed_agent_root_crosses_with_a_subscriber_is_published_once()
    {
        var quota = new EntryRecordingQuotaStore();
        var publisher = new ThresholdRecordingPublisher();
        await using var host = await StartReconcilingAsync(quota, database: null, publishToRunStream: true, publisher);
        await SaveTenantCostRuleAsync(host, maxCost: 0.5m);

        var runId = await SeedOrphanAsync(host, kind: RunKind.Agent, parent: null, events: true, amounts: [], tools: [0.4m]);

        await WaitForReconciliationPassAsync(host, runId);

        publisher.Thresholds.ShouldHaveSingleItem().RunId.ShouldBe(runId.ToString());

        (await QuotaNoticesOfNextRunAsync(host)).ShouldBeEmpty("the webhook announced it; the next run's stream does not repeat it");
        publisher.Thresholds.Count.ShouldBe(1);
    }

    private static async Task SaveTenantCostRuleAsync(TraconTestHost host, decimal maxCost)
    {
        using var response = await host.Client.PutAsJsonAsync(
            new Uri("/tracon/api/quotas", UriKind.Relative),
            new QuotaSaveRequest { AgentName = null, Period = QuotaPeriod.Daily, MaxCost = maxCost, Enabled = true });

        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Runs an agent of the same tenant on the streaming endpoint and returns the quota notices its stream carried.</summary>
    private static async Task<List<SseFrame>> QuotaNoticesOfNextRunAsync(TraconTestHost host)
    {
        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/kod-agent/run", UriKind.Relative),
            new AgentRunRequest { Message = "next" });

        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync());

        frames[^1].Event.ShouldBe("done");

        return [.. frames.Where(static frame => string.Equals(frame.Event, "custom", StringComparison.Ordinal)
            && frame.Data.Contains(RunEventCustomTypes.QuotaThreshold, StringComparison.Ordinal))];
    }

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

    private const string Orphan = "doomed-workflow";
    private const string OtherTenant = "other-tenant";
    private const string LiveWorkflow = "paid-workflow";
    private const string LiveAgent = "paid-agent";
    private const string ChargeStep = "charge";
    private const string Paid = "pay";
    private const string Hold = "hold";

    private static List<QuotaConsumption> EntriesOf(EntryRecordingQuotaStore quota, Guid runId)
        => [.. quota.Entries.Where(entry => entry.RunId == runId)];

    private static Task<TraconTestHost> StartWithQuotaAsync(RecoveryProbe probe, EntryRecordingQuotaStore quota)
        => StartAsync(
            probe,
            runWorker: false,
            configureServices: services =>
            {
                services.Configure<TraconOptions>(static options => options.Pricing.Currency = "USD");
                services.AddSingleton<IQuotaStore>(quota);
                services.AddSingleton<IRunAttributionContext>(new SettableAttribution { UserId = User });
            });

    private static Task<TraconTestHost> StartReconcilingAsync(
        EntryRecordingQuotaStore quota,
        TempSqliteDatabase? database,
        bool publishToRunStream = false,
        IWebhookPublisher? publisher = null,
        RecordingLoggerProvider? logs = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                if (database is not null)
                {
                    builder.UseSqlite(database.ConnectionString);
                }

                builder.AddAgent(TestData.Definition());
            },
            configureServices: services =>
            {
                services.Configure<TraconOptions>(static options => options.Pricing.Currency = "USD");
                services.Configure<RunReconciliationOptions>(static options =>
                {
                    options.Enabled = true;
                    options.ScanInterval = TimeSpan.FromMilliseconds(30);
                    options.OrphanThreshold = TimeSpan.FromMinutes(5);
                    options.HeartbeatInterval = TimeSpan.FromSeconds(30);
                });
                services.AddSingleton<IQuotaStore>(quota);
                services.Configure<TraconQuotaOptions>(options => options.PublishThresholdToRunStream = publishToRunStream);

                if (publisher is not null)
                {
                    services.AddSingleton(publisher);
                }

                if (logs is not null)
                {
                    services.AddSingleton<ILoggerProvider>(logs);
                }
            });

    /// <summary>
    /// Starts a host whose agent calls a tool that reports 0.30 and then a tool that waits for the test, and whose workflow runs a
    /// function step that reports 0.10 and then that agent. The test claims the rows itself, once.
    /// </summary>
    private static Task<TraconTestHost> StartLiveAsync(EntryRecordingQuotaStore quota, HeldTool held, TempSqliteDatabase? database)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                if (database is not null)
                {
                    builder.UseSqlite(database.ConnectionString);
                }

                builder.UseWorkflows();
                builder
                    .AddModelProvider(new FakeModelProvider("quota-model")
                        .CallsTool(Paid, new { }, inputTokens: 40, outputTokens: 12)
                        .CallsTool(Hold, new { }, inputTokens: 30, outputTokens: 6)
                        .RespondsWith("done", inputTokens: 55, outputTokens: 4))
                    .AddTool(
                        (Func<string>)(() =>
                        {
                            TraconToolUsage.Report(RecoveryProbe.Spent(0.3m)).ShouldBeTrue();

                            return "paid";
                        }),
                        name: Paid,
                        description: "Reports what it spent.")
                    .AddTool(
                        (Func<CancellationToken, Task<string>>)(async cancellationToken =>
                        {
                            held.Started.TrySetResult();
                            await held.Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                            return "held";
                        }),
                        name: Hold,
                        description: "Waits until the test lets it go.")
                    .AddAgent(new AgentDefinition
                    {
                        Name = LiveAgent,
                        Description = "Pays and waits.",
                        Instructions = "Give a short answer.",
                        Model = new ModelBinding { Provider = "quota-model", Model = "quota-1" },
                        ToolNames = [Paid, Hold],
                    });

                builder.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>(
                    ChargeStep,
                    _ => async (messages, context, _) =>
                    {
                        await context.ReportUsageAsync(RecoveryProbe.Spent(0.1m)).ConfigureAwait(false);

                        return messages;
                    });
            },
            configureServices: services =>
            {
                services.Configure<TraconOptions>(static options => options.Pricing.Currency = "USD");
                services.Configure<RunReconciliationOptions>(static options =>
                {
                    options.Enabled = true;
                    options.ScanInterval = TimeSpan.FromHours(1);
                });
                services.AddSingleton<IQuotaStore>(quota);
                services.AddSingleton<IRunAttributionContext>(new SettableAttribution { UserId = User });
            });

    private static async Task SaveLiveWorkflowAsync(TraconTestHost host)
    {
        using var saved = await host.Client.PutAsJsonAsync(
            new Uri($"/tracon/api/workflows/{LiveWorkflow}", UriKind.Relative),
            new WorkflowSaveRequest
            {
                Kind = WorkflowKind.Sequential,
                Nodes =
                [
                    new WorkflowNodeReference { Name = ChargeStep, Kind = WorkflowNodeKind.Function },
                    new WorkflowNodeReference { Name = LiveAgent, Kind = WorkflowNodeKind.Agent },
                ],
            });

        saved.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Claims running rows until <paramref name="count"/> are claimed. A run beats its heart when it starts, and a claim that asks
    /// for one millisecond of silence can land inside that moment; a claim that finds nothing changes nothing, so it is repeated.
    /// </summary>
    private static async Task<List<RunRecord>> ClaimSilentRunsAsync(TraconTestHost host, int count)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var claimed = new List<RunRecord>();

        await WaitUntil.TrueAsync(
            async () =>
            {
                claimed.AddRange(await runs.ClaimOrphanedRunsAsync(TimeSpan.FromMilliseconds(1), 10, TestContext.Current.CancellationToken));

                return claimed.Count >= count;
            },
            $"{count} running rows to be silent for the threshold");

        claimed.Count.ShouldBe(count);

        return claimed;
    }

    /// <summary>Reads the daily cost of a counter through <c>GET /api/quotas/usage</c>, the answer a consumer sees.</summary>
    private static async Task<decimal> HttpCostAsync(TraconTestHost host, string agentName)
    {
        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/quotas/usage?agentName={agentName}&period=Daily", UriKind.Relative));
        var body = await TraconTestHost.ReadJsonAsync(response);

        return body.GetProperty("usage").EnumerateArray()
            .Select(static record => record.GetProperty("cost").GetDecimal())
            .DefaultIfEmpty(0m)
            .Sum();
    }

    /// <summary>The tool that waits: it says when it started and returns when the test lets it go.</summary>
    private sealed class HeldTool
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task<Guid> EnqueueAsync(TraconTestHost host)
    {
        using var accepted = await PostAsync(host, $"/api/workflows/{Recoverable}/run", new WorkflowRunHttpRequest { Message = "episode 7" });

        return await AcceptedRunIdAsync(accepted);
    }

    /// <summary>
    /// Writes a run that a process left behind: started ten minutes ago, no heartbeat, still marked running.
    /// </summary>
    /// <remarks>
    /// The run is opened <see cref="RunStatus.Queued"/>, which a reconciliation pass does not touch without a heartbeat, and
    /// becomes <see cref="RunStatus.Running"/> only after everything it reported is in the store. The scan runs every 30 ms
    /// on its own thread, so a run that was Running from its first write could be claimed between that write and the next:
    /// the closer then counted the run with less than it had reported (a cost of <see langword="null"/> instead of 0.5),
    /// or took sequence 0 of the event stream before the seed wrote it. The window is a few milliseconds, and a loaded
    /// machine widens it.
    /// </remarks>
    private static async Task<Guid> SeedOrphanAsync(
        TraconTestHost host,
        RunKind kind,
        Guid? parent,
        bool events,
        decimal[] amounts,
        decimal[]? tools = null,
        string name = Orphan,
        string? tenant = null)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        tenant ??= host.Services.GetRequiredService<ITenantContext>().TenantId;
        var runId = TraconId.NewId();

        // A row of another tenant is written under that tenant, the way its own process would have written it.
        using var tenantScope = AmbientTenantScope.Begin(tenant);

        var start = new RunStartInfo
        {
            RunId = runId,
            AgentName = name,
            WorkflowName = kind == RunKind.Workflow ? name : null,
            Kind = kind,
            ParentRunId = parent,
            RootRunId = parent,
            Depth = parent is null ? 0 : 1,
            Status = RunStatus.Queued,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            TenantId = tenant,
            UserId = User,
        };

        await runs.StartRunAsync(start);

        if (events)
        {
            await runs.AppendEventAsync(new RunEvent
            {
                RunId = runId,
                Sequence = 0,
                Type = RunEventType.RunStarted,
                Timestamp = DateTimeOffset.UtcNow.AddMinutes(-10),
                TenantId = tenant,
            });
        }

        foreach (var amount in amounts)
        {
            await runs.RecordNonTokenUsageAsync(new NonTokenUsageRecord
            {
                Id = TraconId.NewId(),
                RunId = runId,
                NodeName = "synthesize",
                Usage = RecoveryProbe.Spent(amount),
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-9),
                TenantId = tenant,
            });
        }

        foreach (var (amount, index) in (tools ?? []).Select(static (amount, index) => (amount, index)))
        {
            await runs.RecordToolInvocationAsync(new ToolInvocationRecord
            {
                Id = TraconId.NewId(),
                RunId = runId,
                ToolName = "synthesize_speech",
                ToolCallId = $"call-{index}",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-9),
                TenantId = tenant,
                Usage = RecoveryProbe.Spent(amount),
            });
        }

        // Only now is the run an orphan: the row reads Running, with everything it reported already written.
        (await runs.PromoteQueuedRunAsync(start with { Status = RunStatus.Running })).ShouldBeTrue("the seeded row left the queue");

        return runId;
    }

    /// <summary>
    /// Waits until a reconciliation pass has closed the run and a LATER pass has closed a sentinel: passes run one at a time,
    /// and a pass writes the quota of the runs it claimed before it ends, so the earlier pass is over.
    /// </summary>
    private static async Task WaitForReconciliationPassAsync(TraconTestHost host, Guid runId, string? tenant = null)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var defaultTenant = host.Services.GetRequiredService<ITenantContext>().TenantId;
        tenant ??= defaultTenant;

        await WaitUntil.TrueAsync(
            async () =>
            {
                using (AmbientTenantScope.Begin(tenant))
                {
                    return (await runs.GetRunAsync(runId))?.Status == RunStatus.Failed;
                }
            },
            $"the reconciler to close run {runId}");

        var sentinelId = TraconId.NewId();

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = sentinelId,
            AgentName = "sentinel",
            Status = RunStatus.Running,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            TenantId = defaultTenant,
        });

        await WaitUntil.TrueAsync(
            async () => (await runs.GetRunAsync(sentinelId))?.Status == RunStatus.Failed,
            "a later reconciliation pass to close the sentinel run");
    }
}
