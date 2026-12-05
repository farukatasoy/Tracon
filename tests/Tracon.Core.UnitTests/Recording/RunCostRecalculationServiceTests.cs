using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// Verifies that <see cref="RunCostRecalculationService"/> only fills in runs
/// whose price is <see cref="PricingSource.Unknown"/> (or unpriced) — a run's
/// cost is a price snapshot and, once known, must never be rewritten
/// </summary>
public sealed class RunCostRecalculationServiceTests
{
    private const string TenantId = "tenant-a";

    [Fact]
    public async Task A_priced_run_is_skipped_even_when_a_new_price_would_change_it()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext(TenantId));

        var runId = await StartAndCompleteAsync(
            store,
            provider: "openai",
            model: "gpt-x",
            cost: new RunCost { InputCost = 1m, OutputCost = 2m, Currency = "USD", Source = PricingSource.Catalog });

        // A resolver that would compute a DIFFERENT price if it were ever called.
        var resolver = new FakeRunPricingResolver((_, _, _) =>
            new RunCost { InputCost = 999m, OutputCost = 999m, Currency = "USD", Source = PricingSource.Catalog });

        var service = new RunCostRecalculationService(store, resolver);
        var result = await service.RecalculateAsync(TenantId);

        result.RunsSkipped.ShouldBe(1);
        result.RunsConsidered.ShouldBe(0);
        result.RunsUpdated.ShouldBe(0);
        resolver.CallCount.ShouldBe(0);

        var run = await store.GetRunAsync(runId);
        run!.Cost!.InputCost.ShouldBe(1m);
        run.Cost.OutputCost.ShouldBe(2m);
    }

    [Fact]
    public async Task An_unknown_priced_run_is_filled_in_using_its_own_stored_provider()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext(TenantId));

        var runId = await StartAndCompleteAsync(
            store,
            provider: "openai",
            model: "gpt-x",
            cost: new RunCost { Source = PricingSource.Unknown });

        var resolver = new FakeRunPricingResolver((provider, model, _) =>
            string.Equals(provider, "openai", StringComparison.Ordinal) && string.Equals(model, "gpt-x", StringComparison.Ordinal)
                ? new RunCost { InputCost = 5m, OutputCost = 7m, Currency = "USD", Source = PricingSource.Catalog }
                : new RunCost { Source = PricingSource.Unknown });

        var service = new RunCostRecalculationService(store, resolver);
        var result = await service.RecalculateAsync(TenantId);

        result.RunsConsidered.ShouldBe(1);
        result.RunsUpdated.ShouldBe(1);
        result.RunsStillUnknown.ShouldBe(0);
        result.RunsSkipped.ShouldBe(0);

        var run = await store.GetRunAsync(runId);
        run!.Cost!.InputCost.ShouldBe(5m);
        run.Cost.Source.ShouldBe(PricingSource.Catalog);
    }

    [Fact]
    public async Task A_row_with_no_stored_provider_resolves_by_model_name_alone()
    {
        // Legacy rows (written before runs.model_provider existed) carry a null
        // provider; recalculation must not crash and must still resolve by model.
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext(TenantId));

        var runId = await StartAndCompleteAsync(
            store,
            provider: null,
            model: "legacy-model",
            cost: new RunCost { Source = PricingSource.Unknown });

        var resolver = new FakeRunPricingResolver((provider, model, _) =>
        {
            provider.ShouldBeNull();
            return string.Equals(model, "legacy-model", StringComparison.Ordinal)
                ? new RunCost { InputCost = 3m, Currency = "USD", Source = PricingSource.Configuration }
                : new RunCost { Source = PricingSource.Unknown };
        });

        var service = new RunCostRecalculationService(store, resolver);
        var result = await service.RecalculateAsync(TenantId);

        result.RunsUpdated.ShouldBe(1);

        var run = await store.GetRunAsync(runId);
        run!.Cost!.InputCost.ShouldBe(3m);
    }

    [Fact]
    public async Task A_run_that_stays_unpriced_is_counted_as_still_unknown_not_skipped()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext(TenantId));

        await StartAndCompleteAsync(
            store,
            provider: "openai",
            model: "no-such-model",
            cost: new RunCost { Source = PricingSource.Unknown });

        var resolver = new FakeRunPricingResolver((_, _, _) => new RunCost { Source = PricingSource.Unknown });

        var service = new RunCostRecalculationService(store, resolver);
        var result = await service.RecalculateAsync(TenantId);

        result.RunsConsidered.ShouldBe(1);
        result.RunsStillUnknown.ShouldBe(1);
        result.RunsUpdated.ShouldBe(0);
        result.RunsSkipped.ShouldBe(0);
    }

    /// <summary>
    /// A run priced at more than one model carries no rate fields and
    /// its usage includes tokens that another model spent. Re-pricing that
    /// usage whole at the run's own model would bill the judge's or the
    /// summarizer's tokens at the agent's rate, so such a row stays untouched.
    /// </summary>
    [Fact]
    public async Task A_run_priced_at_several_models_is_never_repriced_at_its_own_model()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext(TenantId));

        var runId = await StartAndCompleteAsync(
            store,
            provider: "openai",
            model: "gpt-x",
            cost: RunCostCombiner.Combine(
            [
                new RunCost { InputCost = 1m, InputPricePerMillionTokens = 1_000m, Currency = "USD", Source = PricingSource.Catalog },
                new RunCost { InputCost = 2m, InputPricePerMillionTokens = 4_000m, Currency = "USD", Source = PricingSource.Catalog },
            ]));

        var resolver = new FakeRunPricingResolver((_, _, _) =>
            new RunCost { InputCost = 999m, Currency = "USD", Source = PricingSource.Catalog });

        var result = await new RunCostRecalculationService(store, resolver).RecalculateAsync(TenantId);

        result.RunsSkipped.ShouldBe(1);
        resolver.CallCount.ShouldBe(0);

        var cost = (await store.GetRunAsync(runId))!.Cost!;
        cost.InputCost.ShouldBe(3m);
        cost.InputPricePerMillionTokens.ShouldBeNull();
    }

    /// <summary>
    /// A run whose models were ALL unpriced is <see cref="PricingSource.Unknown"/>, like an unpriced
    /// one-model run. Its marker says another model spent part of its usage, so pricing the whole
    /// usage at the run's own model would bill that model's tokens at the agent's rate — and the
    /// written cost is a snapshot that is never corrected.
    /// </summary>
    [Fact]
    public async Task An_unknown_run_that_spent_on_another_model_is_skipped_not_repriced()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext(TenantId));

        var runId = await StartAndCompleteAsync(
            store,
            provider: "openai",
            model: "gpt-x",
            cost: new RunCost { Source = PricingSource.Unknown, IncludesOtherModels = true });

        var resolver = new FakeRunPricingResolver((_, _, _) =>
            new RunCost { InputCost = 999m, Currency = "USD", Source = PricingSource.Catalog });

        var result = await new RunCostRecalculationService(store, resolver).RecalculateAsync(TenantId);

        result.RunsSkipped.ShouldBe(1);
        result.RunsConsidered.ShouldBe(0);
        result.RunsUpdated.ShouldBe(0);
        resolver.CallCount.ShouldBe(0);

        var cost = (await store.GetRunAsync(runId))!.Cost!;
        cost.Source.ShouldBe(PricingSource.Unknown);
        cost.InputCost.ShouldBeNull();
        cost.IncludesOtherModels.ShouldBe(true);
    }

    /// <summary>
    /// A row with no marker was written before the marker existed: whether another model spent part
    /// of it cannot be known. It is priced as one model's usage, as before, and the written cost keeps
    /// the unknown marker — the resolver priced one model and knows nothing of the run's others.
    /// </summary>
    [Fact]
    public async Task A_row_written_before_the_marker_is_repriced_and_keeps_an_unknown_marker()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext(TenantId));

        var runId = await StartAndCompleteAsync(
            store,
            provider: "openai",
            model: "gpt-x",
            cost: new RunCost { Source = PricingSource.Unknown });

        // A resolver that claims a marker it cannot know: the service writes the row's own instead.
        var resolver = new FakeRunPricingResolver((_, _, _) =>
            new RunCost { InputCost = 4m, Currency = "USD", Source = PricingSource.Catalog, IncludesOtherModels = false });

        var result = await new RunCostRecalculationService(store, resolver).RecalculateAsync(TenantId);

        result.RunsUpdated.ShouldBe(1);

        var cost = (await store.GetRunAsync(runId))!.Cost!;
        cost.InputCost.ShouldBe(4m);
        cost.IncludesOtherModels.ShouldBeNull();
    }

    /// <summary>A one-model row that the run marked as such keeps its marker when it is priced.</summary>
    [Fact]
    public async Task A_one_model_row_keeps_its_false_marker_when_it_is_repriced()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext(TenantId));

        var runId = await StartAndCompleteAsync(
            store,
            provider: "openai",
            model: "gpt-x",
            cost: new RunCost { Source = PricingSource.Unknown, IncludesOtherModels = false });

        var resolver = new FakeRunPricingResolver((_, _, _) =>
            new RunCost { InputCost = 4m, Currency = "USD", Source = PricingSource.Catalog });

        var result = await new RunCostRecalculationService(store, resolver).RecalculateAsync(TenantId);

        result.RunsUpdated.ShouldBe(1);

        var cost = (await store.GetRunAsync(runId))!.Cost!;
        cost.InputCost.ShouldBe(4m);
        cost.IncludesOtherModels.ShouldBe(false);
    }

    private static async Task<Guid> StartAndCompleteAsync(
        InMemoryRunStore store,
        string? provider,
        string model,
        RunCost cost)
    {
        var runId = TraconId.NewId();

        await store.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "test-agent",
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = TenantId,
            ModelId = model,
            ModelProvider = provider,
        });

        await store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 1_000, OutputTokens = 1_000, TotalTokens = 2_000 },
            Cost = cost,
        });

        return runId;
    }
}
