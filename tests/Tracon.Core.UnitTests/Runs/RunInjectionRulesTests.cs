namespace Tracon.Core.UnitTests.Runs;

/// <summary>
/// Unit tests for <see cref="RunInjectionService"/> input validation and rejection rules.
/// </summary>
public sealed class RunInjectionRulesTests
{
    [Fact]
    public async Task Rejects_empty_run_id_and_invalid_text()
    {
        var service = CreateService(out _, out _, out _);

        await Should.ThrowAsync<ArgumentException>(async () => await service.InjectAsync(Guid.Empty, "hi"));
        await Should.ThrowAsync<ArgumentException>(async () => await service.InjectAsync(Guid.NewGuid(), ""));
        await Should.ThrowAsync<ArgumentException>(async () => await service.InjectAsync(Guid.NewGuid(), "   "));
        await Should.ThrowAsync<ArgumentException>(async () => await service.InjectAsync(Guid.NewGuid(), new string('a', RunInjection.MaxTextLength + 1)));
    }

    [Fact]
    public async Task Returns_not_found_for_missing_or_other_tenant_run()
    {
        var service = CreateService(out var runs, out var definitions, out var tenant);
        tenant.TenantId = "tenant-a";

        var runId = Guid.NewGuid();
        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "agent",
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = "tenant-b",
        });
        await definitions.SaveAsync(new AgentDefinition
        {
            Name = "agent",
            Model = new ModelBinding { Provider = "echo", Model = "m" },
            AllowMessageInjection = true,
        });

        var result = await service.InjectAsync(runId, "hello");
        result.Outcome.ShouldBe(RunInjectionOutcome.NotFound);
    }

    [Fact]
    public async Task Accepts_up_to_max_pending_then_returns_queue_full()
    {
        var service = CreateService(out var runs, out var definitions, out var tenant);
        tenant.TenantId = "default";
        var runId = Guid.NewGuid();

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "agent",
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = "default",
        });
        await definitions.SaveAsync(new AgentDefinition
        {
            Name = "agent",
            Model = new ModelBinding { Provider = "echo", Model = "m" },
            AllowMessageInjection = true,
        });

        for (var i = 0; i < RunInjection.MaxPendingPerRun; i++)
        {
            var res = await service.InjectAsync(runId, $"msg-{i}");
            res.Outcome.ShouldBe(RunInjectionOutcome.Accepted);
        }

        (await service.InjectAsync(runId, "one-too-many")).Outcome.ShouldBe(RunInjectionOutcome.QueueFull);
    }

    private static RunInjectionService CreateService(
        out InMemoryRunStore runs,
        out InMemoryAgentDefinitionStore definitions,
        out MutableTenantContext tenant)
    {
        tenant = new MutableTenantContext();
        var scores = new InMemoryRunScoreStore(tenant);
        runs = new InMemoryRunStore(scores, tenant);
        definitions = new InMemoryAgentDefinitionStore(tenant);
        var source = new StoreBackedSource(definitions);
        var lookup = new AgentDefinitionLookup([source]);
        var injections = new InMemoryRunInjectionStore();

        return new RunInjectionService(runs, lookup, injections, tenant);
    }

    private sealed class StoreBackedSource(IAgentDefinitionStore store) : IAgentSource, IDefinitionBackedSource
    {
        public string Name => "test-store";
        public int Priority => 0;
        public AgentDefinitionOrigin Origin => AgentDefinitionOrigin.Database;

        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AgentDescriptor>>([]);

        public ValueTask<Microsoft.Agents.AI.AIAgent?> ResolveAsync(string agentName, string? culture = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<Microsoft.Agents.AI.AIAgent?>(null);

        public async ValueTask<HeldDefinition?> FindDefinitionAsync(string agentName, int? version, CancellationToken cancellationToken)
        {
            var def = version is { } v
                ? await store.GetVersionAsync(agentName, v, cancellationToken).ConfigureAwait(false)
                : await store.GetAsync(agentName, cancellationToken).ConfigureAwait(false);

            return def is null ? null : new HeldDefinition(def);
        }
    }

    private sealed class MutableTenantContext : ITenantContext
    {
        public string TenantId { get; set; } = "default";
    }
}
