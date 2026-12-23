using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Configuration;

namespace Tracon.Core.UnitTests.Models;

/// <summary>
/// A catalog model with no price is recorded honestly and silently; the silence
/// is what this warning removes.
/// </summary>
/// <remarks>
/// 🚨 What this closes: a sample installation defined thirteen models and not
/// one of them carried a price, so every single run was written with empty cost
/// columns and <see cref="PricingSource.Unknown"/>. The mechanism was right —
/// zero would have claimed the models were free — but the only way to find out
/// why the cost report was empty was to read the <c>pricing_source</c> value on
/// a row.
/// </remarks>
public sealed class UnpricedModelWarningTests
{
    private static ModelDescriptor Model(string name, decimal? input = null, decimal? output = null)
        => new()
        {
            Name = name,
            InputCostPerMillionTokens = input,
            OutputCostPerMillionTokens = output,
        };

    private static async Task<IReadOnlyList<string>> WarningsAsync(
        IEnumerable<IModelProvider> providers,
        TraconPricingOptions? pricing = null,
        IEnumerable<IConfiguredMediaModelSource>? mediaSources = null,
        EmbeddingProviderAccess? embeddingAccess = null,
        bool vectorSearch = true)
    {
        var logger = new CollectingLogger();

        var service = new UnpricedModelWarningService(
            providers,
            Options.Create(new TraconOptions { Pricing = pricing ?? new TraconPricingOptions() }),
            logger,
            new ConfiguredModelPricing(
                mediaSources ?? [],
                embeddingAccess,
                new VectorSearchStoreSlot(vectorSearch ? new NoVectorStore() : null)));

        await service.StartAsync(CancellationToken.None);

        return logger.Warnings;
    }

    [Fact]
    public async Task An_unpriced_catalog_names_every_model_it_cannot_price()
    {
        var provider = new CatalogProvider("openai", Model("gpt-5.4-mini"), Model("gpt-5.6-luna"));

        var warnings = await WarningsAsync([provider]);

        var warning = warnings.ShouldHaveSingleItem();

        warning.ShouldContain("openai/gpt-5.4-mini");
        warning.ShouldContain("openai/gpt-5.6-luna");

        // The operator needs the FIX in the message, not only the symptom, and the path must be one the binder reads.
        warning.ShouldContain("Tracon:Pricing:<provider>:<model>:Input");
        warning.ShouldNotContain("Tracon:Pricing:Providers");
    }

