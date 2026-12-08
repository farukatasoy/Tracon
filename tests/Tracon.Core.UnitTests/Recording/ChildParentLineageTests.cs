using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// An agent run that code starts with <see cref="TraconRunOptions.ParentRunId"/> takes its place in the parent's tree: its
/// root, its depth, the shared budget and the parent's session come from the parent's run scope, and outside that scope it
/// is still recorded below the parent.
/// </summary>
/// <remarks>
/// <para>
/// Before, only a step's scope was joined. A run started with the run it was in as its parent (a tool of an agent run, a
/// custom workflow executor) was recorded as a root of depth 0 with no root id: it was missing from the parent's tree
/// totals, it counted a second run on the quota counter, and cancelling the root did not reach it.
/// </para>
/// <para>
/// The cases read the store and the quota counter after the run, and the scope the child's model call ran in (captured by
/// the chat client, which runs inside that scope), because a value assigned in a helper that returned would not reach it.
/// 🚨 The tenant cases put a parent scope of another tenant in front of the child: joining it would move one tenant's spend
/// into the other's budget and session.
/// </para>
/// </remarks>
public sealed partial class ChildParentLineageTests
{
    private const string Outer = "outer";
    private const string Writer = "writer";
    private const string AskWriter = "ask_writer";

    [Fact]
    public async Task An_agent_run_a_tool_starts_with_its_run_as_the_parent_joins_the_tree_the_budget_and_the_root_counter()
    {
        var world = new World();
        await using var provider = world.Build();
        var outerId = Guid.CreateVersion7();

        var outerAgent = await provider.GetRequiredService<IAgentCatalog>().ResolveAsync(Outer, cancellationToken: Token);

        await outerAgent!.RunAsync("delegate", options: new TraconRunOptions { RunId = outerId }, cancellationToken: Token);

        var store = provider.GetRequiredService<IRunStore>();
        var childId = world.ChildRunIds.ShouldHaveSingleItem();
        var child = (await store.GetRunAsync(childId, Token)).ShouldNotBeNull();

        child.ParentRunId.ShouldBe(outerId);
        child.RootRunId.ShouldBe(outerId);
        child.Depth.ShouldBe(1);

        var writerScope = world.WriterScopes.ShouldHaveSingleItem();
        var outerScope = world.OuterScopes.First();

        writerScope.Budget.ShouldBeSameAs(outerScope.Budget, "one ceiling for the whole tree");
        writerScope.RootRunId.ShouldBe(outerId);

        var outer = (await store.GetRunAsync(outerId, Token)).ShouldNotBeNull();

        outer.TreeUsage.ShouldNotBeNull().TotalTokens.ShouldBe(outer.Usage!.TotalTokens + child.Usage!.TotalTokens);
        outer.TreeCost.ShouldNotBeNull().Total().ShouldBe(outer.Cost!.Total() + child.Cost!.Total());
        child.Cost.Total().ShouldNotBeNull().ShouldBeGreaterThan(0m);

        var counters = await provider.GetRequiredService<IQuotaStore>().GetUsageAsync(
            new QuotaUsageQuery { TenantId = "default", Period = QuotaPeriod.Daily },
            Token);

        var root = counters.Single(static counter => string.Equals(counter.AgentName, Outer, StringComparison.Ordinal));

        root.Runs.ShouldBe(1, "the child is not a second run");
        root.Tokens.ShouldBe(outer.TreeUsage.TotalTokens!.Value, "the child's tokens are on the root's counter");
        counters.ShouldNotContain(static counter => string.Equals(counter.AgentName, Writer, StringComparison.Ordinal), "the child writes to the root's counter");
    }

