using System.Diagnostics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// A parent or a root that this tenant cannot see is written nowhere: not on the run's row, not in the run's scope, not on
/// its span. The run becomes a root of its own tree, inside a scope of another tenant and outside any scope alike.
/// </summary>
/// <remarks>
/// <para>
/// Before, the id was kept as given. Inside a scope of another tenant the row held that tenant's run as its parent; outside
/// any scope the row held it as both parent and root, the run sat one level down and so was never counted as a run on the
/// quota counter, and the scope carried the other tenant's id to the cancellation registry and to the runs started below.
/// </para>
/// <para>
/// 🚨 "Outside any scope" is a case with no scope open at all. A plain <c>Task.Run</c> inside an open scope still carries
/// that scope: the execution context flows into the task.
/// </para>
/// </remarks>
public sealed partial class ChildParentLineageTests
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";

    [Fact]
    public async Task Inside_a_scope_of_another_tenant_the_evaluation_pattern_does_not_join_its_tree()
    {
        var world = new World();
        await using var provider = world.Build();
        var parentId = Guid.CreateVersion7();
        var childId = Guid.CreateVersion7();

        using (Enter(ForeignScope(parentId)))
        using (AmbientTenantScope.Begin(TenantB))
        {
            // The shape the evaluation example suggests: the parent, its root and one level down.
            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = parentId, RootRunId = parentId, Depth = 1 });
        }

        var scope = world.WriterScopes.ShouldHaveSingleItem();

        scope.RootRunId.ShouldBe(childId, "the run is the root of its own tree");
        scope.Depth.ShouldBe(0);

        await ShouldBeARootAsync(provider, childId, TenantB);
    }

    [Fact]
    public async Task Inside_a_scope_of_another_tenant_the_evaluation_pattern_leaves_that_tenants_budget_and_counter_alone()
    {
        var world = new World();
        await using var provider = world.Build();
        var parentId = Guid.CreateVersion7();
        var childId = Guid.CreateVersion7();
        var account = new TreeAccount("default", "flow", "user-a", Quota: null);
        var budget = new AgentRunBudget { Account = account };

        using (Enter(ForeignScope(parentId) with { Budget = budget }))
        using (AmbientTenantScope.Begin(TenantB))
        {
            // The whole evaluation pattern: the parent, its root, one level down and the parent's budget.
            await RunWriterAsync(
                provider,
                new TraconRunOptions { RunId = childId, ParentRunId = parentId, RootRunId = parentId, Depth = 1, Budget = budget });
        }

        budget.Account.ShouldBeSameAs(account, "the other tenant's tree keeps its counter");
        budget.ConsumedTokens.ShouldBe(0, "nothing is spent against the other tenant's ceiling");

        var scope = world.WriterScopes.ShouldHaveSingleItem();

        scope.Budget.ShouldNotBeSameAs(budget);
        scope.Budget.ShouldNotBeNull().Account.ShouldNotBeNull().TenantId.ShouldBe(TenantB);
        (await WriterCounterAsync(provider, TenantB)).Runs.ShouldBe(1, "the run counts under its own tree");
        (await provider.GetRequiredService<IQuotaStore>().GetUsageAsync(new QuotaUsageQuery { TenantId = "default" }, Token))
            .ShouldBeEmpty("nothing reaches the other tenant's counter");
    }

    [Fact]
    public async Task A_dropped_parent_of_the_same_tenant_leaves_the_budget_it_was_given_with_its_tree()
    {
        var world = new World();
        await using var provider = world.Build();
        var childId = Guid.CreateVersion7();
        var account = new TreeAccount("default", "flow", "user-a", Quota: null);
        var budget = new AgentRunBudget { Account = account };

        // The parent's row is not written yet: the run is a root, and the budget of the tree it meant to join stays that tree's.
        await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = Guid.CreateVersion7(), Budget = budget });

        budget.Account.ShouldBeSameAs(account);
        budget.ConsumedTokens.ShouldBe(0);
        world.WriterScopes.ShouldHaveSingleItem().Budget.ShouldNotBeSameAs(budget);
        await ShouldBeARootAsync(provider, childId, "default");
        (await WriterCounterAsync(provider, "default")).Runs.ShouldBe(1);
    }

    [Fact]
    public async Task A_root_never_takes_a_budget_whose_counter_names_another_tenant()
    {
        var world = new World();
        await using var provider = world.Build();
        var account = new TreeAccount("default", "flow", "user-a", Quota: null);
        var budget = new AgentRunBudget { Account = account };

        using (AmbientTenantScope.Begin(TenantB))
        {
            await RunWriterAsync(provider, new TraconRunOptions { Budget = budget });
        }

        budget.Account.ShouldBeSameAs(account);
        budget.ConsumedTokens.ShouldBe(0);
        world.WriterScopes.ShouldHaveSingleItem().Budget.ShouldNotBeNull().Account.ShouldNotBeNull().TenantId.ShouldBe(TenantB);
    }

    [Fact]
    public async Task A_depth_with_no_parent_and_no_root_is_a_root_counted_as_a_run()
    {
        var world = new World();
        await using var provider = world.Build();
        var runId = Guid.CreateVersion7();

        await RunWriterAsync(provider, new TraconRunOptions { RunId = runId, Depth = 3 });

        world.WriterScopes.ShouldHaveSingleItem().Depth.ShouldBe(0);
        await ShouldBeARootAsync(provider, runId, "default");
        (await WriterCounterAsync(provider, "default")).Runs.ShouldBe(1, "a depth alone does not take a run off the counter");
    }

    [Fact]
    public async Task Outside_any_scope_a_parent_of_another_tenant_is_dropped_and_the_run_is_counted_as_a_root()
    {
        var world = new World();
        await using var provider = world.Build();
        var foreignId = await OpenRootAsync(provider.GetRequiredService<IRunStore>(), TenantA);
        var childId = Guid.CreateVersion7();

        using (AmbientTenantScope.Begin(TenantB))
        {
            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = foreignId });
        }

        world.WriterScopes.ShouldHaveSingleItem().RootRunId.ShouldBe(childId, "the scope never carries the other tenant's id");
        await ShouldBeARootAsync(provider, childId, TenantB);
        (await WriterCounterAsync(provider, TenantB)).Runs.ShouldBe(1, "a root is a run on its own tenant's counter");
    }

    [Fact]
    public async Task Outside_any_scope_a_root_of_another_tenant_named_alone_is_dropped()
    {
        var world = new World();
        await using var provider = world.Build();
        var foreignId = await OpenRootAsync(provider.GetRequiredService<IRunStore>(), TenantA);
        var childId = Guid.CreateVersion7();

        using (AmbientTenantScope.Begin(TenantB))
        {
            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, RootRunId = foreignId, Depth = 3 });
        }

        world.WriterScopes.ShouldHaveSingleItem().RootRunId.ShouldBe(childId);
        await ShouldBeARootAsync(provider, childId, TenantB);
    }

    [Fact]
    public async Task A_parent_of_the_same_tenant_that_has_no_row_leaves_the_run_a_root()
    {
        var world = new World();
        await using var provider = world.Build();
        var childId = Guid.CreateVersion7();

        await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = Guid.CreateVersion7() });

        world.WriterScopes.ShouldHaveSingleItem().RootRunId.ShouldBe(childId);
        await ShouldBeARootAsync(provider, childId, "default");
        (await WriterCounterAsync(provider, "default")).Runs.ShouldBe(1);
    }

    [Fact]
    public async Task Inside_a_scope_of_the_same_tenant_the_scopes_root_is_taken_without_reading_the_store()
    {
        var world = new World();
        FaultyRunStore? faulty = null;
        await using var provider = world.Build(services => services.AddSingleton<IRunStore>(sp =>
            faulty = new FaultyRunStore(new InMemoryRunStore(tenantContext: sp.GetRequiredService<ITenantContext>())) { FailReads = true }));
        var parentId = Guid.CreateVersion7();
        var rootId = Guid.CreateVersion7();

        // The shape an agent's call to another agent passes: the run it is in, that run's root and one level down. Neither
        // row exists: the scope is the proof.
        using (Enter(new AgentRunScope { RunId = parentId, RootRunId = rootId, Depth = 1, AgentName = "flow", TenantId = "default" }))
        {
            await RunWriterAsync(provider, new TraconRunOptions { ParentRunId = parentId, RootRunId = rootId, Depth = 2 });
        }

        var scope = world.WriterScopes.ShouldHaveSingleItem();

        scope.RootRunId.ShouldBe(rootId);
        scope.Depth.ShouldBe(2);
        faulty.ShouldNotBeNull().ReadsRefused.ShouldBe(0);
    }

    [Fact]
    public async Task A_store_that_cannot_read_the_parent_leaves_the_run_a_root_and_says_so()
    {
        var world = new World();
        using var logs = new WarningLogProvider();
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters.Meter);
        FaultyRunStore? faulty = null;
        await using var provider = world.Build(services =>
        {
            services.AddLogging(builder => builder.AddProvider(logs));
            services.AddSingleton<System.Diagnostics.Metrics.IMeterFactory>(meters);
            services.AddSingleton<IRunStore>(sp =>
                faulty = new FaultyRunStore(new InMemoryRunStore(tenantContext: sp.GetRequiredService<ITenantContext>())) { FailReads = true });
        });
        var childId = Guid.CreateVersion7();

        var response = await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = Guid.CreateVersion7() });

        response.Text.ShouldBe("written", "the run does not stop because its parent could not be checked");
        faulty.ShouldNotBeNull().ReadsRefused.ShouldBe(1);
        faulty.FailReads = false;

        await ShouldBeARootAsync(provider, childId, "default");
        logs.Warnings.ShouldContain(static line => line.Contains("could not be checked", StringComparison.Ordinal));
        collector.Tags(TraconDiagnostics.RunRecordingFailureCounterName)
            .ShouldContain(static tags => Equals(tags[TraconDiagnostics.Tags.RecordingStage], RunRecordingStages.Lineage));
    }

    [Fact]
    public async Task A_run_canceled_while_its_parent_is_read_leaves_no_row()
    {
        var world = new World();
        FaultyRunStore? faulty = null;
        await using var provider = world.Build(services => services.AddSingleton<IRunStore>(sp =>
            faulty = new FaultyRunStore(new InMemoryRunStore(tenantContext: sp.GetRequiredService<ITenantContext>())) { HangReads = true }));
        var writer = await provider.GetRequiredService<IAgentCatalog>().ResolveAsync(Writer, cancellationToken: Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var childId = Guid.CreateVersion7();

        var run = writer!.RunAsync(
            "write",
            options: new TraconRunOptions { RunId = childId, ParentRunId = Guid.CreateVersion7() },
            cancellationToken: cancellation.Token);

        // A run that never reads the parent ends on its own; one that does waits in the read until it is canceled.
        (await Task.WhenAny(faulty.ShouldNotBeNull().ReadHanging, run)).ShouldBeSameAs(faulty.ReadHanging, "the parent is read before the run starts");
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(run);
        faulty.StartAttempts.ShouldBe(0, "a run that cannot start leaves no row");
        world.WriterScopes.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_streaming_path_drops_a_parent_of_another_tenant_inside_and_outside_a_scope()
    {
        var world = new World();
        await using var provider = world.Build();
        var foreignId = await OpenRootAsync(provider.GetRequiredService<IRunStore>(), TenantA);
        var insideId = Guid.CreateVersion7();
        var outsideId = Guid.CreateVersion7();

        using (Enter(ForeignScope(foreignId)))
        using (AmbientTenantScope.Begin(TenantB))
        {
            await StreamWriterAsync(provider, new TraconRunOptions { RunId = insideId, ParentRunId = foreignId });
        }

        using (AmbientTenantScope.Begin(TenantB))
        {
            await StreamWriterAsync(provider, new TraconRunOptions { RunId = outsideId, ParentRunId = foreignId });
        }

        // The fake model's streaming answer does not pass through the scope capture: the rows are the evidence here, and
        // the scope is built from the same checked value in the one body both paths share.
        await ShouldBeARootAsync(provider, insideId, TenantB);
        await ShouldBeARootAsync(provider, outsideId, TenantB);
    }

    [Fact]
    public async Task Two_runs_that_name_the_same_parent_of_another_tenant_at_once_are_both_roots()
    {
        var world = new World();
        await using var provider = world.Build();
        var foreignId = await OpenRootAsync(provider.GetRequiredService<IRunStore>(), TenantA);
        var firstId = Guid.CreateVersion7();
        var secondId = Guid.CreateVersion7();

        using (AmbientTenantScope.Begin(TenantB))
        {
            await Task.WhenAll(
                RunWriterAsync(provider, new TraconRunOptions { RunId = firstId, ParentRunId = foreignId }),
                RunWriterAsync(provider, new TraconRunOptions { RunId = secondId, ParentRunId = foreignId }));
        }

        world.WriterScopes.Select(static scope => (scope.RunId, scope.RootRunId))
            .ShouldBe([(firstId, firstId), (secondId, secondId)], ignoreOrder: true);
        await ShouldBeARootAsync(provider, firstId, TenantB);
        await ShouldBeARootAsync(provider, secondId, TenantB);
    }

    [Fact]
    public async Task The_runs_span_does_not_carry_a_parent_of_another_tenant()
    {
        var world = new World();
        await using var provider = world.Build();
        var foreignId = await OpenRootAsync(provider.GetRequiredService<IRunStore>(), TenantA);
        var childId = Guid.CreateVersion7();
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => string.Equals(source.Name, TraconDiagnostics.ActivitySourceName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (spans)
                {
                    spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        using (AmbientTenantScope.Begin(TenantB))
        {
            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = foreignId });
        }

        Activity span;

        lock (spans)
        {
            span = spans.Single(activity => Equals(activity.GetTagItem(TraconDiagnostics.Tags.RunId), childId));
        }

        span.GetTagItem(TraconDiagnostics.Tags.ParentRunId).ShouldBeNull();
        span.GetTagItem(TraconDiagnostics.Tags.Depth).ShouldBeNull();
    }

    [Fact]
    public async Task An_empty_parent_id_and_a_parent_id_equal_to_the_runs_own_leave_the_run_a_root()
    {
        var world = new World();
        await using var provider = world.Build();
        var emptyId = Guid.CreateVersion7();
        var selfId = Guid.CreateVersion7();

        await RunWriterAsync(provider, new TraconRunOptions { RunId = emptyId, ParentRunId = Guid.Empty, RootRunId = Guid.Empty });
        await RunWriterAsync(provider, new TraconRunOptions { RunId = selfId, ParentRunId = selfId, RootRunId = selfId });

        world.WriterScopes.Select(static scope => scope.RootRunId).ShouldBe([emptyId, selfId]);
        await ShouldBeARootAsync(provider, emptyId, "default");
        await ShouldBeARootAsync(provider, selfId, "default");
    }

    [Fact]
    public async Task An_explicit_session_id_matching_the_enclosing_foreign_scope_is_dropped()
    {
        var world = new World();
        await using var provider = world.Build();
        var foreignId = await OpenRootAsync(provider.GetRequiredService<IRunStore>(), TenantA);
        var foreignScope = ForeignScope(foreignId);
        var runId = Guid.CreateVersion7();

        using (Enter(foreignScope))
        using (AmbientTenantScope.Begin(TenantB))
        {
            await RunWriterAsync(provider, new TraconRunOptions
            {
                RunId = runId,
                ParentRunId = foreignId,
                SessionId = foreignScope.SessionId,
            });
        }

        world.WriterScopes.ShouldHaveSingleItem().SessionId.ShouldBeNull();
        using (AmbientTenantScope.Begin(TenantB))
        {
            var run = (await provider.GetRequiredService<IRunStore>().GetRunAsync(runId, Token)).ShouldNotBeNull();
            run.SessionId.ShouldBeNull();
        }
    }

    [Fact]
    public async Task A_parent_read_outside_its_scope_carries_its_real_depth_and_root()
    {
        var world = new World();
        await using var provider = world.Build();
        var store = provider.GetRequiredService<IRunStore>();
        var rootId = await OpenRootAsync(store, TenantA);
        var parentId = Guid.CreateVersion7();
        var childId = Guid.CreateVersion7();

        using (AmbientTenantScope.Begin(TenantA))
        {
            await store.StartRunAsync(
                new RunStartInfo
                {
                    RunId = parentId,
                    AgentName = Writer,
                    StartedAt = DateTimeOffset.UtcNow,
                    TenantId = TenantA,
                    ParentRunId = rootId,
                    RootRunId = rootId,
                    Depth = 2,
                },
                Token);

            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = parentId });

            var child = (await store.GetRunAsync(childId, Token)).ShouldNotBeNull();
            child.ParentRunId.ShouldBe(parentId);
            child.RootRunId.ShouldBe(rootId);
            child.Depth.ShouldBe(3);
        }

        var scope = world.WriterScopes.ShouldHaveSingleItem();
        scope.RootRunId.ShouldBe(rootId);
        scope.Depth.ShouldBe(3);
    }

    private static AgentRunScope ForeignScope(Guid runId)
        => new() { RunId = runId, RootRunId = runId, AgentName = "flow", TenantId = "default", SessionId = "tenant-a-session" };

    private static async Task ShouldBeARootAsync(IServiceProvider provider, Guid runId, string tenantId)
    {
        using (AmbientTenantScope.Begin(tenantId))
        {
            var run = (await provider.GetRequiredService<IRunStore>().GetRunAsync(runId, Token)).ShouldNotBeNull();

            run.ParentRunId.ShouldBeNull();
            run.RootRunId.ShouldBeNull();
            run.Depth.ShouldBe(0);
        }
    }

    private static async Task<QuotaUsageRecord> WriterCounterAsync(IServiceProvider provider, string tenantId)
        => (await provider.GetRequiredService<IQuotaStore>().GetUsageAsync(
                new QuotaUsageQuery { TenantId = tenantId, AgentName = Writer, Period = QuotaPeriod.Daily },
                Token))
            .ShouldHaveSingleItem();

    private static async Task StreamWriterAsync(IServiceProvider provider, TraconRunOptions options)
    {
        var writer = await provider.GetRequiredService<IAgentCatalog>().ResolveAsync(Writer, cancellationToken: Token);

        await foreach (var _ in writer!.RunStreamingAsync("write", options: options, cancellationToken: Token))
        {
            // The run ends when the stream does.
        }
    }
}
