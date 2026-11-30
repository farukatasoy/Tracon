using Microsoft.AspNetCore.Http;

namespace Tracon;

/// <summary>
/// Runs an endpoint's <see cref="IResult"/> inside the tenant the request targets.
/// </summary>
/// <remarks>
/// <para>
/// An endpoint filter returns before the result is written. A streamed answer (the run and workflow event streams, a
/// server-sent events result, a file) reads its store while it is written, after the filter's own tenant scope has
/// been restored, and would read the caller's own tenant. This wrapper opens the scope again for exactly the time the
/// inner result executes, in its own body, so the value flows into everything the result awaits and is gone once it
/// finishes.
/// </para>
/// <para>
/// The status code and the content type are the inner result's: only <see cref="ExecuteAsync"/> is delegated, and the
/// OpenAPI document is built from the endpoint's declared return type, not from the runtime result.
/// </para>
/// <para>
/// The application's own tenant scope (<see cref="IHostTenantScope"/>) is opened again with it, for the same reason: a
/// streamed run runs the application's run gate, tools and sinks while the result is written.
/// </para>
/// </remarks>
internal sealed class TenantScopedResult : IResult
{
    private readonly IHostTenantScope? _hostScopes;

    /// <summary>Wraps a result.</summary>
    /// <param name="inner">The endpoint's result.</param>
    /// <param name="tenantId">The canonical target tenant.</param>
    /// <param name="hostScopes">The application's tenant scope source, or <see langword="null"/> when none is registered.</param>
    public TenantScopedResult(IResult inner, string tenantId, IHostTenantScope? hostScopes = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        Inner = inner;
        TenantId = tenantId;
        _hostScopes = hostScopes;
    }

    /// <summary>Gets the wrapped result.</summary>
    public IResult Inner { get; }

    /// <summary>Gets the tenant the result runs in.</summary>
    public string TenantId { get; }

    /// <inheritdoc />
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        // Both scopes are opened in this body, so the values flow into everything the result awaits.
        using (AmbientTenantScope.Begin(TenantId))
        {
            var logger = HostTenantScopeGuard.Logger(httpContext.RequestServices);

            // Nothing is written yet: a scope that cannot be opened answers the same 500 the filter answers, and the
            // inner result (a streamed run included) never runs outside the application's tenant.
            if (!HostTenantScopeGuard.TryBegin(_hostScopes, TenantId, logger, HostTenantScopeGuard.CrossTenantRequest, out var hostScope))
            {
                await HostTenantScopeGuard.Failed().ExecuteAsync(httpContext).ConfigureAwait(false);

                return;
            }

            try
            {
                await Inner.ExecuteAsync(httpContext).ConfigureAwait(false);
            }
            finally
            {
                HostTenantScopeGuard.Dispose(hostScope, logger, HostTenantScopeGuard.CrossTenantRequest);
            }
        }
    }
}
