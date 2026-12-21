using Microsoft.AspNetCore.Http;

namespace Tracon;

/// <summary>
/// Records through <see cref="HttpContext.Items"/> that a management API request acts on another tenant, and which
/// tenant the caller itself belongs to.
/// </summary>
/// <remarks>
/// While the target tenant is in effect, <see cref="ITenantContext.TenantId"/> answers the TARGET (it reads
/// <see cref="AmbientTenantScope"/> first). A layer that has to know who the caller is (the platform authority check,
/// <c>GET /api/tenants/current</c>) reads the caller's own tenant here instead, so the scope cannot make the caller
/// look like a member of the tenant it is visiting.
/// </remarks>
internal static class TargetTenantRequestContext
{
    // An object key, not a string: no other code can write this entry by accident.
    private static readonly object ItemsKey = new();

    /// <summary>Records the caller's own tenant and the tenant the request acts on.</summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="ownTenantId">The caller's own tenant, canonical.</param>
    /// <param name="targetTenantId">The tenant the request acts on, canonical.</param>
    public static void Set(HttpContext httpContext, string ownTenantId, string targetTenantId)
        => httpContext.Items[ItemsKey] = new Entry(ownTenantId, targetTenantId);

    /// <summary>Gets the caller's own tenant while the request acts on another one.</summary>
    /// <param name="httpContext">The current request.</param>
    /// <returns>The caller's own tenant; <see langword="null"/> when the request acts on the caller's tenant.</returns>
    public static string? GetOwnTenant(HttpContext httpContext)
        => httpContext.Items.TryGetValue(ItemsKey, out var value) && value is Entry entry ? entry.OwnTenantId : null;

    /// <summary>Gets the tenant the request acts on, when it is not the caller's own.</summary>
    /// <param name="httpContext">The current request.</param>
    /// <returns>The target tenant; <see langword="null"/> when the request acts on the caller's tenant.</returns>
    public static string? GetTargetTenant(HttpContext httpContext)
        => httpContext.Items.TryGetValue(ItemsKey, out var value) && value is Entry entry ? entry.TargetTenantId : null;

    /// <summary>
    /// Reads the cached result of the session management policy evaluation in the caller's own tenant, if already evaluated.
    /// </summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="managesSessions">The cached answer when <see langword="true"/> is returned.</param>
    /// <returns><see langword="true"/> when the policy has already been evaluated for this request.</returns>
    public static bool TryGetManagesSessions(HttpContext httpContext, out bool managesSessions)
    {
        if (httpContext.Items.TryGetValue(ItemsKey, out var value) && value is Entry { ManagesSessions: { } cached })
        {
            managesSessions = cached;

            return true;
        }

        managesSessions = false;

        return false;
    }

    /// <summary>Caches the session management policy evaluation result on the current cross-tenant request.</summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="managesSessions">Whether the caller satisfied the policy in its own tenant.</param>
    public static void SetManagesSessions(HttpContext httpContext, bool managesSessions)
    {
        if (httpContext.Items.TryGetValue(ItemsKey, out var value) && value is Entry entry)
        {
            entry.ManagesSessions = managesSessions;
        }
    }

    private sealed class Entry(string ownTenantId, string targetTenantId)
    {
        public string OwnTenantId { get; } = ownTenantId;

        public string TargetTenantId { get; } = targetTenantId;

        public bool? ManagesSessions { get; set; }
    }
}
