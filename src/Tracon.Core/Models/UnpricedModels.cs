namespace Tracon;

/// <summary>
/// Finds the catalog models no price source covers.
/// </summary>
/// <remarks>
/// <para>
/// One implementation, two readers: the startup warning
/// (<c>UnpricedModelWarningService</c>) and the diagnostics report. They must
/// never disagree about which models are unpriced — an operator who reads the
/// report to check the warning has to see the same list.
/// </para>
/// <para>
/// The sources are checked in the SAME order <c>RunPricingResolver.Resolve</c>
/// checks them, with the same "either rate is enough" rule: a model priced on
/// input alone is priced, not unpriced.
/// </para>
/// </remarks>
internal static class UnpricedModels
{
    /// <summary>
    /// Lists the <c>provider/model</c> pairs whose price would resolve to
    /// <see cref="PricingSource.Unknown"/>.
    /// </summary>
    /// <param name="providers">The registered providers and their catalogs.</param>
    /// <param name="pricing">The <c>Tracon:Pricing</c> section, checked as the fallback source.</param>
    /// <returns>The pairs, in catalog order. Empty when every model is priced, or when no model is defined at all.</returns>
    public static IReadOnlyList<string> Find(
        IEnumerable<IModelProvider> providers,
        TraconPricingOptions pricing)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(pricing);

        var unpriced = new List<string>();

        foreach (var provider in providers)
        {
            foreach (var model in provider.Models)
            {
                if (IsPriced(provider.Name, model, pricing))
                {
                    continue;
                }

                var pair = $"{provider.Name}/{model.Name}";

                // The same provider can be registered twice — UseOpenAI()
                // registers one instance for ChatCompletions and one for
                // Responses — and the report has one row per pair.
                if (!unpriced.Contains(pair, StringComparer.OrdinalIgnoreCase))
                {
                    unpriced.Add(pair);
                }
            }
        }

        return unpriced;
    }

    /// <summary>
    /// Names the embedding model the tokens of a <c>search_knowledge</c> query are counted under, when no price covers it.
    /// </summary>
    /// <param name="access">The embedding's provider checks; <see langword="null"/> when the host has none.</param>
    /// <param name="vectorSearchAvailable">Whether the host has a vector search store, so an agent can search at all.</param>
    /// <param name="providers">The registered providers and their catalogs.</param>
    /// <param name="pricing">The <c>Tracon:Pricing</c> section.</param>
    /// <returns>
    /// The <c>provider/model</c> pair, with <see cref="EmbeddingUsageMeter.UnknownName"/> for a part that is not known, and
    /// whether both parts are known; <see langword="null"/> when the pair is priced, or no run can embed a query (no
    /// generator or no vector search store).
    /// </returns>
    /// <remarks>
    /// The pair is the one the meter keeps the tokens under (<see cref="EmbeddingUsageMeter.ShareKey"/>), and the price rule
    /// is the resolver's: a catalog entry of the provider with either rate, else <c>Tracon:Pricing</c>. A pair with an unknown
    /// part is never priced: the tokens are counted, and nothing is billed for them.
    /// </remarks>
    public static (string Pair, bool IsNamed)? FindEmbedding(
        EmbeddingProviderAccess? access,
        bool vectorSearchAvailable,
        IEnumerable<IModelProvider> providers,
        TraconPricingOptions pricing)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(pricing);

        if (access is not { HasGenerator: true } || !vectorSearchAvailable)
        {
            return null;
        }

        var isNamed = access.ProviderName is not null && access.ModelName is not null;
        var (provider, model) = EmbeddingUsageMeter.ShareKey(access);

        if (isNamed && IsPairPriced(provider, model, providers, pricing))
        {
            return null;
        }

        return ($"{provider}/{model}", isNamed);
    }

    // The resolver's lookup for one pair: a catalog entry of the provider that has either rate, else the configured price.
    private static bool IsPairPriced(string providerName, string modelName, IEnumerable<IModelProvider> providers, TraconPricingOptions pricing)
    {
        foreach (var provider in providers)
        {
            if (!string.Equals(provider.Name, providerName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var model in provider.Models)
            {
                if (string.Equals(model.Name, modelName, StringComparison.OrdinalIgnoreCase))
                {
                    return IsPriced(providerName, model, pricing);
                }
            }
        }

        return pricing.Providers.TryGetValue(providerName, out var configured)
               && configured.TryGetValue(modelName, out var price)
               && (price.InputCostPerMillionTokens is not null || price.OutputCostPerMillionTokens is not null);
    }

    private static bool IsPriced(string providerName, ModelDescriptor model, TraconPricingOptions pricing)
    {
        if (model.InputCostPerMillionTokens is not null || model.OutputCostPerMillionTokens is not null)
        {
            return true;
        }

        return pricing.Providers.TryGetValue(providerName, out var configured)
               && configured.TryGetValue(model.Name, out var price)
               && (price.InputCostPerMillionTokens is not null || price.OutputCostPerMillionTokens is not null);
    }
}
