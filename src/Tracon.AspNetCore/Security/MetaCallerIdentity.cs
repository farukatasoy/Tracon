using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>A caller of the discovery endpoint the data endpoints would admit, and the Tracon credential it presented.</summary>
/// <param name="ApiKey">The API key that authenticated the request; <see langword="null"/> without one.</param>
/// <param name="StaticToken">Whether the static token authenticated the request.</param>
internal readonly record struct MetaCaller(ApiKeyRecord? ApiKey, bool StaticToken);

/// <summary>
/// Decides whether the caller of the discovery endpoint would be let through by the data endpoints.
/// </summary>
/// <remarks>
/// <para>
/// The discovery endpoint answers every caller, because the user interface must learn the authentication method before
/// it can sign in. The build version and the store implementations it can also report are installation detail: an
/// anonymous caller from the network can match an exact version against published advisories and learn which database
/// sits behind the installation. They are therefore given only to a caller the data endpoints would admit.
/// </para>
/// <para>
/// The judgement follows the layers of <see cref="TraconEndpointFilter"/> and uses its helpers, so the two cannot drift
/// apart: the loopback restriction, then the authorization policy (which a bearer value can never bypass), then the static
/// token or an API key, then, with neither configured, the host's own identity or the anonymous local operator
/// (<see cref="AnonymousAccessGuard"/>). Nothing here refuses the request; an unknown caller gets the narrow answer.
/// </para>
/// <para>
/// A failing key store or authorization service fails closed: the caller is treated as unknown and a warning is logged.
/// Cancellation of the request is not a failure and is not swallowed.
/// </para>
/// </remarks>
internal sealed class MetaCallerIdentity
{
    /// <summary>The log category of a failed judgement.</summary>
    internal const string LoggerCategory = "Tracon.MetaEndpoints";

    private readonly bool _allowRemoteAccess;
    private readonly string? _authToken;
    private readonly string? _authorizationPolicy;
    private readonly bool _rolePoliciesRegistered;

    /// <summary>Captures the access settings when the endpoints are mapped.</summary>
    /// <param name="options">The access settings.</param>
    /// <param name="roles">The resolved role policies.</param>
    /// <remarks>
    /// The settings are read once, as <see cref="TraconEndpointFilter"/> reads them: a change made after the endpoints
    /// were mapped must not loosen the judgement at run time.
    /// </remarks>
    public MetaCallerIdentity(TraconEndpointOptions options, TraconRolePolicies roles)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(roles);

