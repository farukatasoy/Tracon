using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Opens and closes the application's own tenant scope (<see cref="IHostTenantScope"/>) around a request that targets
/// another tenant, so that the application's code failing in either step is logged and never reaches the client.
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
    /// <summary>The log category of the bridge's failures.</summary>
    public const string LogCategory = "Tracon.CrossTenantAccess";

    /// <summary>Gets the logger of the bridge.</summary>
    /// <param name="services">The request's services.</param>
    /// <returns>The logger, or <see langword="null"/> when logging is not registered.</returns>
    public static ILogger? Logger(IServiceProvider services)
        => services.GetService<ILoggerFactory>()?.CreateLogger(LogCategory);

    /// <summary>Opens the application's scope for <paramref name="tenantId"/>.</summary>
    /// <param name="hostScopes">The application's scope source; <see langword="null"/> opens nothing and succeeds.</param>
    /// <param name="tenantId">The canonical target tenant.</param>
    /// <param name="logger">The logger the failure is written to.</param>
    /// <param name="scope">The scope to close, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> when the application's code threw; the failure is logged.</returns>
    public static bool TryBegin(IHostTenantScope? hostScopes, string tenantId, ILogger? logger, out IDisposable? scope)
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
            logger?.LogError(exception, "The host tenant scope could not be opened for a cross-tenant request.");

            return false;
        }
    }

    /// <summary>Closes a scope the application opened; a failure is logged and not thrown.</summary>
    /// <param name="scope">The scope, or <see langword="null"/>.</param>
    /// <param name="logger">The logger the failure is written to.</param>
    public static void Dispose(IDisposable? scope, ILogger? logger)
    {
        try
        {
            scope?.Dispose();
        }
        catch (Exception exception)
        {
            // No token governs a synchronous Dispose: every exception is the application's failure to close its scope.
            logger?.LogError(exception, "The host tenant scope could not be closed after a cross-tenant request.");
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
