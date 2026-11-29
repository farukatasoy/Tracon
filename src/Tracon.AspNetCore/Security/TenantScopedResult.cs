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
/// </remarks>
internal sealed class TenantScopedResult : IResult
{
    /// <summary>Wraps a result.</summary>
    /// <param name="inner">The endpoint's result.</param>
    /// <param name="tenantId">The canonical target tenant.</param>
    public TenantScopedResult(IResult inner, string tenantId)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        Inner = inner;
        TenantId = tenantId;
    }

    /// <summary>Gets the wrapped result.</summary>
    public IResult Inner { get; }

    /// <summary>Gets the tenant the result runs in.</summary>
    public string TenantId { get; }

    /// <inheritdoc />
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        using (AmbientTenantScope.Begin(TenantId))
        {
            await Inner.ExecuteAsync(httpContext).ConfigureAwait(false);
        }
    }
}