        _allowRemoteAccess = options.AllowRemoteAccess;
        _authToken = options.AuthToken is { Length: > 0 } token ? token : null;
        _authorizationPolicy = options.AuthorizationPolicy is { Length: > 0 } policy ? policy : null;
        _rolePoliciesRegistered = roles.AllRegistered;
    }

    /// <summary>Identifies the caller of <paramref name="httpContext"/> when the data endpoints would admit it.</summary>
    /// <param name="httpContext">The request.</param>
    /// <returns>The known caller; <see langword="null"/> for any other caller, and when a check failed.</returns>
    /// <exception cref="OperationCanceledException">When the request was aborted.</exception>
    public async ValueTask<MetaCaller?> IdentifyAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        try
        {
            var caller = await JudgeAsync(httpContext).ConfigureAwait(false);

            // A key was judged with its own tenant. Every other caller is refused by the data endpoints when its claim or
            // header names a tenant that is malformed or not on the allow list, whatever its policies grant.
            return caller is { ApiKey: null } && TraconEndpointFilter.CheckTenant(httpContext) is not null
                ? null
                : caller;
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger(LoggerCategory)
                .LogWarning(
                    exception,
                    "The caller of the meta endpoint could not be identified, so the version and the store names were " +
                    "left out of the answer.");

            return null;
        }
    }

    private async ValueTask<MetaCaller?> JudgeAsync(HttpContext httpContext)
    {
        // The data endpoints refuse a remote caller outright while remote access is off.
        if (!_allowRemoteAccess && !LoopbackGuard.IsLocalRequest(httpContext))
        {
            return null;
        }

        // The policy runs before the bearer layer on every data endpoint; a token or a key never stands in for it.
        if (_authorizationPolicy is not null)
        {
            // As the authorization middleware does on a data endpoint: the policy's own authentication schemes
            // authenticate the request first, then the policy is evaluated. The discovery endpoint is anonymous, so the
            // middleware did neither for it.
            var services = httpContext.RequestServices;

            if (services.GetService<IAuthorizationPolicyProvider>() is not { } policies
                || services.GetService<IPolicyEvaluator>() is not { } evaluator
                || await policies.GetPolicyAsync(_authorizationPolicy).ConfigureAwait(false) is not { } policy)
            {
                return null;
            }

            var authentication = await evaluator.AuthenticateAsync(policy, httpContext).ConfigureAwait(false);
            var decision = await evaluator
                .AuthorizeAsync(policy, authentication, httpContext, resource: httpContext)
                .ConfigureAwait(false);

            if (!decision.Succeeded)
            {
                return null;
            }
        }

        var header = httpContext.Request.Headers.Authorization.ToString();

        if (header.Length > 0)
        {
            if (_authToken is not null && BearerTokenValidator.IsValid(header, _authToken))
            {
                return new MetaCaller(ApiKey: null, StaticToken: true);
            }

            // The host's own credential (a JWT its scheme read from the same header) is treated as no header, as the
            // filter treats it; a value shaped like a key stays a key and must be one, also beside a policy: the key's
            // scopes, not the principal's rights, then decide what the routes allow.
            var anyCase = BearerTokenValidator.TryExtractTokenAnyCase(header);

            if (!TraconEndpointFilter.IsHostCredential(httpContext, anyCase))
            {
                return await IdentifyApiKeyAsync(httpContext, header).ConfigureAwait(false) is { } record
                    ? new MetaCaller(record, StaticToken: false)
                    : null;
            }

            // Judged below exactly like a request with no header, as the filter judges it.
        }

        if (_authToken is not null)
        {
            return null;
        }

        var withoutCredential = new MetaCaller(ApiKey: null, StaticToken: false);

        if (_authorizationPolicy is not null)
        {
            return withoutCredential;
        }

        // No credential and no authentication method: the anonymous guard decides. A remote request is checked here
        // without calling the guard, which marks the response for its own refusal.
        if (!LoopbackGuard.IsLocalRequest(httpContext))
        {
            return _rolePoliciesRegistered && httpContext.User.Identity?.IsAuthenticated == true ? withoutCredential : null;
        }

        return AnonymousAccessGuard.Check(httpContext, authorizationPolicyConfigured: false, _rolePoliciesRegistered) is null
            ? withoutCredential
            : null;
    }

    private static async ValueTask<ApiKeyRecord?> IdentifyApiKeyAsync(HttpContext httpContext, string header)
    {
        if (BearerTokenValidator.TryExtractToken(header) is not { } candidate
            || httpContext.RequestServices.GetService<IApiKeyStore>() is not { } store)
        {
            return null;
        }

        var timeProvider = httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var record = await ApiKeyAuthenticator
            .AuthenticateAsync(store, candidate, timeProvider, httpContext.RequestAborted)
            .ConfigureAwait(false);

        // The same tenant checks the filter applies to a proven key: a malformed tenant value, a header that contradicts
        // the key's tenant, and a key whose tenant was taken off the allow list.
        return record is not null
               && TraconEndpointFilter.CheckTenantValueFormat(httpContext) is null
               && TraconEndpointFilter.CheckTenantHeaderConflict(httpContext, record) is null
               && TraconEndpointFilter.CheckKeyTenantAllowed(httpContext, record) is null
            ? record
            : null;
    }
}
