using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>
/// Says whether a caller with platform authority may point the management API at a tenant other than its own.
/// </summary>
/// <remarks>
/// <para>
/// The caller names the tenant in the <c>X-Tracon-Target-Tenant</c> header. The header is honoured only on the
/// management API (<c>/api/*</c> under the <c>MapTracon</c> prefix). The OpenAI-compatible routes, AG-UI, A2A, MCP,
/// the voice socket and the inbound triggers answer <c>403</c> to a header that names another tenant, so a client
/// never runs in a tenant it did not expect.
/// </para>
/// <para>
/// A target tenant is accepted only when tenants are separated, the mode is not <see cref="Off"/>, the tenant is on
/// the allow list when one is set, and the caller has platform authority: an API key with the <c>PlatformAdmin</c>
/// scope, the static <c>AuthToken</c>, a claims principal that satisfies the <c>Tracon.PlatformAdmin</c> policy
/// (a policy that is not registered denies), or the anonymous local operator.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// app.MapTracon("/tracon", options =>
/// {
///     options.RequireAuthorization("TraconOperators");
///     options.CrossTenantAccess = CrossTenantAccessMode.ReadOnly;
/// });
/// </code>
/// </example>
[JsonConverter(typeof(JsonStringEnumConverter<CrossTenantAccessMode>))]
public enum CrossTenantAccessMode
{
    /// <summary>A header that names another tenant is refused with <c>403</c>. The default.</summary>
    Off = 0,

    /// <summary>
    /// The caller may send <c>GET</c> and <c>HEAD</c> requests to another tenant; every other method is refused with
    /// <c>403</c>.
    /// </summary>
    ReadOnly = 1,

    /// <summary>
    /// The caller may read and change another tenant. Each endpoint still applies its own role policy and API key
    /// scope, and the audit trail records the caller, not the tenant.
    /// </summary>
    ReadWrite = 2,
}
