using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Opens and closes the application's own tenant scope (<see cref="IHostTenantScope"/>) around work Tracon does for a
/// tenant outside the application's own request flow (a request that targets another tenant, a streamed A2A turn, an MCP
/// tool call), so that the application's code failing in either step is logged and never reaches the client.
/// </summary>
/// <remarks>
/// <para>
/// Both methods are synchronous on purpose: a value the application writes to an <c>AsyncLocal</c> in
/// <see cref="IHostTenantScope.Begin"/> flows back to the caller of a synchronous method, and the caller is the body that
/// awaits the endpoint or the result.
/// </para>
/// <para>
/// A scope that cannot be closed is logged and changes nothing about the answer, as on the job worker: the work is done,
/// and turning its answer into a failure would tell the client a change it made did not happen.
/// </para>
/// </remarks>
internal static class HostTenantScopeGuard
{
    /// <summary>The log category of the bridge's failures; the message names the path.</summary>
    public const string LogCategory = "Tracon.HostTenantScope";

    /// <summary>The path name of a request that targets another tenant.</summary>
    public const string CrossTenantRequest = "a cross-tenant request";

    /// <summary>Gets the logger of the bridge.</summary>
    /// <param name="services">The request's services.</param>
    /// <returns>The logger, or <see langword="null"/> when logging is not registered.</returns>
    public static ILogger? Logger(IServiceProvider services)
        => services.GetService<ILoggerFactory>()?.CreateLogger(LogCategory);

    /// <summary>Opens the application's scope for <paramref name="tenantId"/>.</summary>
    /// <param name="hostScopes">The application's scope source; <see langword="null"/> opens nothing and succeeds.</param>
    /// <param name="tenantId">The canonical target tenant.</param>
    /// <param name="logger">The logger the failure is written to.</param>
    /// <param name="path">What the scope is opened for, as the log names it (<see cref="CrossTenantRequest"/>).</param>
    /// <param name="scope">The scope to close, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> when the application's code threw; the failure is logged.</returns>
    public static bool TryBegin(IHostTenantScope? hostScopes, string tenantId, ILogger? logger, string path, out IDisposable? scope)
    {
        scope = null;

        if (hostScopes is null)
        {
            return true;
        }

        try
        {
            scope = hostScopes.Begin(tenantId);

            return true;
        }
        catch (Exception exception)
        {
            // No token governs a synchronous Begin, so no exception here is a cancellation of ours: every one is the
            // application's failure to open its scope.
            logger?.LogError(exception, "The host tenant scope could not be opened for {Path}.", path);

            return false;
        }
    }

    /// <summary>Closes a scope the application opened; a failure is logged and not thrown.</summary>
    /// <param name="scope">The scope, or <see langword="null"/>.</param>
    /// <param name="logger">The logger the failure is written to.</param>
    /// <param name="path">What the scope was opened for, as the log names it.</param>
    public static void Dispose(IDisposable? scope, ILogger? logger, string path)
    {
        try
        {
            scope?.Dispose();
        }
        catch (Exception exception)
        {
            // No token governs a synchronous Dispose: every exception is the application's failure to close its scope.
            logger?.LogError(exception, "The host tenant scope could not be closed after {Path}.", path);
        }
    }

    /// <summary>The answer to a request whose application scope could not be opened.</summary>
    /// <returns>A <c>500</c> that names no part of the application's failure.</returns>
    public static ProblemHttpResult Failed()
        => TypedResults.Problem(
            title: "Cross-tenant access failed",
            detail: "The application's tenant scope could not be opened for the target tenant.",
            statusCode: StatusCodes.Status500InternalServerError);
}