    [Fact]
    public async Task The_path_the_warning_names_is_the_path_the_binder_reads()
    {
        // 🚨 The warning once named a path no binder read, and a host that followed it was stopped at startup by the
        // validator. Substitute a provider and a model into the path the warning prints and give the result to the real binder:
        // the model must then be priced, and the same warning must fall silent.
        var provider = new CatalogProvider("openai", Model("gpt-5.4-mini"));

        var warning = (await WarningsAsync([provider])).ShouldHaveSingleItem();

        const string Template = "Tracon:Pricing:<provider>:<model>:Input";

        warning.ShouldContain(Template);

        var path = Template
            .Replace("<provider>", "openai", StringComparison.Ordinal)
            .Replace("<model>", "gpt-5.4-mini", StringComparison.Ordinal);

        var options = SectionBinding.Bind<TraconOptions>(new Dictionary<string, string?>(StringComparer.Ordinal) { [path] = "0.25" });

        (await WarningsAsync([provider], options.Pricing)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_fully_priced_catalog_says_nothing()
    {
        var provider = new CatalogProvider("openai", Model("gpt-5.4-mini", input: 0.25m, output: 2m));

        (await WarningsAsync([provider])).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_price_from_configuration_counts_as_priced()
    {
        // The resolver falls through to Tracon:Pricing when the catalog entry
        // carries no rate; the warning must fall through the same way or it
        // would cry wolf at a correctly configured installation.
        var provider = new CatalogProvider("openai", Model("gpt-5.4-mini"));

        var pricing = new TraconPricingOptions();
        pricing.Providers["openai"] = new Dictionary<string, ModelPriceOverride>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpt-5.4-mini"] = new() { InputCostPerMillionTokens = 0.25m },
        };

        (await WarningsAsync([provider], pricing)).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_input_only_price_counts_as_priced()
    {
        // Same "either rate is enough" rule RunPricingResolver applies. A model
        // priced on input alone resolves to PricingSource.Catalog, not Unknown.
        var provider = new CatalogProvider("openai", Model("gpt-5.4-mini", input: 0.25m));

        (await WarningsAsync([provider])).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_empty_catalog_says_nothing()
    {
        // There is nothing to be wrong about, and an installation that defines
        // no catalog at all is a supported configuration.
        var provider = new CatalogProvider("openai");

        (await WarningsAsync([provider])).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_same_provider_registered_twice_is_named_once()
    {
        // UseOpenAI() registers two instances, one for ChatCompletions and one
        // for Responses, and they share a catalog.
        var first = new CatalogProvider("openai", Model("gpt-5.4-mini"));
        var second = new CatalogProvider("openai", Model("gpt-5.4-mini"));

        var warning = (await WarningsAsync([first, second])).ShouldHaveSingleItem();

        warning.ShouldContain("1 catalog model(s)");
    }

    [Fact]
    public async Task A_configured_media_model_with_no_price_is_named_in_its_own_warning()
    {
        // The catalog line cannot name these: a speech or image model is never in a provider's catalog.
        var warnings = await WarningsAsync(
            [],
            mediaSources:
            [
                new FixedSource(
                    new ConfiguredMediaModel(MediaPriceKind.SpeechSynthesis, "elevenlabs", "eleven_v4_turbo"),
                    new ConfiguredMediaModel(MediaPriceKind.Transcription, "elevenlabs", "scribe_v2"),
                    new ConfiguredMediaModel(MediaPriceKind.Image, "openai", "gpt-image-1")),
            ]);

        var warning = warnings.ShouldHaveSingleItem();

        warning.ShouldContain("3 configured");
        warning.ShouldContain("elevenlabs/eleven_v4_turbo (speech synthesis)");
        warning.ShouldContain("elevenlabs/scribe_v2 (transcription)");
        warning.ShouldContain("openai/gpt-image-1 (image generation)");
        warning.ShouldContain("Tracon:Pricing:Voice:<provider>:<model>:PerMillionCharacters");
        warning.ShouldContain("Tracon:Pricing:Images:<provider>:<model>:PerImage");
    }

    [Fact]
    public async Task A_priced_media_model_is_not_named_and_an_unpriced_one_beside_it_is()
    {
        var pricing = new TraconPricingOptions();
        pricing.Voice["elevenlabs"] = new Dictionary<string, VoicePriceOverride>(StringComparer.OrdinalIgnoreCase)
        {
            ["eleven_v4_turbo"] = new() { PerMillionCharacters = 30m },
        };

        var warnings = await WarningsAsync(
            [],
            pricing,
            [
                new FixedSource(
                    new ConfiguredMediaModel(MediaPriceKind.SpeechSynthesis, "elevenlabs", "eleven_v4_turbo"),
                    new ConfiguredMediaModel(MediaPriceKind.Transcription, "elevenlabs", "scribe_v2")),
            ]);

        var warning = warnings.ShouldHaveSingleItem();

        warning.ShouldContain("1 configured");
        warning.ShouldContain("scribe_v2");
        warning.ShouldNotContain("eleven_v4_turbo");
    }

    [Fact]
    public async Task A_catalog_and_a_media_model_with_no_price_are_two_separate_warnings()
    {
        var provider = new CatalogProvider("openai", Model("gpt-5.4-mini"));

        var warnings = await WarningsAsync(
            [provider],
            mediaSources: [new FixedSource(new ConfiguredMediaModel(MediaPriceKind.Transcription, "elevenlabs", "scribe_v2"))]);

        warnings.Count.ShouldBe(2);
        warnings.ShouldContain(static warning => warning.Contains("catalog model(s)", StringComparison.Ordinal));
        warnings.ShouldContain(static warning => warning.Contains("configured speech", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_fully_priced_media_configuration_says_nothing()
    {
        var pricing = new TraconPricingOptions();
        pricing.Voice["elevenlabs"] = new Dictionary<string, VoicePriceOverride>(StringComparer.OrdinalIgnoreCase)
        {
            ["scribe_v2"] = new() { PerMinute = 0.4m },
        };

        (await WarningsAsync(
            [],
            pricing,
            [new FixedSource(new ConfiguredMediaModel(MediaPriceKind.Transcription, "elevenlabs", "scribe_v2"))])).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unpriced_embedding_model_is_named_in_its_own_warning_and_in_the_report()
    {
        var access = EmbeddingAccess("openai", "text-embedding-3-small");

        var warning = (await WarningsAsync([], embeddingAccess: access)).ShouldHaveSingleItem();

        warning.ShouldContain("openai/text-embedding-3-small");
        warning.ShouldContain("search_knowledge");
        warning.ShouldContain("Tracon:Pricing:<provider>:<model>:Input");

        // One rule, two readers: the diagnostics report lists the same pair.
        UnpricedModels.FindEmbedding(access, vectorSearchAvailable: true, [], new TraconPricingOptions())
            .ShouldNotBeNull().Pair.ShouldBe("openai/text-embedding-3-small");
    }

    [Fact]
    public async Task A_configured_embedding_price_silences_the_warning()
    {
        var pricing = new TraconPricingOptions();
        pricing.Providers["openai"] = new Dictionary<string, ModelPriceOverride>(StringComparer.OrdinalIgnoreCase)
        {
            ["text-embedding-3-small"] = new() { InputCostPerMillionTokens = 0.02m },
        };

        (await WarningsAsync([], pricing, embeddingAccess: EmbeddingAccess("openai", "text-embedding-3-small"))).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_catalog_price_for_the_embedding_model_silences_the_warning()
    {
        var provider = new CatalogProvider("openai", Model("text-embedding-3-small", input: 0.02m));

        (await WarningsAsync([provider], embeddingAccess: EmbeddingAccess("openai", "text-embedding-3-small"))).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_embedding_model_with_no_name_names_the_setting_that_fixes_it()
    {
        var warning = (await WarningsAsync([], embeddingAccess: EmbeddingAccess("openai", model: null))).ShouldHaveSingleItem();

        warning.ShouldContain("Tracon:Knowledge:EmbeddingModel");
        warning.ShouldContain("openai/unknown");
    }

    [Fact]
    public async Task No_embedding_model_is_named_while_no_run_can_embed_a_query()
    {
        (await WarningsAsync([], embeddingAccess: EmbeddingAccess("openai", "text-embedding-3-small"), vectorSearch: false)).ShouldBeEmpty();
        (await WarningsAsync([], embeddingAccess: null)).ShouldBeEmpty();
    }

    private static EmbeddingProviderAccess EmbeddingAccess(string? provider, string? model)
        => new(Options.Create(new TraconKnowledgeOptions()), new MetadataEmbeddings(provider, model));

    private sealed class MetadataEmbeddings(string? providerName, string? defaultModelId) : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly EmbeddingGeneratorMetadata _metadata = new(providerName, providerUri: null, defaultModelId, defaultModelDimensions: null);

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata : null;

        public void Dispose()
        {
        }
    }

    private sealed class NoVectorStore : IVectorSearchStore
    {
        public int Dimensions => 3;

        public ValueTask UpsertAsync(
            string tenantId, string collection, string sourceId, IReadOnlyList<VectorChunk> chunks, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<VectorSearchHit>> SearchAsync(VectorSearchRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<int> DeleteSourceAsync(string tenantId, string collection, string sourceId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<KnowledgeCollectionSummary>> ListCollectionsAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<string>> ListSourcesAsync(string tenantId, string collection, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>A source that names the models it was given.</summary>
    private sealed class FixedSource(params ConfiguredMediaModel[] models) : IConfiguredMediaModelSource
    {
        public IReadOnlyList<ConfiguredMediaModel> ConfiguredModels() => models;
    }

    /// <summary>A provider that exists only to carry a catalog.</summary>
    /// <remarks>
    /// The warning reads <see cref="IModelProvider.Models"/> and nothing else,
    /// so a client-producing fake would add a dependency this project does not
    /// otherwise take.
    /// </remarks>
    private sealed class CatalogProvider(string name, params ModelDescriptor[] models) : IModelProvider
    {
        public string Name => name;

        public IReadOnlyList<ModelDescriptor> Models => models;

        public IChatClient CreateChatClient(ModelBinding binding) => throw new NotSupportedException();
    }

    private sealed class CollectingLogger : ILogger<UnpricedModelWarningService>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);

            if (logLevel == LogLevel.Warning)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }
}
