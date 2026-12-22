using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>The <see cref="IMcpSkillsSourceFactory"/> implementation.</summary>
internal sealed class McpSkillsSourceFactory : IMcpSkillsSourceFactory
{
    private readonly McpToolCatalog _catalog;
    private readonly McpSkillAudit _audit;
    private readonly ILogger<McpSkillsSource> _logger;
    private readonly ContentGuardPipeline? _guards;

    public McpSkillsSourceFactory(
        McpToolCatalog catalog,
        IAuditLog auditLog,
        IAuditActorResolver actorResolver,
        ILoggerFactory loggerFactory,
        TraconMetrics? metrics = null,
        ContentGuardPipeline? guards = null)
    {
        _guards = guards;
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(auditLog);
        ArgumentNullException.ThrowIfNull(actorResolver);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        _catalog = catalog;
        _logger = loggerFactory.CreateLogger<McpSkillsSource>();
        _audit = new McpSkillAudit(auditLog, actorResolver, _logger, metrics);
    }

    /// <inheritdoc />
    public AgentSkillsSource Create(IReadOnlyList<McpSkillReference> references, Func<string> tenantId)
        => new McpSkillsSource(
            references,
            tenantId,
            (tenant, server) => _catalog.TryGetConnection(tenant, server, out var connection) ? connection.Skills : null,
            _audit,
            _logger,
            _guards);
}
