using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Decides whether the caller may act on a tenant other than its own.
/// </summary>
/// <remarks>
/// <para>
/// Most endpoints never face this question: they act on the AMBIENT tenant
/// (<see cref="ITenantContext"/>), which is the caller's own. A few take the
/// tenant from the request — <c>/api/tenants/{tenantId}/providers</c>,
/// <c>/egress</c> and the tenant records — because an operator of the
/// installation manages every tenant through them. Nothing enforced
/// that the caller WAS such an operator: a key bound to tenant A with
/// <c>SecurityAdmin</c>, or a claims-based Admin of tenant A, could point
/// tenant B's provider binding at an address A controls.
/// </para>
/// <para>
/// Platform authority per identity, in the order the request proves it:
/// </para>
/// <list type="number">
/// <item><description>An API key needs the <see cref="ApiKeyScope.PlatformAdmin"/> scope.</description></item>
/// <item><description>The static <see cref="TraconEndpointOptions.AuthToken"/> identifies the installation: it has it.</description></item>
/// <item><description>
/// A claims principal needs the <see cref="TraconPolicies.PlatformAdmin"/> policy
/// while tenants are separated (<c>UseTenancy</c>, or an application's own
/// <see cref="ITenantContext"/>); a policy that is not registered DENIES. In a
/// single-tenant installation there is no "other tenant" for it to reach.
/// </description></item>
/// <item><description>
/// An anonymous caller is the zero-configuration local operator: with no
/// authentication configured, only the loopback interface reaches it. It has it.
/// </description></item>
/// </list>
/// <para>
/// The answer is about the caller, so it is decided in the caller's own tenant. A request that carries the target
/// tenant header is let into the target only after this check passed there, and every later question inside the
/// target (a route that names a tenant, <c>GET /api/tenants/current</c>) is answered from that decision, not asked again
/// in the target tenant.
/// </para>
/// </remarks>
internal static class CrossTenantAuthority
{
    /// <summary>
    /// Returns a <c>403</c> when the caller may not act on <paramref name="targetTenantId"/>.
    /// </summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="targetTenantId">
    /// The canonical tenant the request acts on, or <see langword="null"/> when it
    /// acts on every tenant of the installation (a listing).
    /// </param>
    /// <returns>The rejection; <see langword="null"/> when the caller may proceed.</returns>
    public static ValueTask<ProblemHttpResult?> CheckAsync(HttpContext httpContext, string? targetTenantId)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        return CheckCallerAsync(
            httpContext,
            targetTenantId,
            ApiKeyRequestContext.Get(httpContext),
            StaticTokenRequestContext.IsSet(httpContext),
            logMissingPolicy: true);
    }

    /// <summary>
    /// The same decision for a caller identified outside the endpoint filter, which records the credential on the
    /// request. The discovery endpoint runs without the filter and uses this, so what it reports cannot drift from what
    /// the routes enforce.
    /// </summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="targetTenantId">As for <see cref="CheckAsync"/>.</param>
    /// <param name="apiKey">The API key that authenticated the request; <see langword="null"/> without one.</param>
    /// <param name="staticToken">Whether the static token authenticated the request.</param>
    /// <param name="logMissingPolicy">
    /// Whether a refusal for want of the platform policy is logged. A caller that only asks, without refusing a
    /// request, passes <see langword="false"/>: the console asks on every load.
    /// </param>
    /// <returns>The rejection; <see langword="null"/> when the caller may proceed.</returns>
    public static async ValueTask<ProblemHttpResult?> CheckCallerAsync(
        HttpContext httpContext,
        string? targetTenantId,
        ApiKeyRecord? apiKey,
        bool staticToken,
        bool logMissingPolicy)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var services = httpContext.RequestServices;

        if (targetTenantId is not null)
        {
            // The caller's OWN tenant. While a request targets another tenant, the tenant context answers the target,
            // and reading it here would let the visit make the caller look like a member of the tenant it visits.
            var ownTenantId = TargetTenantRequestContext.GetOwnTenant(httpContext)
                ?? services.GetRequiredService<ITenantContext>().TenantId;

            if (string.Equals(ownTenantId, targetTenantId, StringComparison.Ordinal))
            {
                return null;
            }
        }

        // A request that already acts on another tenant proved this authority before the target tenant came into effect:
        // the switch itself asks this question, in the caller's own tenant. Asked again inside the target, a policy whose
        // requirement reads the ambient tenant (a host's permission grants are per tenant) would find the caller's grant
        // missing, and an operator would be refused on the very tenant it was let into.
        if (TargetTenantRequestContext.GetTargetTenant(httpContext) is not null)
        {
            return null;
        }

        if (apiKey is { } key)
        {
            return key.Scopes.Contains(ApiKeyScope.PlatformAdmin)
                ? null
                : Denied(
                    $"This API key is bound to tenant '{key.TenantId}'. Acting on another tenant " +
                    $"requires a key that also carries the '{ApiKeyScope.PlatformAdmin}' scope.");
        }

        if (staticToken)
        {
            return null;
        }

        if (httpContext.User.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        // Whether tenants are separated, not whether UseTenancy switched them on: an application that binds its own
        // tenant context (and never calls UseTenancy) separates tenants too, and its claims-based Admin of one tenant
        // must not reach another without the platform policy.
        if (!TenantSeparation.IsSeparated(services))
        {
            return null;
        }

        var policy = services.GetService<IAuthorizationPolicyProvider>() is { } provider
            ? await provider.GetPolicyAsync(TraconPolicies.PlatformAdmin).ConfigureAwait(false)
            : null;

        if (policy is null)
        {
            var logger = logMissingPolicy
                ? services.GetService<ILoggerFactory>()?.CreateLogger(TraconEndpointFilter.LoggerCategory)
                : null;

            if (logger?.IsEnabled(LogLevel.Information) == true)
            {
                logger.LogInformation(
                    "A cross-tenant request was refused: the '{Policy}' authorization policy is not registered. Define it " +
                    "inside builder.Services.AddAuthorization(...) for the operators of the installation.",
                    TraconPolicies.PlatformAdmin);
            }

            return Denied(
                "Acting on another tenant requires a platform administrator authorization policy, and this " +
                "server defines none.");
        }

        var result = await services
            .GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(httpContext.User, resource: null, policy)
            .ConfigureAwait(false);

        return result.Succeeded
            ? null
            : Denied($"Acting on another tenant requires the '{TraconPolicies.PlatformAdmin}' policy.");
    }

    private static ProblemHttpResult Denied(string detail)
        => TypedResults.Problem(
            title: "Platform authority required",
            detail: detail,
            statusCode: StatusCodes.Status403Forbidden);
}

