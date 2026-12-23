using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Enforces the rule that <c>audit_log</c> never receives conversation
/// content: it is reviewed, closed allowlist of the source files that are allowed
/// to write an audit entry at all.
/// </summary>
/// <remarks>
/// <para>
/// This is a boundary test, not a content-sniffing one: proving that a given
/// string does not "look like" conversation content is not reliable, so instead
/// every call SITE that writes to the audit trail (either <c>AuditRecorder</c>
/// path, or a direct <c>IAuditLog.WriteAsync</c>) must be a file already reviewed
/// and named below. BOTH recorder paths are watched: the fail-closed one writes
/// the same entry shape as the best-effort one, so an unreviewed file could put
/// conversation content in <c>audit_log</c> through it just as easily. A new call site fails this test
/// until a human adds it to the list — which is the point: the review happens
/// once, deliberately, not by guessing from a diff later.'s
/// evidence table for
/// the review that produced this list; every entry is a management/governance
/// action (API key, catalog, quota, retention, session/agent/tool-rule/tenant
/// administration, approval decision, external-call audit), never conversation
/// history.
/// </para>
/// <para>
/// Reads project sources from disk — the same pattern as
/// <see cref="SourceLanguageTests"/>.
/// </para>
/// </remarks>
public sealed class AuditContentPolicyTests
{
    /// <summary>
    /// Every file allowed to call <c>AuditRecorder.WriteAsync</c>,
    /// <c>AuditRecorder.WriteOrThrowAsync</c> or a direct <c>IAuditLog.WriteAsync</c>,
    /// relative to the repository root.
    /// </summary>
    private static readonly string[] AllowedCallSites =
    [
        // AspNetCore endpoints — administrator actions.
        // Reviewed: agent.file-memory.erased writes the agent name and the NUMBER of files - never a file name or
        // a content, which come from users' conversations (the trail is not protected at rest).
        "src/Tracon.AspNetCore/Endpoints/AgentEndpoints.FileMemory.cs",
        "src/Tracon.AspNetCore/Endpoints/ApiKeyEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/ApprovalEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/CatalogEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/DataSubjectEndpoints.cs",
        // Reviewed: definitions.export and definitions.import write the COUNTS of the definitions of each
        // kind and, for an import, the SHA-256 of the file - never a definition. The file holds instructions an
        // administrator authored; the line names none of them (the trail is not protected at rest).
        "src/Tracon.AspNetCore/Endpoints/DefinitionTransferEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/EvalEndpoints.cs",
        // Reviewed: mcp.oauth.authorization-server-changed names the server, the previous and the new authorization
        // server address (without user information, query or fragment) and whether the flow went on. It carries
        // no token and no client secret.
        "src/Tracon.AspNetCore/Endpoints/GovernanceEndpoints.cs",
        // Reviewed: knowledge.upload and knowledge.delete write the collection name and the source
        // identifier, with no before or after payload - never the document's text or a chunk.
        "src/Tracon.AspNetCore/Endpoints/KnowledgeEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/QuotaEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/RetentionEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/RunEndpoints.FeedbackAndStream.cs",
        "src/Tracon.AspNetCore/Endpoints/RunEndpoints.Operations.cs",
        "src/Tracon.AspNetCore/Endpoints/SessionEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/TenantProviderEndpoints.cs",
        // Reviewed: tenant_tool_policy.save and .delete write the two lists of tool NAMES and
        // permission strings an administrator typed - configuration, never conversation content.
        "src/Tracon.AspNetCore/Endpoints/TenantToolPolicyEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/TriggerEndpoints.cs",
        "src/Tracon.AspNetCore/Endpoints/WebhookEndpoints.cs",

        // AspNetCore internals — tool approval/result resolution, external call audit.
        "src/Tracon.AspNetCore/Internal/ClientToolResultResolver.cs",
        // Reviewed: tool_input.answer names the request, the server, the tool, the action and the
        // NAMES of the fields the user filled in - never a value, which can hold whatever the user typed
        // for a third-party server (the trail is not protected at rest).
        "src/Tracon.AspNetCore/Internal/ToolInputResolver.cs",
        "src/Tracon.AspNetCore/Security/ExternalCallAudit.cs",

        // Core — the write helper itself, and store decorators (all administrator
        // actions: agent/experiment/mcp-server/session/skill/skill-script-grant/tenant/
        // tool-approval-rule/workflow-definition writes).
        "src/Tracon.Core/Audit/AuditRecorder.cs",
        "src/Tracon.Core/Audit/AuditingAgentDefinitionStore.cs",
        // Reviewed: writes the skill DEFINITION (name, description, instructions,
        // scripts, resources) — agent configuration an administrator authored, the
        // same category as an agent definition. It carries no conversation content:
        // a skill is never a user message or a model reply.
        "src/Tracon.Core/Audit/AuditingAgentSkillStore.cs",
        "src/Tracon.Core/Audit/AuditingExperimentStore.cs",
        "src/Tracon.Core/Audit/AuditingMcpServerStore.cs",
        "src/Tracon.Core/Audit/AuditingSessionStore.cs",
        "src/Tracon.Core/Audit/AuditingSkillScriptGrantStore.cs",
        "src/Tracon.Core/Audit/AuditingTenantStore.cs",
        "src/Tracon.Core/Audit/AuditingToolApprovalRuleStore.cs",
        "src/Tracon.Core/Audit/AuditingWorkflowDefinitionStore.cs",
        "src/Tracon.Core/Experiments/CanaryEvaluationService.cs",

        // Core - the cancellation of a run, shared by the HTTP endpoint and host code.
        // Reviewed: run.cancel names the run and, when the host gives one, the reason in the host's own words (at most
        // 256 characters, never the run's content); it is the record the cancel endpoint has always written.
        "src/Tracon.Core/Runs/RunCancellationService.cs",
        // Reviewed: run.inject records only injectionId and userId on the run entity, never the injected message text.
        "src/Tracon.Core/Runs/RunInjectionService.cs",

        // Core - the answer to a human request and the decision about a tool call. Both live in Core since the queue
        // that takes an answer from host code shares them with the HTTP endpoints.
        // Reviewed: approval.decision names the tool and the yes/no, and the reason the approver
        // typed - the same record the approval inbox has always written. Two surfaces call this one file: the run
        // request body (ToolApprovalResolver) and the answer to a workflow's tool approval (WorkflowResponseGate).
        "src/Tracon.Core/Approvals/ToolApprovalDecisionRecorder.cs",
        // Reviewed: workflow.respond names the source run, the request id, the
        // run the answer starts, the mode and a SHA-256 of the answer - never the answer,
        // which can hold whatever the person typed (the trail is not protected at rest).
        "src/Tracon.Core/Workflows/WorkflowResponseGate.Recording.cs",
        // Reviewed: workflow.response.abandoned names the source run, the request id, the released run,
        // the states of the answer and of its chain, and the administrator's optional reason (at most 256
        // characters). It carries neither the answer nor the run's content.
        "src/Tracon.Core/Workflows/WorkflowResponseRelease.cs",

        // Core — a content guard's BLOCK DECISION (rule name only, never the
        // blocked text) and a skill script run record.
        "src/Tracon.Core/Guards/ContentGuardPipeline.cs",
        "src/Tracon.Core/Skills/Scripts/SandboxedSkillScriptRunner.cs",

        // Reviewed: mcp.skill.rejected names the server and the skill, with Tracon's
        // own reason - nothing the remote server sent.
        "src/Tracon.Mcp/Internal/McpSkillAudit.cs",
        // Reviewed: provider_file.abandoned writes the provider's name, its file identifier, the attempt count and the
        // exception type with its HTTP status - never the attachment, its name or the provider's text.
        "src/Tracon.Core/Attachments/ProviderFileReaper.cs",
    ];

