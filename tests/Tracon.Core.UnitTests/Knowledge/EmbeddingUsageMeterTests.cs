using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Knowledge;

/// <summary>
/// The tokens a <c>search_knowledge</c> query embeds enter the run as another model's share and the tree budget with
/// one count, under the embedding's own provider and model.
/// </summary>
public sealed class EmbeddingUsageMeterTests
{
    private const string ReportedProvider = "openai";
    private const string ReportedModel = "text-embedding-3-small";

    [Fact]
    public void The_budget_and_the_side_channel_get_the_same_count()
    {
        var meter = new EmbeddingUsageMeter(Access(new MetadataEmbeddings(ReportedProvider, ReportedModel)));
        var scope = Scope(new AgentRunBudget());

        Record(meter, scope, new UsageDetails { InputTokenCount = 42, TotalTokenCount = 42 });

        var share = scope.ExtraUsage!.ToOtherModelUsages().ShouldHaveSingleItem();

        share.Provider.ShouldBe(ReportedProvider);
        share.Model.ShouldBe(ReportedModel);
        share.Usage.InputTokens.ShouldBe(42);
        share.Usage.OutputTokens.ShouldBeNull("an embedding reports no output, and none is invented");
        scope.Budget!.ConsumedTokens.ShouldBe(share.Usage.TotalTokens!.Value);
        scope.ExtraUsage.ToAgentModelUsage().ShouldBeNull("the embedding is not the agent's own model");
    }

    [Fact]
    public void An_input_only_usage_is_counted_as_its_total()
    {
        var meter = new EmbeddingUsageMeter(Access(new MetadataEmbeddings(ReportedProvider, ReportedModel)));
        var scope = Scope(new AgentRunBudget());

        Record(meter, scope, new UsageDetails { InputTokenCount = 9 });

        scope.Budget!.ConsumedTokens.ShouldBe(9, "the budget reads the total, which the provider left empty");
        scope.ExtraUsage!.ToOtherModelUsages().ShouldHaveSingleItem().Usage.TotalTokens.ShouldBe(9);
    }