/// <summary>Attaches <see cref="CrossTenantAuthority"/> to an endpoint.</summary>
internal static class CrossTenantAuthorityEndpointConventionBuilderExtensions
{
    /// <summary>
    /// Requires platform authority when the tenant in route parameter
    /// <paramref name="routeParameterName"/> is not the caller's own.
    /// </summary>
    /// <param name="builder">The endpoint builder.</param>
    /// <param name="routeParameterName">The route parameter that names the tenant.</param>
    /// <returns>The same builder, so calls can be chained.</returns>
    /// <remarks>
    /// <para>
    /// Runs as an endpoint filter, so it runs AFTER the group's
    /// <c>TraconEndpointFilter</c>: the API key and the static token are
    /// already recognized when it asks who the caller is.
    /// </para>
    /// <para>
    /// It also judges the segment itself, before the authority check and before the handler: a value outside the
    /// tenant alphabet answers <c>400</c> (see <see cref="TenantRouteValidation"/>). A route that names a
    /// tenant passes through this method, so no handler meets a value the stores would refuse.
    /// </para>
    /// </remarks>
    public static RouteHandlerBuilder RequirePlatformAuthorityForOtherTenant(
        this RouteHandlerBuilder builder,
        string routeParameterName)
    {
        builder.Add(endpoint => endpoint.Metadata.Add(new TenantRouteValidationMetadata(routeParameterName)));
        builder.ProducesProblem(StatusCodes.Status400BadRequest);

        // The refusal of a caller without platform authority is a ProblemDetails body on every host, so the document says so.
        builder.ProducesProblem(StatusCodes.Status403Forbidden);

        return builder.AddEndpointFilter(async (context, next) =>
        {
            var routeValue = context.HttpContext.Request.RouteValues[routeParameterName]?.ToString() ?? string.Empty;

            if (TenantRouteValidation.Check(routeValue) is { } invalid)
            {
                return invalid;
            }

            var denied = await CrossTenantAuthority
                .CheckAsync(context.HttpContext, HttpTenantContext.NormalizeRouteTenantId(routeValue))
                .ConfigureAwait(false);

            return denied ?? await next(context).ConfigureAwait(false);
        });
    }

    /// <summary>Requires platform authority: the endpoint acts on every tenant of the installation.</summary>
    /// <param name="builder">The endpoint builder.</param>
    /// <returns>The same builder, so calls can be chained.</returns>
    public static RouteHandlerBuilder RequirePlatformAuthority(this RouteHandlerBuilder builder)
    {
        // The refusal is a ProblemDetails body on every host, so the document says so.
        builder.ProducesProblem(StatusCodes.Status403Forbidden);

        return builder.AddEndpointFilter(async (context, next) =>
        {
            var denied = await CrossTenantAuthority.CheckAsync(context.HttpContext, targetTenantId: null).ConfigureAwait(false);

            return denied ?? await next(context).ConfigureAwait(false);
        });
    }
}
