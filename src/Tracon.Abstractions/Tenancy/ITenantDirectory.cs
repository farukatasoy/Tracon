namespace Tracon;

/// <summary>
/// Lists the tenants a platform operator can choose from in the management API and the console.
/// </summary>
/// <remarks>
/// <para>
/// Read by <c>GET /api/tenants/directory</c>, which the console's tenant switcher calls. The endpoint answers only
/// while cross-tenant access is switched on and only to a caller with platform authority, so an implementation
/// does not judge the caller itself.
/// </para>
/// <para>
/// The built-in directory joins the registered tenants (<see cref="ITenantStore"/>, with their display names) and
/// the tenants the registered <see cref="IRetentionTenantSource"/> names. A host that keeps its tenants elsewhere
/// (its own table, a tenant management module) registers its own directory; the built-in one is registered with
/// <c>TryAdd</c>, so the host's wins. A tenant missing from the list can still be chosen by its identifier: the list
/// is a convenience, not the boundary.
/// </para>
/// <para>
/// <strong>Lifetime and threading:</strong> resolved as a singleton and may be called by two requests at once.
/// <strong>Tenant:</strong> tenant-independent; the call lists tenants and runs for none of them.
/// <strong>Delivery:</strong> no delivery guarantee applies: it is a read, called once per request, never retried.
/// <strong>Failure:</strong> an exception becomes a <c>500</c> whose body does not carry its message; the console
/// then still accepts a typed identifier.
/// </para>
/// <para>
/// An implementation must not depend on an <see cref="IRetentionTenantSource"/> that itself reads this directory:
/// the built-in directory reads the source, and the two would ask each other forever.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class HostTenantDirectory(IHostTenantCatalog catalog) : ITenantDirectory
/// {
///     public async ValueTask&lt;IReadOnlyList&lt;TenantDirectoryEntry&gt;&gt; ListAsync(CancellationToken cancellationToken = default)
///     {
///         var entries = new List&lt;TenantDirectoryEntry&gt;();
///
///         foreach (var tenant in await catalog.ListAsync(cancellationToken))
///         {
///             entries.Add(new TenantDirectoryEntry { TenantId = tenant.Key, DisplayName = tenant.Name });
///         }
///
///         return entries;
///     }
/// }
/// </code>
/// Register it before <c>AddTracon()</c>, so it wins:
/// <c>builder.Services.AddSingleton&lt;ITenantDirectory, HostTenantDirectory&gt;()</c>.
/// </example>
public interface ITenantDirectory
{
    /// <summary>Lists the tenants of the installation.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The tenants, in any order. The endpoint folds every identifier to its canonical form, drops an identifier that
    /// is not valid, merges duplicates and sorts the result.
    /// </returns>
    ValueTask<IReadOnlyList<TenantDirectoryEntry>> ListAsync(CancellationToken cancellationToken = default);
}