    [Fact]
    public void The_reported_usage_is_not_modified()
    {
        var meter = new EmbeddingUsageMeter(Access(new MetadataEmbeddings(ReportedProvider, ReportedModel)));
        var reported = new UsageDetails { InputTokenCount = 5 };

        Record(meter, Scope(new AgentRunBudget()), reported);

        reported.InputTokenCount.ShouldBe(5);
        reported.TotalTokenCount.ShouldBeNull();
        reported.OutputTokenCount.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1L)]
    public void A_missing_or_negative_count_records_nothing(long? inputTokens)
    {
        var meter = new EmbeddingUsageMeter(Access(new MetadataEmbeddings(ReportedProvider, ReportedModel)));
        var scope = Scope(new AgentRunBudget());

        Record(meter, scope, new UsageDetails { InputTokenCount = inputTokens, TotalTokenCount = 10 });
        Record(meter, scope, usage: null);

        scope.ExtraUsage!.ToOtherModelUsages().ShouldBeEmpty();
        scope.Budget!.ConsumedTokens.ShouldBe(0);
    }

    [Fact]
    public void A_count_near_the_largest_value_does_not_wrap_the_budget()
    {
        var meter = new EmbeddingUsageMeter(Access(new MetadataEmbeddings(ReportedProvider, ReportedModel)));
        var scope = Scope(new AgentRunBudget());

        Record(meter, scope, new UsageDetails { InputTokenCount = long.MaxValue - 1 });
        Record(meter, scope, new UsageDetails { InputTokenCount = long.MaxValue - 1 });

        scope.Budget!.ConsumedTokens.ShouldBe(long.MaxValue);
    }

    [Fact]
    public void Outside_a_run_nothing_is_recorded_and_nothing_throws()
    {
        var resolver = new FakeRunPricingResolver((_, _, _) => throw new InvalidOperationException("not asked outside a run"));
        var meter = new EmbeddingUsageMeter(Access(new MetadataEmbeddings(ReportedProvider, ReportedModel)), resolver);

        TraconRunContext.SetCurrent(null);
        meter.Record(new UsageDetails { InputTokenCount = 4 });

        resolver.CallCount.ShouldBe(0);
    }

    [Fact]
    public void An_unknown_model_is_counted_unpriced()
    {
        var resolver = new FakeRunPricingResolver((provider, model, _) =>
            string.Equals(model, EmbeddingUsageMeter.UnknownName, StringComparison.Ordinal)
                ? new RunCost { Source = PricingSource.Unknown }
                : throw new InvalidOperationException($"priced at {provider}/{model}"));
        var meter = new EmbeddingUsageMeter(Access(new MetadataEmbeddings(providerName: null, defaultModelId: null)), resolver);
        var scope = Scope(new AgentRunBudget { MaxTotalCost = 1m });

        Record(meter, scope, new UsageDetails { InputTokenCount = 6 });

        var share = scope.ExtraUsage!.ToOtherModelUsages().ShouldHaveSingleItem();

        share.Provider.ShouldBe(EmbeddingUsageMeter.UnknownName);
        share.Model.ShouldBe(EmbeddingUsageMeter.UnknownName);
        share.Usage.InputTokens.ShouldBe(6);
        scope.Budget!.ConsumedTokens.ShouldBe(6, "an embedding with no identity is still counted");
        scope.Budget.ConsumedCost.ShouldBe(0m, "no price is invented for it");
    }

    [Fact]
    public void The_configured_names_win_over_the_reported_ones()
    {
        var meter = new EmbeddingUsageMeter(Access(
            new MetadataEmbeddings(ReportedProvider, "text-embedding-3-small-2025-01-01"),
            new TraconKnowledgeOptions { EmbeddingProvider = "azure-openai", EmbeddingModel = "text-embedding-3-small" }));
        var scope = Scope(new AgentRunBudget());

        Record(meter, scope, new UsageDetails { InputTokenCount = 3 });

        var share = scope.ExtraUsage!.ToOtherModelUsages().ShouldHaveSingleItem();

        share.Provider.ShouldBe("azure-openai");
        share.Model.ShouldBe("text-embedding-3-small");
    }

    [Fact]
    public void A_budget_that_measures_cost_is_charged_at_the_embedding_model()
    {
        var resolver = new FakeRunPricingResolver((provider, model, usage) =>
            string.Equals(provider, ReportedProvider, StringComparison.Ordinal) && string.Equals(model, ReportedModel, StringComparison.Ordinal)
                ? new RunCost { InputCost = usage!.InputTokens!.Value * 0.02m / 1_000_000m, Currency = "USD", Source = PricingSource.Configuration }
                : new RunCost { Source = PricingSource.Unknown });
        var meter = new EmbeddingUsageMeter(Access(new MetadataEmbeddings(ReportedProvider, ReportedModel)), resolver);
        var scope = Scope(new AgentRunBudget { MaxTotalCost = 1m });

        Record(meter, scope, new UsageDetails { InputTokenCount = 1_000_000 });

        scope.Budget!.ConsumedCost.ShouldBe(0.02m);
    }

    [Fact]
    public void A_budget_that_does_not_measure_cost_never_asks_for_a_price()
    {
        var resolver = new FakeRunPricingResolver((_, _, _) => throw new InvalidOperationException("nothing reads the price"));
        var meter = new EmbeddingUsageMeter(Access(new MetadataEmbeddings(ReportedProvider, ReportedModel)), resolver);
        var scope = Scope(new AgentRunBudget { MaxTotalTokens = 100 });

        Record(meter, scope, new UsageDetails { InputTokenCount = 2 });

        resolver.CallCount.ShouldBe(0);
        scope.Budget!.ConsumedTokens.ShouldBe(2);
    }

    // The scope is set in this method's own body and cleared before it returns; the meter only reads it.
    private static void Record(EmbeddingUsageMeter meter, AgentRunScope scope, UsageDetails? usage)
    {
        TraconRunContext.SetCurrent(scope);

        try
        {
            meter.Record(usage);
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    private static AgentRunScope Scope(AgentRunBudget budget)
        => new()
        {
            RunId = Guid.NewGuid(),
            RootRunId = Guid.NewGuid(),
            Budget = budget,
            ExtraUsage = new SideChannelUsageAccumulator(),
        };

    private static EmbeddingProviderAccess Access(IEmbeddingGenerator<string, Embedding<float>> generator, TraconKnowledgeOptions? options = null)
        => new(Options.Create(options ?? new TraconKnowledgeOptions()), generator);

    private sealed class MetadataEmbeddings(string? providerName, string? defaultModelId) : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly EmbeddingGeneratorMetadata _metadata = new(providerName, providerUri: null, defaultModelId, defaultModelDimensions: null);

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The meter never embeds.");

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata : null;

        public void Dispose()
        {
        }
    }
}
