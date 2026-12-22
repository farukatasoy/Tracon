using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>Records a skill of a remote server that a definition names and that a check refused.</summary>
/// <remarks>
/// The entry is <c>mcp.skill.rejected</c> on <c>{server}/{skill}</c>, with the reason. It is best-effort, as
/// every other refusal entry is (<see cref="AuditRecorder.WriteAsync"/>): the skill is refused whether or not it
/// is written. The reason is Tracon's own text; nothing the server sent is written.
/// </remarks>
internal sealed class McpSkillAudit
{
    private readonly IAuditLog _auditLog;
    private readonly IAuditActorResolver _actorResolver;
    private readonly ILogger _logger;
    private readonly TraconMetrics? _metrics;

    public McpSkillAudit(IAuditLog auditLog, IAuditActorResolver actorResolver, ILogger logger, TraconMetrics? metrics = null)
    {
        _auditLog = auditLog;
        _actorResolver = actorResolver;
        _logger = logger;
        _metrics = metrics;
    }

    /// <summary>Logs and records one refusal.</summary>
    public async ValueTask RejectAsync(
        string tenantId,
        string server,
        string skill,
        string reason,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "The skill '{SkillName}' of MCP server '{ServerName}' was refused: {Reason}.",
            skill,
            server,
            reason);

        await AuditRecorder.WriteAsync(
                _auditLog,
                _actorResolver,
                _logger,
                _metrics,
                tenantId,
                "mcp.skill.rejected",
                $"{server}/{skill}",
                before: null,
                after: JsonSerializer.Serialize(reason, TraconCoreJsonContext.Default.String),
                cancellationToken)
            .ConfigureAwait(false);
    }
}