    [Fact]
    public async Task A_parent_named_outside_its_scope_still_places_the_run_below_it_with_a_budget_and_a_counter_of_its_own()
    {
        var world = new World();
        await using var provider = world.Build();
        var store = provider.GetRequiredService<IRunStore>();
        var parentId = await OpenRootAsync(store);
        var childId = Guid.CreateVersion7();

        await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = parentId });

        var child = (await store.GetRunAsync(childId, Token)).ShouldNotBeNull();

        child.ParentRunId.ShouldBe(parentId);
        child.RootRunId.ShouldBe(parentId, "the root is not erased to null");
        child.Depth.ShouldBe(1);

        var parent = (await store.GetRunAsync(parentId, Token)).ShouldNotBeNull();

        parent.TreeUsage.ShouldNotBeNull().TotalTokens.ShouldBe(child.Usage!.TotalTokens);

        var scope = world.WriterScopes.ShouldHaveSingleItem();

        scope.Budget.ShouldNotBeNull("the run keeps a ceiling although it cannot reach the parent's");

        var counter = (await provider.GetRequiredService<IQuotaStore>().GetUsageAsync(
                new QuotaUsageQuery { TenantId = "default", AgentName = Writer, Period = QuotaPeriod.Daily },
                Token))
            .ShouldHaveSingleItem();

        counter.Runs.ShouldBe(0, "a child is not a run of its own on the counter");
        counter.Tokens.ShouldBe(child.Usage.TotalTokens!.Value, "what it spent is not lost");
    }

    [Fact]
    public async Task A_root_named_with_its_parent_outside_the_scope_is_written_and_not_erased()
    {
        var world = new World();
        await using var provider = world.Build();
        var store = provider.GetRequiredService<IRunStore>();
        var rootId = await OpenRootAsync(store);
        var parentId = Guid.CreateVersion7();
        var childId = Guid.CreateVersion7();

        await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = parentId, RootRunId = rootId });

        var child = (await store.GetRunAsync(childId, Token)).ShouldNotBeNull();

        child.ParentRunId.ShouldBeNull("no run of this tenant has the parent's id, so it is not written");
        child.RootRunId.ShouldBe(rootId);
        child.Depth.ShouldBe(1);

        (await store.QueryRunsAsync(new RunQuery { RootRunId = rootId, OnlyRootRuns = false }, Token))
            .ShouldContain(static run => run.Depth == 1);
    }

    [Fact]
    public async Task A_root_named_alone_places_the_run_below_it()
    {
        var world = new World();
        await using var provider = world.Build();
        var store = provider.GetRequiredService<IRunStore>();
        var rootId = await OpenRootAsync(store);
        var childId = Guid.CreateVersion7();

        await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, RootRunId = rootId });

        var child = (await store.GetRunAsync(childId, Token)).ShouldNotBeNull();

        child.RootRunId.ShouldBe(rootId);
        child.ParentRunId.ShouldBeNull();
        child.Depth.ShouldBe(1);
    }

    [Fact]
    public async Task Inside_its_parents_scope_the_run_takes_the_session_and_the_culture_and_its_own_options_win()
    {
        var world = new World();
        await using var provider = world.Build();
        var parentId = Guid.CreateVersion7();
        var budget = new AgentRunBudget();
        var workflowSession = new WorkflowSessionAnchor();
        const string culture = "tr-TR";

        using (Enter(new AgentRunScope
        {
            RunId = parentId,
            RootRunId = parentId,
            Depth = 0,
            AgentName = "flow",
            TenantId = "default",
            SessionId = "flow-session",
            WorkflowSession = workflowSession,
            Budget = budget,
            Culture = culture,
        }))
        {
            await RunWriterAsync(provider, new TraconRunOptions { ParentRunId = parentId });
            await RunWriterAsync(provider, new TraconRunOptions { ParentRunId = parentId, SessionId = "own-session" });
        }

        var inherited = world.WriterScopes[0];

        inherited.RootRunId.ShouldBe(parentId);
        inherited.Depth.ShouldBe(1);
        inherited.Budget.ShouldBeSameAs(budget);
        inherited.SessionId.ShouldBe("flow-session");
        inherited.WorkflowSession.ShouldBeSameAs(workflowSession, "the child keeps under the workflow's session, so it learns of its anchor from the same instance");
        inherited.Culture.ShouldBe(culture);

        var own = world.WriterScopes[1];

        own.SessionId.ShouldBe("own-session");
        own.IsWorkflowSession.ShouldBeFalse("the parent's word is about the parent's session, not this one");
        budget.ConsumedTokens.ShouldBe(World.WriterTokens * 2, "both children spent against the parent's ceiling");
    }

    [Fact]
    public async Task A_parent_scope_of_another_tenant_is_not_joined_and_gives_nothing_of_its_own()
    {
        var world = new World();
        await using var provider = world.Build();
        var parentId = Guid.CreateVersion7();
        var childId = Guid.CreateVersion7();
        var budget = new AgentRunBudget();

        using (Enter(new AgentRunScope
        {
            RunId = parentId,
            RootRunId = parentId,
            AgentName = "flow",
            TenantId = "default",
            SessionId = "tenant-a-session",
            Budget = budget,
        }))
        using (AmbientTenantScope.Begin("tenant-b"))
        {
            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = parentId });
        }

        var scope = world.WriterScopes.ShouldHaveSingleItem();

        scope.Budget.ShouldNotBeSameAs(budget);
        scope.SessionId.ShouldBeNull();
        scope.Depth.ShouldBe(0, "a run of another tenant starts a tree of its own");
        budget.ConsumedTokens.ShouldBe(0);

        using (AmbientTenantScope.Begin("tenant-b"))
        {
            var child = (await provider.GetRequiredService<IRunStore>().GetRunAsync(childId, Token)).ShouldNotBeNull();

            child.ParentRunId.ShouldBeNull("the other tenant's run id is not kept on this tenant's row");
            child.RootRunId.ShouldBeNull();
            child.Depth.ShouldBe(0);
        }
    }

    [Fact]
    public async Task A_run_started_in_a_scope_without_a_parent_is_still_a_root()
    {
        var world = new World();
        await using var provider = world.Build();
        var parentId = Guid.CreateVersion7();
        var childId = Guid.CreateVersion7();
        var budget = new AgentRunBudget();

        using (Enter(new AgentRunScope { RunId = parentId, RootRunId = parentId, AgentName = "flow", TenantId = "default", Budget = budget }))
        {
            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId });
        }

        var child = (await provider.GetRequiredService<IRunStore>().GetRunAsync(childId, Token)).ShouldNotBeNull();

        child.Depth.ShouldBe(0);
        child.RootRunId.ShouldBeNull();
        world.WriterScopes.ShouldHaveSingleItem().Budget.ShouldNotBeSameAs(budget);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task No_parent_no_root_and_a_depth_of_zero_or_less_is_a_root(int depth)
    {
        var world = new World();
        await using var provider = world.Build();
        var runId = Guid.CreateVersion7();

        await RunWriterAsync(provider, new TraconRunOptions { RunId = runId, Depth = depth });

        var run = (await provider.GetRequiredService<IRunStore>().GetRunAsync(runId, Token)).ShouldNotBeNull();

        run.Depth.ShouldBe(0);
        run.RootRunId.ShouldBeNull();
    }

    [Fact]
    public async Task A_negative_depth_under_a_parent_is_read_as_not_set()
    {
        var world = new World();
        await using var provider = world.Build();
        var parentId = Guid.CreateVersion7();

        using (Enter(new AgentRunScope { RunId = parentId, RootRunId = parentId, Depth = 2, AgentName = "flow", TenantId = "default" }))
        {
            await RunWriterAsync(provider, new TraconRunOptions { ParentRunId = parentId, Depth = -1 });
        }

        world.WriterScopes.ShouldHaveSingleItem().Depth.ShouldBe(3);
    }

    [Fact]
    public async Task A_store_that_cannot_write_does_not_stop_a_child_from_joining_its_parent_in_memory()
    {
        var world = new World();
        FaultyRunStore? faulty = null;
        await using var provider = world.Build(services => services.AddSingleton<IRunStore>(sp =>
            faulty = new FaultyRunStore(new InMemoryRunStore(tenantContext: sp.GetRequiredService<ITenantContext>()))
            {
                FailCompletes = true,
                FailReads = true,
            }));
        var parentId = Guid.CreateVersion7();
        var budget = new AgentRunBudget();
        AgentResponse? response;

        using (Enter(new AgentRunScope { RunId = parentId, RootRunId = parentId, AgentName = "flow", TenantId = "default", Budget = budget }))
        {
            response = await RunWriterAsync(provider, new TraconRunOptions { ParentRunId = parentId });
        }

        response.Text.ShouldBe("written");

        var scope = world.WriterScopes.ShouldHaveSingleItem();

        scope.Budget.ShouldBeSameAs(budget);
        scope.RootRunId.ShouldBe(parentId);
        budget.ConsumedTokens.ShouldBe(World.WriterTokens);
        faulty.ShouldNotBeNull().ReadsRefused.ShouldBe(0, "the scope vouches for its own run: the store is not asked");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<Guid> OpenRootAsync(IRunStore store, string tenantId = "default")
    {
        var rootId = Guid.CreateVersion7();

        await store.StartRunAsync(
            new RunStartInfo { RunId = rootId, AgentName = "flow", StartedAt = DateTimeOffset.UtcNow, TenantId = tenantId },
            Token);

        return rootId;
    }

    private static async Task<AgentResponse> RunWriterAsync(IServiceProvider provider, TraconRunOptions options)
    {
        var writer = await provider.GetRequiredService<IAgentCatalog>().ResolveAsync(Writer, cancellationToken: Token);

        return await writer!.RunAsync("write", options: options, cancellationToken: Token);
    }

    private static Restore Enter(AgentRunScope scope)
    {
        var previous = TraconRunContext.Current;

        TraconRunContext.SetCurrent(scope);

        return new Restore(previous);
    }

    private sealed class Restore(AgentRunScope? previous) : IDisposable
    {
        public void Dispose() => TraconRunContext.SetCurrent(previous);
    }

    /// <summary>
    /// Two agents on one fake model: <c>outer</c> calls its tool once, the tool runs <c>writer</c> with the run it is in as
    /// the parent. The model records the scope each call ran in.
    /// </summary>
    private sealed class World
    {
        private readonly Lock _gate = new();

        public List<AgentRunScope> WriterScopes { get; } = [];

        public List<AgentRunScope> OuterScopes { get; } = [];

        public List<Guid> ChildRunIds { get; } = [];

        public const long WriterTokens = 30;

        public ServiceProvider Build(Action<IServiceCollection>? configure = null)
        {
            var services = new ServiceCollection();

            services.AddTracon()
                .AddModelProvider(new FakeModelProvider(
                    new FakeChatClient(Respond),
                    models:
                    [
                        new ModelDescriptor
                        {
                            Name = "fake-model",
                            ContextWindowTokens = 8_192,
                            MaxOutputTokens = 1_024,
                            InputCostPerMillionTokens = 1_000m,
                            OutputCostPerMillionTokens = 2_000m,
                        },
                    ]))
                .AddTool(provider => AIFunctionFactory.Create(
                    async (CancellationToken token) =>
                    {
                        var childId = Guid.CreateVersion7();

                        lock (_gate)
                        {
                            ChildRunIds.Add(childId);
                        }

                        var writer = await provider.GetRequiredService<IAgentCatalog>()
                            .ResolveAsync(Writer, cancellationToken: token).ConfigureAwait(false);

                        var answer = await writer!.RunAsync(
                            "write",
                            options: new TraconRunOptions { RunId = childId, ParentRunId = TraconRunContext.CurrentRunId },
                            cancellationToken: token).ConfigureAwait(false);

                        return answer.Text;
                    },
                    AskWriter))
                .AddAgent(new AgentDefinition
                {
                    Name = Outer,
                    Instructions = "Delegate.",
                    Model = new ModelBinding { Provider = "fake", Model = "fake-model" },
                    ToolNames = [AskWriter],
                })
                .AddAgent(new AgentDefinition
                {
                    Name = Writer,
                    Instructions = "Write.",
                    Model = new ModelBinding { Provider = "fake", Model = "fake-model" },
                });

            configure?.Invoke(services);

            return services.BuildServiceProvider();
        }

        private ChatResponse Respond(IEnumerable<ChatMessage> messages)
        {
            var list = messages.ToList();
            var scope = TraconRunContext.Current.ShouldNotBeNull("the model call runs inside the run's scope");
            var usage = new UsageDetails { InputTokenCount = 20, OutputTokenCount = 10, TotalTokenCount = 30 };

            lock (_gate)
            {
                (string.Equals(scope.AgentName, Writer, StringComparison.Ordinal) ? WriterScopes : OuterScopes).Add(scope);
            }

            if (string.Equals(scope.AgentName, Writer, StringComparison.Ordinal))
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "written")) { Usage = usage };
            }

            if (list.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Any())
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "delegated")) { Usage = usage };
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", AskWriter)])) { Usage = usage };
        }
    }
}
