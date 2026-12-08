using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Tracon.Tests.Common;

/// <summary>
/// A parent or a root of another tenant never reaches a run's row, written once for every SQL provider: the run becomes a
/// root of its own tree inside a scope of another tenant and outside any scope, and a parent of its own tenant is still
/// kept outside the scope.
/// </summary>
/// <remarks>
/// <para>
/// The run goes through the real recorder resolved from the container, against the provider's own run store and quota
/// store. The store reads a run filtered by the ambient tenant; the recorder compares the row's tenant once more, so the
/// provider's filter is what is proven here, together with the columns the recorder writes.
/// </para>
/// <para>
/// 🚨 The "outside any scope" cases open no scope at all: a scope that is open flows into every task started under it.
/// </para>
/// </remarks>
public abstract class ForeignParentLineageScenario
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";
    private const string Writer = "writer";
    private const string Provider = "lineage-provider";
    private const string Model = "lineage-model";

    /// <summary>Empties the schema the next case writes to.</summary>
    /// <returns>A task that completes when the schema is empty.</returns>
    protected abstract ValueTask ResetAsync();

    /// <summary>Points the stores of <paramref name="tracon"/> at the provider's schema.</summary>
    /// <param name="tracon">The builder of the container the case runs in.</param>
    protected abstract void UseStore(ITraconBuilder tracon);

    /// <summary>Inside a scope of another tenant, the run's row names none of that tenant's runs.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task Inside_a_scope_of_another_tenant_the_run_is_a_root()
    {
        await using var provider = await BuildAsync();
        var parentId = Guid.CreateVersion7();
        var childId = Guid.CreateVersion7();
        var previous = TraconRunContext.Current;

        TraconRunContext.SetCurrent(new AgentRunScope { RunId = parentId, RootRunId = parentId, AgentName = "flow", TenantId = TenantA });

        try
        {
            using (AmbientTenantScope.Begin(TenantB))
            {
                await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = parentId, RootRunId = parentId, Depth = 1 });
            }
        }
        finally
        {
            TraconRunContext.SetCurrent(previous);
        }

        await ShouldBeARootAsync(provider, childId, TenantB);
    }

    /// <summary>Outside any scope, a parent of another tenant is dropped and the run counts as a run of its own tenant.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task Outside_any_scope_a_parent_of_another_tenant_is_dropped()
    {
        await using var provider = await BuildAsync();
        var foreignId = await OpenRunAsync(provider, TenantA);
        var childId = Guid.CreateVersion7();

        using (AmbientTenantScope.Begin(TenantB))
        {
            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = foreignId });
        }

        await ShouldBeARootAsync(provider, childId, TenantB);
        (await WriterCounterAsync(provider, TenantB)).Runs.ShouldBe(1, "a root is a run on its own tenant's counter");
    }

    /// <summary>Outside any scope, a root of another tenant named alone is dropped.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task Outside_any_scope_a_root_of_another_tenant_is_dropped()
    {
        await using var provider = await BuildAsync();
        var foreignId = await OpenRunAsync(provider, TenantA);
        var childId = Guid.CreateVersion7();

        using (AmbientTenantScope.Begin(TenantB))
        {
            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, RootRunId = foreignId });
        }

        await ShouldBeARootAsync(provider, childId, TenantB);
    }

    /// <summary>Outside any scope, a parent of the run's own tenant is kept, one level down, and adds no run.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task Outside_any_scope_a_parent_of_the_same_tenant_is_kept()
    {
        await using var provider = await BuildAsync();
        var parentId = await OpenRunAsync(provider, TenantB);
        var childId = Guid.CreateVersion7();

        using (AmbientTenantScope.Begin(TenantB))
        {
            await RunWriterAsync(provider, new TraconRunOptions { RunId = childId, ParentRunId = parentId });

            var child = (await provider.GetRequiredService<IRunStore>().GetRunAsync(childId)).ShouldNotBeNull();

            child.ParentRunId.ShouldBe(parentId);
            child.RootRunId.ShouldBe(parentId);
            child.Depth.ShouldBe(1);
        }

        (await WriterCounterAsync(provider, TenantB)).Runs.ShouldBe(0, "a child is not a run of its own on the counter");
    }

    private async Task<ServiceProvider> BuildAsync()
    {
        await ResetAsync();

        var services = new ServiceCollection();
        var tracon = services.AddTracon();

        UseStore(tracon);
        tracon
            .AddModelProvider(new ScriptedModelProvider())
            .AddAgent(new AgentDefinition
            {
                Name = Writer,
                Instructions = "Write.",
                Model = new ModelBinding { Provider = Provider, Model = Model },
                Origin = AgentDefinitionOrigin.Code,
            });

        return services.BuildServiceProvider();
    }

    private static async Task<Guid> OpenRunAsync(IServiceProvider provider, string tenantId)
    {
        var runId = Guid.CreateVersion7();

        using (AmbientTenantScope.Begin(tenantId))
        {
            await provider.GetRequiredService<IRunStore>().StartRunAsync(
                new RunStartInfo { RunId = runId, AgentName = "flow", StartedAt = DateTimeOffset.UtcNow, TenantId = tenantId });
        }

        return runId;
    }

    private static async Task RunWriterAsync(IServiceProvider provider, TraconRunOptions options)
    {
        var writer = await provider.GetRequiredService<IAgentCatalog>().ResolveAsync(Writer);

        (await writer!.RunAsync("write", options: options)).Text.ShouldBe("written");
    }

    private static async Task ShouldBeARootAsync(IServiceProvider provider, Guid runId, string tenantId)
    {
        using (AmbientTenantScope.Begin(tenantId))
        {
            var run = (await provider.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();

            run.ParentRunId.ShouldBeNull("another tenant's run id is not kept on this tenant's row");
            run.RootRunId.ShouldBeNull();
            run.Depth.ShouldBe(0);
        }
    }

    private static async Task<QuotaUsageRecord> WriterCounterAsync(IServiceProvider provider, string tenantId)
        => (await provider.GetRequiredService<IQuotaStore>().GetUsageAsync(
                new QuotaUsageQuery { TenantId = tenantId, AgentName = Writer, Period = QuotaPeriod.Daily }))
            .ShouldHaveSingleItem();

    /// <summary>One model that answers every call with the same text and usage.</summary>
    private sealed class ScriptedModelProvider : IModelProvider
    {
        public string Name => Provider;

        public IReadOnlyList<ModelDescriptor> Models { get; } =
            [new ModelDescriptor { Name = Model, InputCostPerMillionTokens = 1_000m, OutputCostPerMillionTokens = 2_000m }];

        public IChatClient CreateChatClient(ModelBinding binding) => new ScriptedChatClient();
    }

    private sealed class ScriptedChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "written"))
            {
                Usage = new UsageDetails { InputTokenCount = 20, OutputTokenCount = 10, TotalTokenCount = 30 },
            });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The scenario runs the buffered path only.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // Nothing to release.
        }
    }
}