    /// <remarks>
    /// 🚨 No <c>\b</c> before <c>auditLog</c>: a word boundary does NOT exist
    /// between <c>_</c> and a letter (both are "word" characters), so
    /// <c>\bauditLog\.WriteAsync</c> silently missed a field named
    /// <c>_auditLog</c> — an independent review caught this. Matching
    /// without a boundary at all is deliberate: a false positive
    /// here only means one extra file needs a human look, which is the safe
    /// direction for a closed allowlist; a false negative is the actual risk.
    /// </remarks>
    private static readonly Regex CallSitePattern = new(
        @"\bAuditRecorder\.Write(?:OrThrow)?Async\s*\(|[Aa]udit[Ll]og\.WriteAsync\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    [Fact]
    public void Every_audit_write_call_site_is_a_reviewed_file()
    {
        var repoRoot = FindRepoRoot();
        var allowed = new HashSet<string>(AllowedCallSites, StringComparer.Ordinal);
        var unexpected = new List<string>();

        foreach (var file in RepositorySourceSnapshot.EnumerateFiles(Path.Combine(repoRoot, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');

            if (!CallSitePattern.IsMatch(RepositorySourceSnapshot.ReadAllText(file)))
            {
                continue;
            }

            if (!allowed.Contains(relative))
            {
                unexpected.Add(relative);
            }
        }

        unexpected.ShouldBeEmpty(
            "A new call site writes to the audit trail but is not in AuditContentPolicyTests's " +
            "reviewed allowlist. Confirm it writes a governance/administration record — never " +
            "conversation content — then add it to AllowedCallSites.");
    }

    [Fact]
    public void Every_allowed_file_still_exists_and_still_calls_the_audit_log()
    {
        var repoRoot = FindRepoRoot();
        var stale = new List<string>();

        foreach (var relative in AllowedCallSites)
        {
            var path = Path.Combine(repoRoot, relative);

            if (!File.Exists(path) || !CallSitePattern.IsMatch(RepositorySourceSnapshot.ReadAllText(path)))
            {
                stale.Add(relative);
            }
        }

        stale.ShouldBeEmpty(
            "An entry in AllowedCallSites no longer calls the audit log (or no longer exists); " +
            "remove it to keep the allowlist accurate.");
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tracon.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Could not find the repository root (Tracon.slnx) from the test output directory.");
    }
}
