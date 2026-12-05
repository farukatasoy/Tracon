using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Counts the tokens a <c>search_knowledge</c> query embeds into the run that made the call: its usage, its cost, its
/// token budget and the tenant's quota.
/// </summary>
/// <remarks>
/// <para>
/// The embedding generator does not go through the model pipeline, so <see cref="RunBudgetChatClient"/> never sees it
/// and nothing adds its tokens to the run on its own. The query's tokens are a share another model spent, like a
/// context summarizer's or a loop judge's: they go to <see cref="SideChannelUsageAccumulator"/> under the embedding's
/// own provider and model, so the run's usage counts them and <see cref="RunCostCombiner"/> prices them at that model.
/// The tenant's quota consumes the same usage and cost when the run ends.
/// </para>
/// <para>
/// The tree budget does not read the side-channel accumulator, so this meter records into the budget too, with the
/// same count and the same price rule as <see cref="RunBudgetChatClient"/>. Both writes come from ONE normalized
/// usage in ONE method: two hand-built counts would drift apart (a budget that saw a different number than the run).
/// </para>
/// <para>
/// An embedding has no output tokens. A provider that reports only the input count is counted as that many in total,
/// or the budget, which reads the total, would see nothing.
/// </para>
/// <para>
/// The embedding's identity is <see cref="EmbeddingProviderAccess.ProviderName"/> and
/// <see cref="EmbeddingProviderAccess.ModelName"/>. A part that is not known is written as <see cref="UnknownName"/>:
/// the tokens are still counted, and a share no price covers adds nothing to the cost. The startup warning names the
/// missing setting.
/// </para>
/// <para>
/// The meter only READS the ambient run (<see cref="TraconRunContext.Current"/>); outside a run it records nothing.
/// It is called in the tool body's own context, right after the embedding call returns.
/// </para>
/// </remarks>
internal sealed class EmbeddingUsageMeter
{
    /// <summary>The name a share is kept under when its provider or model is not known.</summary>
    internal const string UnknownName = "unknown";

    private readonly EmbeddingProviderAccess _access;
    private readonly IRunPricingResolver? _pricingResolver;

    /// <summary>Creates the meter.</summary>
    /// <param name="access">The embedding's provider checks; they name the provider and the model.</param>
    /// <param name="pricingResolver">
    /// Prices the embedding for a budget or a quota that measures cost. <see langword="null"/> counts the tokens and
    /// adds no cost to the budget.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="access"/> is <see langword="null"/>.</exception>
    public EmbeddingUsageMeter(EmbeddingProviderAccess access, IRunPricingResolver? pricingResolver = null)
    {
        ArgumentNullException.ThrowIfNull(access);

        _access = access;
        _pricingResolver = pricingResolver;
    }

    /// <summary>
    /// The provider and the model an embedding's tokens are kept and priced under: the names
    /// <paramref name="access"/> knows, each part it does not know as <see cref="UnknownName"/>.
    /// </summary>
    /// <param name="access">The embedding's provider checks.</param>
    /// <returns>The pair. The startup warning reads the same pair (<see cref="UnpricedModels.FindEmbedding"/>).</returns>
    internal static (string Provider, string Model) ShareKey(EmbeddingProviderAccess access)
        => (access.ProviderName ?? UnknownName, access.ModelName ?? UnknownName);

    /// <summary>Records the usage one embedding call reported into the ambient run.</summary>
    /// <param name="usage">
    /// The usage the generator reported. Nothing is recorded when it is <see langword="null"/>, or its input count is
    /// missing or negative. It is not modified.
    /// </param>
    public void Record(UsageDetails? usage)
    {
        if (usage?.InputTokenCount is not { } inputTokens || inputTokens < 0)
        {
            return;
        }

        var scope = TraconRunContext.Current;

        if (scope is null)
        {
            return;
        }

        // A new instance: the reported one belongs to the generator.
        var normalized = new UsageDetails { InputTokenCount = inputTokens, TotalTokenCount = inputTokens };
        var (provider, model) = ShareKey(_access);

        scope.ExtraUsage?.Add(normalized, provider, model);

        if (scope.Budget is { } budget)
        {
            // The resolver is asked only when something reads the answer, the rule of RunBudgetChatClient.
            var cost = budget.MeasuresCost
                ? _pricingResolver?.Resolve(provider, model, UsageBreakdown.ToRunUsage(normalized))?.Total()
                : null;

            budget.RecordUsage(inputTokens, cost);
        }
    }
}
