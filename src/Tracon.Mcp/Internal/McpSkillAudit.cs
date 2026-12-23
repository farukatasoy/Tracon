using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>Records a skill of a remote server that a definition names and that a check refused.</summary>
/// <remarks>
/// <para>
/// The entry is <c>mcp.skill.rejected</c> on <c>{server}/{skill}</c>, with the reason. It is best-effort, as
/// every other refusal entry is (<see cref="AuditRecorder.WriteAsync"/>): the skill is refused whether or not it
/// is written. The reason is Tracon's own text; nothing the server sent is written.
/// </para>
/// <para>
/// The same refusal gets one entry an hour (<see cref="McpSkillRejectionWindow"/>): a pin that no longer matches
/// refuses the skill on every run. Every refusal still writes a warning and counts on
/// <c>tracon.mcp.skill.rejections</c>.
/// </para>
/// </remarks>
internal sealed class McpSkillAudit
{
    private readonly IAuditLog _auditLog;
    private readonly IAuditActorResolver _actorResolver;
    private readonly ILogger _logger;
    private readonly TraconMetrics? _metrics;
    private readonly McpSkillRejectionWindow _window;

    public McpSkillAudit(
        IAuditLog auditLog,
        IAuditActorResolver actorResolver,
        ILogger logger,
        TraconMetrics? metrics = null,
        TimeProvider? timeProvider = null)
    {
        _auditLog = auditLog;
        _actorResolver = actorResolver;
        _logger = logger;
        _metrics = metrics;
        _window = new McpSkillRejectionWindow(timeProvider ?? TimeProvider.System);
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

        _metrics?.RecordMcpSkillRejection(server, tenantId);

        var key = new McpSkillRejectionKey(tenantId, server, skill, reason);
        var admission = _window.Admit(key);

        if (admission == McpSkillRejectionAdmission.Suppressed)
        {
            return;
        }

        var written = false;

        try
        {
            written = await AuditRecorder.WriteAsync(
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
        finally
        {
            // A line that was not written (a store failure, a cancelled run) starts no window.
            if (admission == McpSkillRejectionAdmission.Reserved)
            {
                if (written)
                {
                    _window.Written(key);
                }
                else
                {
                    _window.NotWritten(key);
                }
            }
        }
    }
}
