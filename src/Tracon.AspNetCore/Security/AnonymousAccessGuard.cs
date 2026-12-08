using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Decides whether a request that presented no credential may pass on the
/// zero-configuration default.
/// </summary>
/// <remarks>
/// <para>
/// With no <see cref="TraconEndpointOptions.AuthToken"/> and no authorization
/// policy, an anonymous caller is treated as the local operator. That promise
/// holds only for a caller that is really on this machine and is not a browser
/// page of another site. Three holes followed from not checking it:
/// </para>
/// <list type="number">
/// <item><description>
/// <see cref="TraconEndpointOptions.AllowRemoteAccess"/> on, with no
/// authentication method, admitted every remote request with full rights.
/// </description></item>
/// <item><description>
/// A reverse proxy on the same machine made every forwarded request look
/// local (see <see cref="LoopbackGuard.IsLocalRequest"/>).
/// </description></item>
/// <item><description>
/// A page on another site reached the local API through DNS rebinding (its
/// own name in <c>Host</c>) or a cross-site request (its own <c>Origin</c>).
/// A WebSocket is not bound by CORS, so the voice socket was open to it too.
/// </description></item>
/// </list>
/// <para>
/// A request with a credential is not judged here: a page of another site
/// cannot present the token or the key. A configured authorization policy
/// decides for itself; a WebSocket it authenticates is still judged by
/// <see cref="SocketOriginGuard"/>, because a browser sends its cookie on a
/// socket from any page.
/// </para>
/// <para>
/// The three role policies loosen one thing and only when all three are registered: a REMOTE request whose caller the
/// host's authentication has already identified is not refused as anonymous. The identity is read from the request
/// (<c>User.Identity.IsAuthenticated</c>), not assumed from the registration, so a policy that lets everyone through
/// (<c>RequireAssertion(_ =&gt; true)</c>) or a route marked anonymous does not turn an anonymous caller into a known one.
/// A request from this machine is judged as before, <c>Host</c> and <c>Origin</c> included.
/// </para>
/// </remarks>
internal static class AnonymousAccessGuard
{
    /// <summary>Returns the rejection for an anonymous request, or <see langword="null"/> when it may pass.</summary>
    /// <param name="httpContext">The current request. It presented no credential, and no static token is configured.</param>
    /// <param name="authorizationPolicyConfigured">
    /// Whether <see cref="TraconEndpointOptions.RequireAuthorization"/> set a policy, read when the endpoints were mapped.
    /// </param>
    /// <param name="rolePoliciesRegistered">
    /// Whether all three role policies were registered when the endpoints were mapped. It lets an authenticated remote
    /// request through; it changes nothing for a request from this machine.
    /// </param>
    /// <returns>
    /// <c>401</c> for a remote request, <c>403</c> for a foreign host or origin,
    /// <see langword="null"/> otherwise.
    /// </returns>
    public static ProblemHttpResult? Check(HttpContext httpContext, bool authorizationPolicyConfigured, bool rolePoliciesRegistered = false)
    {
        if (authorizationPolicyConfigured)
        {
            return null;
        }

        if (!LoopbackGuard.IsLocalRequest(httpContext))
        {
            // Reached only with AllowRemoteAccess on: the loopback restriction
            // already refused a remote request while it is off.
            if (rolePoliciesRegistered && httpContext.User.Identity?.IsAuthenticated == true)
            {
                return null;
            }

            httpContext.Response.Headers.WWWAuthenticate = "Bearer";

            httpContext.RequestServices.GetService<ILoggerFactory>()?
                .CreateLogger(TraconEndpointFilter.LoggerCategory)
                .LogInformation(
                    "An anonymous remote request was refused: remote access is on, but no authentication method is " +
                    "configured, so an anonymous request is accepted only from this machine. Configure " +
                    $"{nameof(TraconEndpointOptions.AuthToken)} or {nameof(TraconEndpointOptions.RequireAuthorization)}, " +
                    "register the three role policies, or have the caller send an API key.");

            return TypedResults.Problem(
                title: "Authentication required",
                detail: "Authentication is required for remote requests.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (httpContext.Request.Host.HasValue && !LoopbackGuard.IsLoopbackHost(httpContext.Request.Host.Host))
        {
            return TypedResults.Problem(
                title: "Host not allowed",
                detail: "An anonymous request is accepted only for a loopback host name " +
                        "('localhost', '*.localhost', '127.0.0.1', '[::1]'). Another name that " +
                        "resolves to this machine is how a web page takes over a local service. " +
                        "Use a loopback name, or configure an authentication method.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (httpContext.Request.Headers.Origin.ToString() is { Length: > 0 } origin
            && !LoopbackGuard.IsLoopbackOrigin(origin))
        {
            return TypedResults.Problem(
                title: "Origin not allowed",
                detail: "An anonymous request from a web page is accepted only from a page served " +
                        "by this machine. Configure an authentication method to call the API " +
                        "from another origin.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
    }
}
