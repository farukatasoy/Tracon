using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Answers whether anything deletes recorded data as it ages: the configuration defaults, or the tenant-wide policies in
/// the store.
/// </summary>
/// <remarks>
/// <para>
/// The flag governs the CONFIGURATION defaults only; a policy row in the store still applies without it. With the flag
/// off, the store is read once while the host starts: the decision is answered when every target that the built-in
/// defaults bound (the targets a new <see cref="TraconRetentionOptions"/> gives an age), and every target the configuration
/// gives an age besides, has an enabled tenant-wide (<c>"*"</c>) policy with an age or a row limit. Removing an age in code
/// does not take its target off the list: with the flag off no configured age deletes anything, so the setting cannot
/// answer whether the deployment's data grows. A tenant's own policy does not count: the question is about the deployment,
/// not one tenant, and a tenant's own disabled policy, which the resolver reads before the tenant-wide one, keeps that
/// tenant's data whatever this check answered.
/// </para>
/// <para>
/// A store that cannot be read is not an answer: the decision is reported permissive with the reason, and a host that
/// accepted the risk starts anyway. A database that the migrations have not prepared yet holds no policy, so the answer
/// on a first start is the same either way.
/// </para>
/// </remarks>
internal sealed class RetentionProfileCheck : IStoreBackedProductionProfileCheck
{
    private static readonly TraconRetentionOptions BuiltInDefaults = new();

    private const string StoreSetting = "tenant-wide (\"*\") retention policies in IRetentionPolicyStore";

    /// <inheritdoc />
    public TraconProductionRisk Risk => TraconProductionRisk.UnboundedRetention;

    private static string FlagSetting => $"{TraconRetentionOptions.SectionName}:{nameof(TraconRetentionOptions.Enabled)}";

    private static string Remedy
        => $"set {FlagSetting} to true and give each target a maximum age, or write an enabled tenant-wide (\"*\") policy " +
           "with a maximum age or a row limit for each target through IRetentionPolicyStore; either way rows are " +
           "deleted only when the tracon.retention job runs, and nothing schedules it. A retention job cleans only the " +
           "tenant it was queued for: call POST /api/retention/run in each tenant, or add one recurring schedule for " +
           "tracon.retention.fanout in the default tenant, which queues a job for every tenant; both need a host that " +
           "runs the job worker";

    /// <inheritdoc />
    public ProductionProfileResult Evaluate(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return services.GetRequiredService<IOptions<TraconRetentionOptions>>().Value.Enabled
            ? ProductionProfileResult.Satisfied(FlagSetting)
            : ProductionProfileResult.Permissive(
                FlagSetting,
                "off, so no configured retention default deletes anything and recorded data grows without a bound",
                Remedy);
    }

    /// <inheritdoc />
    public async ValueTask<ProductionProfileResult> EvaluateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = services.GetRequiredService<IOptions<TraconRetentionOptions>>().Value;

        if (options.Enabled || services.GetService<IRetentionPolicyStore>() is not { } store)
        {
            return Evaluate(services);
        }

        // The targets a policy is asked of: those the built-in defaults give an age, and any the configuration gives one
        // besides. User data and reference data carry none by default, so a policy is not asked of them unless the
        // configuration bounds them. The live options can add a target, never remove one: a host that clears an age in
        // code with the flag off has not bounded anything, it has only stopped saying so.
        var required = RetentionTargets.All
            .Where(target => BuiltInDefaults.ForTarget(target)?.MaxAgeDays is not null
                || options.ForTarget(target)?.MaxAgeDays is not null)
            .ToArray();

        IReadOnlyList<RetentionPolicy> policies;

        try
        {
            policies = await store.ListPoliciesAsync(RetentionWildcard, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            return ProductionProfileResult.Permissive(
                FlagSetting,
                $"off, and the retention policies could not be read ({exception.GetType().Name}), so nothing shows that " +
                "recorded data is deleted as it ages",
                Remedy);
        }

        var bounded = policies
            .Where(static policy => policy is { TenantId: RetentionWildcard, Enabled: true }
                && (policy.MaxAgeDays is not null || policy.MaxRows is not null))
            .Select(static policy => policy.Target)
            .ToHashSet(StringComparer.Ordinal);

        var unbounded = required.Where(target => !bounded.Contains(target)).ToArray();

        return unbounded.Length == 0
            ? ProductionProfileResult.Satisfied(StoreSetting)
            : ProductionProfileResult.Permissive(
                FlagSetting,
                $"off, and {unbounded.Length} target(s) have no enabled tenant-wide policy with an age or a row limit " +
                $"({string.Join(", ", unbounded)}), so their recorded data grows without a bound",
                Remedy);
    }

    private const string RetentionWildcard = "*";
}
