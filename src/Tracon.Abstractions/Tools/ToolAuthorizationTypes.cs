namespace Tracon;

/// <summary>
/// Decides whether a tenant/user may call a specific tool.
/// </summary>
/// <remarks>
/// <para>
/// This is separate from approval (<see cref="ToolDescriptor.RequiresApproval"/>).
/// Approval asks a human "is this call okay this time"; this interface asks
/// the installation's own policy "can this caller call this tool at all".
/// Both can apply to the same tool; when they do, authorization runs first —
/// asking a human to approve a call the caller could never make anyway is
/// backwards. A call this handler denies therefore opens no approval request: the model reads
/// the reason as the tool's result and the run goes on in the same turn.
/// </para>
/// <para>
/// <strong>An approved call reaches the handler twice.</strong> It is asked once before the approval request is
/// opened, and once more after the approval, right before the tool's body, because a permission can be taken away
/// while a request waits. A call the handler (or the tenant's tool policy) denied before the request is not asked about a
/// second time; a call the argument validator rejected is, because the handler allowed it first. The decision
/// should therefore be idempotent: a handler that writes an audit row on every call writes two rows for a call that was
/// approved, and a handler that counts calls against a limit counts it twice.
/// </para>
/// <para>
/// The default implementation (<c>AllowAllToolAuthorizationHandler</c>,
/// registered with <c>TryAdd</c>) allows every call, so an installation that
/// registers nothing keeps today's behavior exactly. A consumer replaces the
/// registration to enforce its own rule.
/// </para>
/// <para>
/// If this handler throws, the call is <strong>denied</strong> (fail-closed).
/// A gate that fails open on an exception is not a gate.
/// </para>
/// <para>
/// <strong>The tenant's tool policy comes first.</strong> Before the handler is asked, the tool chain checks the
/// calling tenant's <see cref="TenantToolPolicy"/> (saved with <see cref="ITenantToolPolicyStore"/>, or through
/// <c>PUT /api/tenants/{tenantId}/tools</c>). A call the policy refuses never reaches this handler, and a call
/// needs both to allow it. A tenant with no policy passes the policy unless <c>Tracon:Tools:RequireTenantPolicy</c>
/// is on. The policy covers exactly the tools listed below that this handler is asked about, and no others.
/// </para>
/// <para>
/// The handler is asked for every call that runs through Tracon's tool chain: a tool registered in code, a tool of an
/// MCP server, the <c>file_access_*</c> tools of a session workspace (<see cref="ToolEffect.Read"/>,
/// <see cref="ToolEffect.Write"/> or <see cref="ToolEffect.Destructive"/>), <c>search_knowledge</c>, the
/// <c>search_conversation_memory</c> tool of an on-demand conversation memory (both <see cref="ToolEffect.External"/>:
/// the text of the query leaves the process), the <c>search_files</c> tool of an on-demand file text search
/// (<see cref="ToolEffect.Read"/>) and a tool that an agent extension brings (with the effect the extension
/// declares, or <see cref="ToolEffect.External"/>). The workspace tools, the three searches and the tools of extensions
/// are not in <see cref="IToolRegistry"/>, so their names are not listed by <c>GET /api/tools</c>. The handler is not
/// asked for a hosted tool (it runs at the model provider), an agent called as a tool, a skill tool, or the file memory,
/// todo and harness tools.
/// </para>
/// </remarks>
public interface IToolAuthorizationHandler
{
    /// <summary>Decides whether the call described by <paramref name="request"/> may proceed.</summary>
    /// <param name="request">The call being authorized.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The decision.</returns>
    ValueTask<ToolAuthorizationResult> AuthorizeAsync(
        ToolAuthorizationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Describes one tool call awaiting an authorization decision.</summary>
public sealed record ToolAuthorizationRequest
{
    /// <summary>Gets the tool name.</summary>
    public required string ToolName { get; init; }

    /// <summary>Gets the tool's effect class.</summary>
    public required ToolEffect Effect { get; init; }

    /// <summary>
    /// Gets the permission name the tool declared, or <see langword="null"/>
    /// when the tool declared none.
    /// </summary>
    /// <remarks>
    /// This is an <strong>opaque string</strong>. Tracon does not resolve,
    /// validate, or store its meaning anywhere but the audit trail — only the
    /// handler interprets it.
    /// </remarks>
    public string? RequiredPermission { get; init; }

    /// <summary>Gets the calling run's tenant.</summary>
    public required string TenantId { get; init; }

    /// <summary>Gets the calling run's user, or <see langword="null"/> when unknown.</summary>
    public string? UserId { get; init; }

    /// <summary>Gets the identity of the run making the call.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the name of the agent making the call.</summary>
    public required string AgentName { get; init; }
}

/// <summary>The outcome of an authorization decision.</summary>
public sealed record ToolAuthorizationResult
{
    /// <summary>Gets whether the call may proceed.</summary>
    public required bool IsAllowed { get; init; }

    /// <summary>
    /// Gets the text returned to the model as the tool's result when the call
    /// is denied. <see langword="null"/> when allowed.
    /// </summary>
    /// <remarks>
    /// This text is sent to the model, not shown to the user directly — the
    /// same rule applies to every other model-facing string. It carries
    /// no secret.
    /// </remarks>
    public string? Reason { get; init; }

    /// <summary>Creates an allowing result.</summary>
    /// <returns>A result with <see cref="IsAllowed"/> set to <see langword="true"/>.</returns>
    public static ToolAuthorizationResult Allow() => new() { IsAllowed = true };

    /// <summary>Creates a denying result.</summary>
    /// <param name="reason">The text returned to the model as the tool's result.</param>
    /// <returns>A result with <see cref="IsAllowed"/> set to <see langword="false"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is empty or whitespace.</exception>
    public static ToolAuthorizationResult Deny(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        return new ToolAuthorizationResult { IsAllowed = false, Reason = reason };
    }
}
