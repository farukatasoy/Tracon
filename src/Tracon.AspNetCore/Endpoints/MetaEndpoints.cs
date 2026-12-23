using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Discovery endpoint that requires no authentication.
/// </summary>
/// <remarks>
/// Every caller learns the prefix, the authentication method and its own role levels. Only a caller the data endpoints
/// would admit (<see cref="MetaCallerIdentity"/>) also learns the build version and the store implementations.
/// </remarks>
internal static class MetaEndpoints
{
    /// <summary>Maps the meta endpoint.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="options">The access settings.</param>
    /// <param name="prefix">The path prefix the endpoints are mapped under.</param>
    /// <param name="roles">The resolved role policies.</param>
    public static void Map(IEndpointRouteBuilder builder, TraconEndpointOptions options, string prefix, TraconRolePolicies roles)
    {
        var identity = new MetaCallerIdentity(options, roles);

        // Read once, like the identity above: the answer must not change with a setting changed after mapping.
        var authentication = new TraconAuthenticationMeta
        {
            AllowRemoteAccess = options.AllowRemoteAccess,
            RequiresBearerToken = !string.IsNullOrEmpty(options.AuthToken),
            RequiresAuthorizationPolicy = !string.IsNullOrEmpty(options.AuthorizationPolicy),
        };

        builder.MapGet("/api/meta", async Task<Ok<TraconMetaResponse>> (
                IAgentDefinitionStore definitions,
                IRunStore runs,
                ISessionStore sessions,
                IJobStore jobs,
                IOptionsMonitor<TraconSchedulingOptions> scheduling,
                HttpContext httpContext,
                [FromServices] IAuthorizationService? authorizationService) =>
            {
                var caller = await identity.IdentifyAsync(httpContext).ConfigureAwait(false);
                var known = caller is not null;

                return TypedResults.Ok(new TraconMetaResponse
                {
                    Version = known ? Version : null,
                    Prefix = prefix,
                    Authentication = authentication,
                    Storage = known ? DescribeStorage(definitions, runs, sessions, jobs, scheduling.CurrentValue) : null,
                    Roles = await ResolveRolesAsync(authorizationService, httpContext, roles, caller).ConfigureAwait(false),
                    Protocol = known ? DescribeProtocol(WireIdentity.Of(httpContext.RequestServices)) : null,
                });
            })
            // The meta endpoint is always open. Even if the consumer has a general
            // fallback policy, the UI must be able to learn which authentication method
            // to use. AllowAnonymous does NOT disable the authentication pipeline; if the
            // request carries a valid identity, httpContext.User is still populated and
            // the role fields reflect the actual authorization.
            .AllowAnonymous()
            .WithName("TraconMeta")
            .WithTags("Tracon", "Meta")
            .WithSummary("Reports the authentication method and role authorizations; to a known caller also the version, active stores and protocol names.")
            .WithDescription(
                "Requires no authentication. Contains no secret, tenant data, or agent information. `version`, " +
                "`storage` and `protocol` are `null` unless the caller would be admitted by the other endpoints: a valid bearer token " +
                "or API key, a caller the authorization policy accepts, or the anonymous local operator. Turn the " +
                "endpoint off with `MapMetaEndpoint = false` when no user interface uses it.");
    }

    /// <summary>Describes the header and sub-protocol names the console needs.</summary>
    private static TraconProtocolMeta DescribeProtocol(TraconIdentityOptions identity)
        => new()
        {
            TargetTenantHeader = identity.EffectiveTargetTenantHeaderName,
            VoiceSubProtocol = identity.EffectiveVoiceSubProtocol,
            VoiceTokenSubProtocolPrefix = identity.EffectiveVoiceTokenSubProtocolPrefix,
            UnresolvedConversationsHeader = identity.EffectiveUnresolvedConversationsHeaderName,
        };

