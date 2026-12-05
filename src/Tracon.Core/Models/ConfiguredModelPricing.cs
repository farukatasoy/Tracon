namespace Tracon;

/// <summary>
/// The models the host configured outside a model catalog, whose price the startup warning and the diagnostics report
/// check: the speech and image models, and the embedding model behind <c>search_knowledge</c>.
/// </summary>
/// <remarks>
/// One object for both readers (<c>UnpricedModelWarningService</c> and the diagnostics report), so they are handed the
/// same sources and never disagree about which configured model has no price.
/// </remarks>
/// <param name="mediaModelSources">The sources of the speech and image models the host configured.</param>
/// <param name="embeddingAccess">
/// The knowledge base's embedding checks, which name the embedding model. <see langword="null"/> names no embedding model.
/// </param>
/// <param name="vectorSearchStore">
/// Whether the host has a vector search store. <see langword="null"/> means it has none, so no run embeds a query.
/// </param>
internal sealed class ConfiguredModelPricing(
    IEnumerable<IConfiguredMediaModelSource> mediaModelSources,
    EmbeddingProviderAccess? embeddingAccess = null,
    VectorSearchStoreSlot? vectorSearchStore = null)
{
    private readonly IReadOnlyList<IConfiguredMediaModelSource> _mediaModelSources = [.. mediaModelSources ?? []];

    /// <summary>Lists the configured speech and image models no rate covers (<see cref="UnpricedMediaModels.Find"/>).</summary>
    /// <param name="pricing">The <c>Tracon:Pricing</c> section.</param>
    /// <returns>The models, as <c>provider/model (kind)</c>.</returns>
    public IReadOnlyList<string> FindUnpricedMedia(TraconPricingOptions pricing)
        => UnpricedMediaModels.Find(_mediaModelSources, pricing);

    /// <summary>Names the embedding model when no price covers it (<see cref="UnpricedModels.FindEmbedding"/>).</summary>
    /// <param name="providers">The registered providers and their catalogs.</param>
    /// <param name="pricing">The <c>Tracon:Pricing</c> section.</param>
    /// <returns>The pair and whether both of its parts are known; <see langword="null"/> when nothing is to be named.</returns>
    public (string Pair, bool IsNamed)? FindUnpricedEmbedding(IEnumerable<IModelProvider> providers, TraconPricingOptions pricing)
        => UnpricedModels.FindEmbedding(embeddingAccess, vectorSearchStore?.Store is not null, providers, pricing);
}
