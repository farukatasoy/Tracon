using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Warns once, while the host starts, when a Production installation leaves an
/// extension point unregistered or a setting off that silently disables a
/// feature rather than failing loudly: no content guard, no retention, an
/// audit trail in a store with no chain key.
/// </summary>
/// <remarks>
/// <para>
/// Mirrors <see cref="NonPersistentStorageWarningService"/>'s rules: it warns
/// only in Production and it never throws. It reads one thing beyond what is
/// already in memory: with the retention flag off, the tenant-wide retention
/// policies, once, the same way the production profile answers its retention
/// decision. Policies that bound every target answer the question the warning
/// asks, so it stays quiet; a store that cannot be read is no answer, and the
/// warning is written.
/// </para>
/// <para>
/// No content guard and no retention policy are both deliberate, supported
/// defaults - a package upgrade must not start inspecting content or deleting
/// rows a consumer never asked for. That is why this is a warning and never an
/// exception: it reports the configuration, it does not report a broken setup.
/// </para>
/// <para>
/// <paramref name="environment"/> is optional for the same reason as the
/// storage warning: <c>AddTracon()</c> is valid on a bare service
/// collection no host backs, and <see cref="IHostEnvironment"/> is registered
/// by the host, not by Tracon. Without it the environment is unknown, so
/// the service stays silent rather than guessing.
/// </para>
/// </remarks>
/// <param name="environment">The host environment, when a host provides one.</param>
/// <param name="contentGuards">The registered content guards.</param>
/// <param name="retentionOptions">The data retention settings.</param>
/// <param name="logger">The logger the warnings are written to.</param>
/// <param name="scopeFactory">The scope the retention policies are read in; without it they are not read.</param>
internal sealed class SilentGapWarningService(
    IHostEnvironment? environment,
    IEnumerable<IContentGuard> contentGuards,
    IOptions<TraconRetentionOptions> retentionOptions,
    ILogger<SilentGapWarningService> logger,
    IServiceScopeFactory? scopeFactory = null) : ITraconStartupCheck
{
    /// <inheritdoc />
    public StartupCheckKind Kind => StartupCheckKind.Advisory;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (environment is null || !environment.IsProduction())
        {
            return;
        }

        WarnIfNoContentGuard();
        await WarnIfRetentionDisabledAsync(cancellationToken).ConfigureAwait(false);
        WarnIfAuditChainUnkeyed();
    }

    private void WarnIfAuditChainUnkeyed()
    {
        if (scopeFactory is null)
        {
            return;
        }

        ProductionProfileResult result;

        try
        {
            using var scope = scopeFactory.CreateScope();
            result = new AuditChainKeyProfileCheck().Evaluate(scope.ServiceProvider);
        }
        catch (Exception exception)
        {
            // IAuditLog is a public contract, so this can build a consumer's own log. Reporting the gap must never be
            // the reason a host fails to start; a key that is set but wrong is the start gate's to refuse.
            logger.LogDebug(
                exception,
                "The audit chain key check could not read the audit log or its keys. No warning is reported.");

            return;
        }

        if (result.State != ProductionProfileState.Permissive)
        {
            return;
        }

        logger.LogWarning(
            "Tracon is running in the Production environment and writes its audit trail to a store, not to process " +
            "memory, without a chain key ({Setting} is not set): anyone who can write to the audit table can change " +
            "an entry and recompute every hash after it. Every process that writes the same audit table needs the " +
            "same key - a migrator or a worker as well as the web host; one that writes without it leaves unsigned " +
            "rows in a signed chain. An audit log that protects its entries another way may keep no key; this " +
            "message reports the configuration, it does not report a broken setup.",
            AuditChainKeyRing.ChainKeyIdSetting);
    }

    private void WarnIfNoContentGuard()
    {
        bool anyRegistered;

        try
        {
            anyRegistered = contentGuards.Any();
        }
        catch (Exception exception)
        {
            // IContentGuard is a public contract, so this can run a consumer's
            // own constructor. Reporting the gap must never be the reason a
            // host fails to start.
            logger.LogDebug(
                exception,
                "The content guard registration check could not read the registered guards. No warning is reported.");

            return;
        }

        if (anyRegistered)
        {
            return;
        }

        logger.LogWarning(
            "Tracon is running in the Production environment with no IContentGuard registered: " +
            "no prompt or response is inspected before or after a model call. Register one with " +
            "AddPatternContentGuard() or AddContentGuard<T>() if content moderation is required. " +
            "No content guard is a supported mode; this message reports the configuration, it does " +
            "not report a broken setup.");
    }

    private async Task WarnIfRetentionDisabledAsync(CancellationToken cancellationToken)
    {
        bool enabled;

        try
        {
            enabled = retentionOptions.Value.Enabled;
        }
        catch (Exception exception)
        {
            logger.LogDebug(
                exception,
                "The retention configuration check could not read TraconRetentionOptions. No warning is reported.");

            return;
        }

        if (enabled || await TenantWidePoliciesBoundEveryTargetAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        logger.LogWarning(
            "Tracon is running in the Production environment with data retention disabled " +
            "(Tracon:Retention:Enabled is false), and the tenant-wide (\"*\") retention policies do not " +
            "show that every target is bounded: rows accumulate indefinitely. Set Enabled to true to apply " +
            "the configuration-based defaults, or write an enabled tenant-wide policy with a maximum age or " +
            "a row limit for each target through IRetentionPolicyStore. Either way rows are deleted only when the tracon.retention " +
            "job runs, and nothing schedules it. A retention job cleans only the tenant it was queued for: " +
            "call POST /api/retention/run in each tenant, or add one recurring schedule for " +
            "tracon.retention.fanout in the default tenant, which queues a job for every tenant. " +
            "Both need a host that runs the job worker. " +
            "Unbounded retention is a supported mode; this message " +
            "reports the configuration, it does not report a broken setup.");
    }

    /// <summary>How long the start waits for the tenant-wide retention policies before it writes the warning anyway.</summary>
    internal static readonly TimeSpan PolicyReadTimeout = TimeSpan.FromSeconds(10);

    private async Task<bool> TenantWidePoliciesBoundEveryTargetAsync(CancellationToken cancellationToken)
    {
        if (scopeFactory is null)
        {
            return false;
        }

        try
        {
            // Bounded: a warning must not hold the start back behind a database that is slow to answer or not there
            // yet (this runs before the migrations). A read that does not finish in time is no answer: the warning stays.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(PolicyReadTimeout);

            // Resolved inside a scope: a consumer's policy store may be scoped.
            using var scope = scopeFactory.CreateScope();
            var result = await new RetentionProfileCheck()
                .EvaluateAsync(scope.ServiceProvider, timeout.Token)
                .ConfigureAwait(false);

            return result.State == ProductionProfileState.Satisfied;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            logger.LogDebug(
                exception,
                "The retention warning could not read the tenant-wide retention policies. The warning is reported.");

            return false;
        }
    }
}