    /// <summary>Describes the active storage implementations.</summary>
    /// <remarks>
    /// Audit trail decorators (Auditing*Store) are transparent here: which storage implementation is registered is
    /// reported using the name of the real implementation it wraps, not the decorator. Both the unwrapping and the
    /// persistence judgement come from <c>StorePersistence</c>, the same source the startup warning
    /// (<c>NonPersistentStorageWarningService</c>) reads, so a store added later cannot make this endpoint and that
    /// warning disagree.
    /// </remarks>
    private static TraconStorageMeta DescribeStorage(
        IAgentDefinitionStore definitions,
        IRunStore runs,
        ISessionStore sessions,
        IJobStore jobs,
        TraconSchedulingOptions scheduling)
        => new()
        {
            Persistent = StorePersistence.IsPersistent(definitions, runs, sessions),
            AgentDefinitionStore = StorePersistence.Unwrap(definitions).GetType().Name,
            RunStore = StorePersistence.Unwrap(runs).GetType().Name,
            SessionStore = StorePersistence.Unwrap(sessions).GetType().Name,
            JobStore = jobs.GetType().Name,
            JobWorkerEnabled = scheduling.Enabled && scheduling.RunWorker,
        };

    /// <summary>
    /// Resolves whether the current user satisfies each role policy.
    /// </summary>
    /// <remarks>
    /// If a policy is not registered (the field inside <paramref name="roles"/> is
    /// <see langword="null"/>), the corresponding value returns <see langword="true"/>:
    /// there is no role restriction, and the corresponding endpoint group only goes
    /// through the existing three-layer protection.
    /// </remarks>
    private static async Task<TraconRoleMeta> ResolveRolesAsync(
        IAuthorizationService? authorizationService,
        HttpContext httpContext,
        TraconRolePolicies roles,
        MetaCaller? caller)
    {
        var user = httpContext.User;

        try
        {
            var canAdminister = await SatisfiesAsync(authorizationService, user, roles.Admin).ConfigureAwait(false);

            return new()
            {
                CanRead = await SatisfiesAsync(authorizationService, user, roles.Reader).ConfigureAwait(false),
                CanOperate = await SatisfiesAsync(authorizationService, user, roles.Operator).ConfigureAwait(false),
                CanAdminister = canAdminister,
                CanAdministerPlatform = canAdminister
                    && caller is { } known
                    && await HoldsPlatformAuthorityAsync(httpContext, known).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A failing authorization service grants nothing: the interface hides what it cannot confirm, and the server
            // still decides every request on its own.
            httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger(MetaCallerIdentity.LoggerCategory)
                .LogWarning(exception, "The role policies could not be evaluated for the meta endpoint; no role is reported.");

            return new() { CanRead = false, CanOperate = false, CanAdminister = false, CanAdministerPlatform = false };
        }
    }

    /// <summary>
    /// Applies the rule of the installation-wide routes to a known caller: the answer the tenant routes would give. A
    /// failing check grants nothing and leaves the role levels as they are.
    /// </summary>
    private static async Task<bool> HoldsPlatformAuthorityAsync(HttpContext httpContext, MetaCaller caller)
    {
        try
        {
            return await CrossTenantAuthority
                .CheckCallerAsync(httpContext, targetTenantId: null, caller.ApiKey, caller.StaticToken, logMissingPolicy: false)
                .ConfigureAwait(false) is null;
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger(MetaCallerIdentity.LoggerCategory)
                .LogWarning(exception, "Platform authority could not be evaluated for the meta endpoint; none is reported.");

            return false;
        }
    }

    private static async Task<bool> SatisfiesAsync(
        IAuthorizationService? authorizationService,
        ClaimsPrincipal user,
        string? policyName)
    {
        if (policyName is null)
        {
            return true;
        }

        if (authorizationService is null)
        {
            return false;
        }

        var result = await authorizationService.AuthorizeAsync(user, policyName).ConfigureAwait(false);
        return result.Succeeded;
    }

    /// <summary>
    /// The running assembly's version. MinVer writes this as
    /// <c>AssemblyInformationalVersion</c>; the source control hash (<c>+sha</c>) is dropped.
    /// </summary>
    private static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var informational = typeof(MetaEndpoints).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (string.IsNullOrEmpty(informational))
        {
            return typeof(MetaEndpoints).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);

        return plus < 0 ? informational : informational[..plus];
    }
}
