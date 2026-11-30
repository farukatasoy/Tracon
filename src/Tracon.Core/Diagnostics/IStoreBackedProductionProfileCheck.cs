namespace Tracon;

/// <summary>
/// A production profile check whose answer reads a store while the host starts.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IProductionProfileCheck.Evaluate"/> is synchronous, and a store read is not; a check of Tracon's own that
/// must read one answers here and the validator awaits it. <see cref="IProductionProfileCheck.Evaluate"/> stays the
/// answer without the store.
/// </para>
/// <para>
/// Internal on purpose: no check outside Tracon needs a store yet, and a public seam would be a second way to write the
/// same check.
/// </para>
/// </remarks>
internal interface IStoreBackedProductionProfileCheck : IProductionProfileCheck
{
    /// <summary>Answers the decision, reading the store.</summary>
    /// <param name="services">A scoped service provider, valid for the duration of the call.</param>
    /// <param name="cancellationToken">The host's start token.</param>
    /// <returns>What the check found; a store that cannot be read is an answer, not an exception.</returns>
    ValueTask<ProductionProfileResult> EvaluateAsync(IServiceProvider services, CancellationToken cancellationToken);
}
