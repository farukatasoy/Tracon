using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Says at startup that a retention rule for knowledge documents deletes nothing when the documents are in a vector store of
/// the host's own (<see cref="VectorDataKnowledgeStore"/>).
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="RetentionTargets.DocumentEmbeddings"/> target is a table of the PostgreSQL package. With the bridge the chunks
/// are in the vector store's collection, so the job reports zero deleted rows and looks healthy while the documents a
/// policy was written for stay. Nothing else says so.
/// </para>
/// <para>
/// It speaks in every environment, because the rule was written on purpose, and only when a rule exists: an age in the
/// configuration with retention on, or an enabled tenant-wide (<c>"*"</c>) policy. A policy of one tenant and one saved while
/// the host runs are not seen here; the guide names the limit.
/// </para>
/// </remarks>
/// <param name="options">The retention configuration.</param>
/// <param name="scopeFactory">Resolves the stores, which a consumer may register as scoped.</param>
/// <param name="logger">The logger.</param>
internal sealed class KnowledgeRetentionGapWarningService(
    IOptions<TraconRetentionOptions> options,
    IServiceScopeFactory scopeFactory,
    ILogger<KnowledgeRetentionGapWarningService> logger) : ITraconStartupCheck
{
    /// <inheritdoc />
    public StartupCheckKind Kind => StartupCheckKind.Advisory;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Bounded, as the other retention warning is: a warning must not hold the start back behind a slow database.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SilentGapWarningService.PolicyReadTimeout);

            using var scope = scopeFactory.CreateScope();

            // A store registered before the bridge wins, and its documents may well be in the table.
            if (scope.ServiceProvider.GetService<IVectorSearchStore>() is not VectorDataKnowledgeStore
                || await FindRuleAsync(scope.ServiceProvider, timeout.Token).ConfigureAwait(false) is not { } rule)
            {
                return;
            }

            logger.LogWarning(
                "Retention has a rule for knowledge documents ({Rule}), but the knowledge base is in the vector store of " +
                "UseVectorDataKnowledgeStore(), which retention does not clean: the rule deletes nothing. Delete the documents " +
                "with DELETE /api/knowledge/..., or let the vector store expire them, and remove the rule.",
                rule);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            logger.LogDebug(exception, "The retention rule for knowledge documents could not be read. No warning is reported.");
        }
    }

    private async ValueTask<string?> FindRuleAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var configured = options.Value;

        if (configured.Enabled && configured.DocumentEmbeddings.MaxAgeDays is not null)
        {
            return $"{TraconRetentionOptions.SectionName}:{nameof(TraconRetentionOptions.DocumentEmbeddings)}:{nameof(RetentionTargetOptions.MaxAgeDays)}";
        }

        if (services.GetService<IRetentionPolicyStore>() is not { } store)
        {
            return null;
        }

        foreach (var policy in await store.ListPoliciesAsync(RetentionPolicyTenant.AllTenants, cancellationToken).ConfigureAwait(false))
        {
            if (policy is { TenantId: RetentionPolicyTenant.AllTenants, Target: RetentionTargets.DocumentEmbeddings, Enabled: true }
                && (policy.MaxAgeDays is not null || policy.MaxRows is not null))
            {
                return $"the tenant-wide policy of target '{RetentionTargets.DocumentEmbeddings}'";
            }
        }

        return null;
    }
}
