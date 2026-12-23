using System.ComponentModel;

namespace Tracon;

/// <remarks>
/// This endpoint is reachable <strong>without authentication</strong>; the UI
/// has no other way to learn which authentication method to use. Its content
/// is therefore deliberately narrow: it carries no secret, tenant data, agent
/// name, or count information. The version, the store implementations and the
/// protocol names are installation detail and are given only to a caller the
/// other endpoints would admit; every other caller reads <see langword="null"/>.
/// </remarks>
[Description(
    "Response for `{prefix}/api/meta`. Carries the minimum information the\n" +
    "UI needs to configure itself. `version`, `storage` and `protocol` are `null`\n" +
    "for a caller the other endpoints would not admit.")]
internal sealed record TraconMetaResponse
{
    [Description("Version of the running build; `null` for a caller the other endpoints would not admit.")]
    public string? Version { get; init; }

    [Description("Path prefix the endpoints are connected to. The UI builds its own calls from this.")]
    public required string Prefix { get; init; }

    [Description("Active authentication methods.")]
    public required TraconAuthenticationMeta Authentication { get; init; }

    [Description("Active storage implementations; `null` for a caller the other endpoints would not admit.")]
    public TraconStorageMeta? Storage { get; init; }

    [Description("Role permissions of the current caller.")]
    public required TraconRoleMeta Roles { get; init; }

    [Description("Header and sub-protocol names this installation uses; `null` for a caller the other endpoints would not admit.")]
    public TraconProtocolMeta? Protocol { get; init; }
}

/// <remarks>
/// The names follow the installation's identity (<c>Tracon:Identity</c>). A client that reads them here needs no
/// setting of its own; one that cannot read them (a caller not admitted yet) uses the default names.
/// </remarks>
[Description("Reports the header and WebSocket sub-protocol names this installation uses.")]
internal sealed record TraconProtocolMeta
{
    [Description("The request header a platform operator names another tenant in.")]
    public required string TargetTenantHeader { get; init; }

    [Description("The WebSocket sub-protocol of the voice conversation.")]
    public required string VoiceSubProtocol { get; init; }

    [Description("The prefix of the voice sub-protocol that carries the bearer token.")]
    public required string VoiceTokenSubProtocolPrefix { get; init; }

    [Description("The response header of a data subject export that counts the sessions whose conversation could not be read.")]
    public required string UnresolvedConversationsHeader { get; init; }
}

/// <remarks>
/// The UI uses this field to hide edit buttons the caller has no permission
/// for; server-side authorization is still the only source of truth, this
/// field is <strong>not</strong> a security measure. If the corresponding role
/// policy (<see cref="TraconPolicies"/>) is not registered in the
/// consumer's authorization configuration, the corresponding field returns
/// <see langword="true"/>: there is no role restriction, the endpoint only
/// passes through the existing three-layer protection.
/// <c>CanAdministerPlatform</c> is decided by the rule the installation-wide
/// routes enforce and is <see langword="false"/> for a caller the server does not
/// recognize.
/// </remarks>
[Description("Reports which role levels the current request's caller satisfies.")]
internal sealed record TraconRoleMeta
{
    [Description("Whether the caller may read agents, runs, sessions, traces, and statistics.")]
    public required bool CanRead { get; init; }

    [Description("Whether the caller may, in addition to Reader, start runs, give approvals, and delete sessions.")]
    public required bool CanOperate { get; init; }

    [Description("Whether the caller may write agent definitions, add MCP servers, and manage tenants and audit trails.")]
    public required bool CanAdminister { get; init; }

    [Description(
        "Whether the caller passes the gate of the installation-wide tenant routes (`/api/tenants`): the Admin\n" +
        "level and platform authority (an API key with `PlatformAdmin`, the static token, or the\n" +
        "`Tracon.PlatformAdmin` policy while tenants are separated).")]
    public required bool CanAdministerPlatform { get; init; }
}

/// <remarks>
/// Carries only <see langword="bool"/> fields. The policy name is
/// deliberately <strong>not</strong> returned: the UI cannot do anything with
/// the name, and the name would be a configuration detail leaking from an
/// unauthenticated endpoint.
/// </remarks>
[Description("Reports which authentication layers are enabled.")]
internal sealed record TraconAuthenticationMeta
{
    [Description("Whether access from outside loopback is allowed.")]
    public required bool AllowRemoteAccess { get; init; }

    [Description("Whether an `Authorization: Bearer` header is expected.")]
    public required bool RequiresBearerToken { get; init; }

    [Description("Whether an ASP.NET Core authorization policy is applied.")]
    public required bool RequiresAuthorizationPolicy { get; init; }
}

/// <remarks>
/// In-memory stores are a supported mode, not a test helper.
/// They do have limits, however — process lifetime and single node — and the
/// UI should be able to show this to the user.
/// </remarks>
[Description("Reports which storage implementations are active.")]
internal sealed record TraconStorageMeta
{
    [Description(
        "Whether all three stores are persistent. Returns\n" +
        "`false` if any is in-memory.")]
    public required bool Persistent { get; init; }

    [Description("Type name of the agent definition store.")]
    public required string AgentDefinitionStore { get; init; }

    [Description("Type name of the run store.")]
    public required string RunStore { get; init; }

    [Description("Type name of the session store.")]
    public required string SessionStore { get; init; }

    [Description("Type name of the job queue store.")]
    public required string JobStore { get; init; }

    [Description(
        "Whether the background job worker is running in this process. If\n" +
        "`false`, the queue can still be written to and read\n" +
        "from; only this process does not lease jobs.")]
    public required bool JobWorkerEnabled { get; init; }
}
