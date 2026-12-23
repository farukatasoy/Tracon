using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Endpoint filter that applies the loopback restriction and the bearer token check.
/// </summary>
/// <remarks>
/// <para>
/// The third layer, the authorization policy, does not belong to this filter; it binds
/// to the ASP.NET Core authorization pipeline with <c>RequireAuthorization</c> and runs
/// <em>before</em> this filter.
/// </para>
/// <para>
/// Rejection responses state the reason clearly but give no information about the
/// expected token.
/// </para>
/// <para>
/// The bearer token layer can now recognize TWO identity sources. First it
/// tries the fixed comparison against <see cref="TraconEndpointOptions.AuthToken"/>
/// (unchanged). If that does not match and an <c>IApiKeyStore</c> is registered, the
/// presented value is looked up in that store; when a valid, non-revoked and non-expired
/// key is found, the request continues with the tenant and the scopes of that key.
/// </para>
/// <para>
/// A value that is neither is the HOST's credential when the host's authentication has already identified the caller
/// (<c>User.Identity.IsAuthenticated</c>) and the value does not have the shape of a Tracon API key: a JWT the host's
/// bearer scheme read from the same header, or a header of another scheme. The request then goes on as if it had
/// presented no header, the way a request authenticated by a cookie does, and the host's policies, the role policies
/// and the tenant checks decide it. The store is not asked: no key can have that shape. An anonymous request with an
/// unknown value, and any request with a value shaped like a Tracon key that the store does not accept, are still
/// refused with <c>401</c>, so a key's narrower scopes never fall back to the caller's wider identity.
/// </para>
/// </remarks>
internal sealed class TraconEndpointFilter : IEndpointFilter
{
    /// <summary>The log category the operator reads the reason of a refusal under.</summary>
    internal const string LoggerCategory = "Tracon.Security";

    /// <summary>The last-used stamp is rewritten only after at least this interval.</summary>
    private static readonly TimeSpan LastUsedTouchInterval = TimeSpan.FromMinutes(1);

    private readonly bool _allowRemoteAccess;
    private readonly bool _requireLoopback;
    private readonly bool _requireBearerToken;
    private readonly string? _authToken;
    private readonly string? _staticAuthToken;
    private readonly bool _authorizationPolicyConfigured;
    private readonly bool _rolePoliciesRegistered;
    private readonly bool _allowTargetTenant;
    private readonly CrossTenantAccessMode _crossTenantAccess;

    /// <summary>Creates a filter from the settings.</summary>
    /// <param name="options">The access settings.</param>
    /// <param name="requireBearerToken">
    /// Whether the bearer token layer applies. <see langword="false"/> is passed for the
    /// static assets of the user interface: a browser cannot add an <c>Authorization</c>
    /// header to a <c>&lt;script src&gt;</c> request, so if this layer locked the shell,
    /// the user interface could never open and the user could not see a screen to enter
    /// the token in. The shell carries no data; the authorization policy layer still
    /// applies and every data endpoint stays fully protected.
    /// </param>
    /// <param name="requireLoopback">
    /// Whether the loopback restriction applies. <see langword="false"/> is passed for the
    /// static assets of the user interface: if the restriction applied to the shell, a
    /// non-loopback client could never download the JS bundle, <c>AccessGate</c> itself
    ///  could never run, and the user would be left with raw server JSON
    /// instead of the "Access denied" card. The shell carries no data; the real protection
    /// comes from the filter instances on the data endpoints, where this flag defaults to
    /// <see langword="true"/> — the shell only lets the user see the correct message when
    /// a probe request to those endpoints returns 403.
    /// </param>
    /// <param name="rolePolicies">
    /// The role policies of the group the filter guards, or <see langword="null"/> for a group that applies none. When
    /// all three are registered, the anonymous guard lets an authenticated remote request through (it has been through the
    /// policy of its route); it does not treat the registration as a general policy.
    /// </param>
    /// <param name="allowTargetTenant">
    /// Whether the group may act on another tenant named in <see cref="TraconEndpointOptions.TargetTenantHeaderName"/>.
    /// Only the management API passes <see langword="true"/>, and even there an OpenAI-compatible route refuses the
    /// header. Every other group refuses a header that names another tenant with <c>403</c>: ignoring it would run the
    /// request in a tenant the client did not ask for.
    /// </param>
    /// <exception cref="ArgumentNullException">When <paramref name="options"/> is <see langword="null"/>.</exception>
    public TraconEndpointFilter(
        TraconEndpointOptions options,
        bool requireBearerToken = true,
        bool requireLoopback = true,
        TraconRolePolicies? rolePolicies = null,
        bool allowTargetTenant = false)
    {
        ArgumentNullException.ThrowIfNull(options);

        // The settings are read at setup time. A change made after MapTracon must not
        // affect the running endpoints; access rules that loosen silently at run time are
        // unacceptable from a security standpoint.
        _allowRemoteAccess = options.AllowRemoteAccess;
        _requireLoopback = requireLoopback;
        _requireBearerToken = requireBearerToken;
        _authToken = requireBearerToken ? options.AuthToken : null;
        _staticAuthToken = options.AuthToken;
        _authorizationPolicyConfigured = options.AuthorizationPolicy is { Length: > 0 };
        _rolePoliciesRegistered = rolePolicies is { AllRegistered: true };
        _allowTargetTenant = allowTargetTenant;
        _crossTenantAccess = options.CrossTenantAccess;
    }

    /// <inheritdoc />
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        // Only a route marked for the OpenAI shape pays for the wrapper: every other route takes the path it always took.
        return OpenAIRefusalShape.Applies(context.HttpContext)
            ? InvokeInOpenAIShapeAsync(context, next)
            : InvokeCoreAsync(context, next);
    }

    /// <summary>
    /// Runs the filter on an OpenAI-compatible route and answers its own refusals in the OpenAI error shape.
    /// </summary>
    /// <remarks>
    /// The OpenAI-compatible routes answer every error as <c>{"error":{"message":…,"type":…}}</c>, which is what the OpenAI
    /// SDKs parse and what the published document lists. Every refusal this filter writes (a key that is unknown, expired or
    /// lacks the scope of the route, a tenant that is malformed or not allowed, a caller outside loopback) is a
    /// <c>ProblemDetails</c>, so on these routes it is converted here. Only a refusal is converted: a result that comes back
    /// after the request reached the endpoint is the endpoint's own and is returned as it is.
    /// </remarks>
    private async ValueTask<object?> InvokeInOpenAIShapeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var reachedEndpoint = false;

        var result = await InvokeCoreAsync(
            context,
            invocation =>
            {
                reachedEndpoint = true;

                return next(invocation);
            }).ConfigureAwait(false);

        return !reachedEndpoint && result is ProblemHttpResult refusal
            ? OpenAIRefusalShape.From(refusal)
            : result;
    }

    private async ValueTask<object?> InvokeCoreAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;

        if (_requireLoopback && !_allowRemoteAccess && !LoopbackGuard.IsLocalRequest(httpContext))
        {
            // The caller is told only that it is outside the allowed network; the settings that would open the
            // installation are the operator's business and go to the log.
            var logger = httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory);

            if (LoopbackGuard.HasForwardingHeader(httpContext.Request))
            {
                logger?.LogInformation(
                    "A request forwarded by a reverse proxy was refused: remote access is off. Behind a proxy, configure " +
                    "the ForwardedHeaders middleware, set TraconEndpointOptions.AllowRemoteAccess, and configure an " +
                    "authentication method (AuthToken or RequireAuthorization).");
            }
            else
            {
                logger?.LogInformation(
                    "A remote request was refused: remote access is off. Set TraconEndpointOptions.AllowRemoteAccess and " +
                    "configure an authentication method (AuthToken or RequireAuthorization) to allow it.");
            }

            return Results.Problem(
                title: "Remote access disabled",
                detail: "This endpoint is not reachable from your network location.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        var header = httpContext.Request.Headers.Authorization.ToString();

        if (header.Length == 0)
        {
            return await WithoutTraconCredentialAsync(httpContext, next, context).ConfigureAwait(false);
        }

        if (_authToken is { Length: > 0 } expected && BearerTokenValidator.IsValid(header, expected))
        {
            // A static bearer token is deliberately NOT enough for a mandatory
            // surface: it identifies the installation, not a caller, and it
            // carries no scope.
            if (RejectWhenApiKeyIsMandatory(httpContext) is { } rejectedStaticForMandatory)
            {
                return rejectedStaticForMandatory;
            }

            // The token sets no principal and no key record; without this mark a
            // later layer could not tell the installation's own identity from an
            // anonymous request (CrossTenantAuthority).
            StaticTokenRequestContext.Set(httpContext);

            return CheckTenant(httpContext) is { } rejectedStaticToken
                ? rejectedStaticToken
                : await Proceed(httpContext, next, context).ConfigureAwait(false);
        }

        if (!_requireBearerToken
            && _staticAuthToken is { Length: > 0 } configured
            && BearerTokenValidator.IsValid(header, configured))
        {
            // This endpoint group does NOT apply the bearer token layer, but the
            // presented value matches the static AuthToken of Tracon itself. That is
            // not an API key, the IApiKeyStore lookup would never find it, and it would
            // fall through to the general Unauthorized() below: a correct
            // token would return the same response as no token at all. The header is
            // treated neutrally, as if it were ABSENT — it neither rejects nor grants
            // extra rights; the endpoint's own logic is reached (for example a 404/400,
            // where one applies).
            if (RejectWhenApiKeyIsMandatory(httpContext) is { } rejectedGroupForMandatory)
            {
                return rejectedGroupForMandatory;
            }

            return CheckTenant(httpContext) is { } rejectedGroupToken
                ? rejectedGroupToken
                : await Proceed(httpContext, next, context).ConfigureAwait(false);
        }

        var candidate = BearerTokenValidator.TryExtractToken(header);

        // The host's own credential: its authentication already read the header (a JwtBearer scheme reads the same
        // Authorization header Tracon reads) and identified the caller. Only a value no Tracon key can be is handed over;
        // the static token was compared above.
        if (IsHostCredential(httpContext, BearerTokenValidator.TryExtractTokenAnyCase(header)))
        {
            return await WithoutTraconCredentialAsync(httpContext, next, context).ConfigureAwait(false);
        }

        if (candidate is not null && httpContext.RequestServices.GetService<IApiKeyStore>() is { } apiKeyStore)
        {
            var timeProvider = httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var record = await ApiKeyAuthenticator
                .AuthenticateAsync(apiKeyStore, candidate, timeProvider, httpContext.RequestAborted)
                .ConfigureAwait(false);

            if (record is not null)
            {
                // The key is proven, so the format comes next: a malformed header is the
                // client's mistake and is named as one, before it can be read as a
                // mismatch with the key's tenant.
                var malformed = CheckTenantValueFormat(httpContext);

                if (malformed is not null)
                {
                    return malformed;
                }

                var conflict = CheckTenantHeaderConflict(httpContext, record);

                if (conflict is not null)
                {
                    return conflict;
                }

                if (CheckKeyTenantAllowed(httpContext, record) is { } notAllowed)
                {
                    return notAllowed;
                }

                var scopeDenied = CheckScope(httpContext, record);

                if (scopeDenied is not null)
                {
                    return scopeDenied;
                }

                ApiKeyRequestContext.Set(httpContext, record);
                await TouchLastUsedIfStale(apiKeyStore, record, timeProvider, httpContext.RequestAborted)
                    .ConfigureAwait(false);

                return await Proceed(httpContext, next, context).ConfigureAwait(false);
            }
        }

        return Unauthorized(httpContext);
    }

    /// <summary>Decides a request that presented no credential of Tracon's own.</summary>
    /// <remarks>
    /// Two requests take this path: one with no <c>Authorization</c> header, and one whose header is the host's credential
    /// (<see cref="IsHostCredential"/>). Both are judged the same way, so a caller the host identified through a bearer
    /// token gets exactly the answer a caller it identified through a cookie gets.
    /// </remarks>
    private async ValueTask<object?> WithoutTraconCredentialAsync(
        HttpContext httpContext,
        EndpointFilterDelegate next,
        EndpointFilterInvocationContext context)
    {
        if (_authToken is { Length: > 0 })
        {
            return Unauthorized(httpContext);
        }

        // Neither a static token nor a header: today's behavior does not change
        // -- EXCEPT on a surface that declares an API key mandatory.
        if (RejectWhenApiKeyIsMandatory(httpContext) is { } rejectedMissingKey)
        {
            return rejectedMissingKey;
        }

        // The zero-surprise rule admits the anonymous caller as the local operator. Only on the
        // bearer-token groups: the UI shell and the inbound triggers never
        // promised loopback, the OAuth callback is bound by its state value
        // and a provider's form_post carries the provider's Origin, and the
        // voice socket checks its own subprotocol credential first.
        if (_requireBearerToken
            && AnonymousAccessGuard.Check(httpContext, _authorizationPolicyConfigured, _rolePoliciesRegistered) is { } rejectedAnonymous)
        {
            return rejectedAnonymous;
        }

        return CheckTenant(httpContext) is { } rejectedNoAuth
            ? rejectedNoAuth
            : await Proceed(httpContext, next, context).ConfigureAwait(false);
    }

    /// <summary>Tells whether the presented header is the host's credential rather than Tracon's.</summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="candidate">
    /// The value of a <c>Bearer</c> header whatever the case of the scheme name, or <see langword="null"/> for a header of
    /// another scheme or an empty value.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the host's authentication identified the caller and the value cannot be a Tracon API
    /// key. The static token has been compared before this is asked.
    /// </returns>
    /// <remarks>
    /// The identity is read from the request, as the anonymous guard reads it: an anonymous principal never makes a header
    /// the host's. A value with the shape of a Tracon key stays Tracon's even for an identified caller, so a revoked or
    /// mistyped key is refused instead of silently running with the caller's wider rights.
    /// </remarks>
    internal static bool IsHostCredential(HttpContext httpContext, string? candidate)
    {
        if (httpContext.User.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        if (candidate is null)
        {
            return true;
        }

        var identity = WireIdentity.Of(httpContext.RequestServices);

        if (ApiKeyGenerator.HasKeyShape(candidate, identity.EffectiveApiKeyPrefix))
        {
            return false;
        }

        foreach (var legacyPrefix in identity.LegacyApiKeyPrefixes)
        {
            if (ApiKeyGenerator.HasKeyShape(candidate, legacyPrefix))
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask<object?> Proceed(
        HttpContext httpContext,
        EndpointFilterDelegate next,
        EndpointFilterInvocationContext context)
    {
        // Carries the audit trail actor into the ambient context. AmbientAuditActorResolver
        // in Tracon.Core reads it through an AsyncLocal, so Core can answer the
        // "who did it" question without taking a dependency on ASP.NET Core.
        //
        // 🚨 An API-key request used to leave the actor EMPTY. Nothing assigns
        // HttpContext.User for those requests, so the resolver saw an anonymous
        // principal and every audit row written on behalf of a key recorded
        // "who did this" as null - while the key's id and name were sitting in
        // ApiKeyRequestContext the whole time.
        AuditActorContext.Current = httpContext.User?.Identity?.IsAuthenticated == true
            ? httpContext.User
            : ApiKeyRequestContext.Get(httpContext) is { } apiKey
                ? ApiKeyActor(apiKey)
                : httpContext.User;

        var target = await ResolveTargetTenantAsync(httpContext).ConfigureAwait(false);

        if (target.Refusal is { } refusal)
        {
            return refusal;
        }

        if (target.TenantId is not { } targetTenantId)
        {
            return await next(context).ConfigureAwait(false);
        }

        // 🚨 Opened HERE, in the body that awaits the endpoint, so the value flows into it; and opened again around the
        // result (TenantScopedResult), because a streamed answer is written after this method has returned.
        using (AmbientTenantScope.Begin(targetTenantId))
        {
            var services = httpContext.RequestServices;
            var tenantContext = services.GetRequiredService<ITenantContext>();

            // The application's own tenant scope (the current tenant of its framework) is opened for the target too, so the
            // host code a request reaches (a run gate, a tool, a run event sink) works in the tenant Tracon writes to.
            var hostScopes = services.GetService<IHostTenantScope>();

            // Without the bridge, an application that keeps its own tenant scope would run that code in the operator's own
            // tenant while Tracon records the work in the target: a write that crosses tenants. A read only reads Tracon's
            // stores, so it goes on.
            if (hostScopes is null && WritesThroughTheApplicationsTenant(httpContext, tenantContext))
            {
                return TargetTenantRefused(
                    "Cross-tenant write unavailable",
                    "This server cannot run a change in another tenant: the application keeps its own tenant scope and " +
                    "has no way to open it for the target tenant. Switch tenants read-only.");
            }

            var logger = HostTenantScopeGuard.Logger(services);

            // Opened in this body, before the tenant context is asked: the same order as the job worker's, so a tenant
            // context that reads the application's own scope (not only the ambient one) answers the target as well.
            if (!HostTenantScopeGuard.TryBegin(hostScopes, targetTenantId, logger, HostTenantScopeGuard.CrossTenantRequest, out var hostScope))
            {
                return HostTenantScopeGuard.Failed();
            }

            try
            {
                // A tenant context that reads neither scope would run the request in the caller's own tenant while the
                // caller believes it is in another one; a change made in ReadWrite would land in the wrong tenant. Refuse.
                if (!string.Equals(tenantContext.TenantId, targetTenantId, StringComparison.Ordinal))
                {
                    return TargetTenantRefused(
                        "Cross-tenant access unavailable",
                        "The application's tenant resolution does not follow the target tenant, so this request cannot " +
                        "act on another tenant.");
                }

                var result = await next(context).ConfigureAwait(false);

                return result is IResult inner ? new TenantScopedResult(inner, targetTenantId, hostScopes) : result;
            }
            finally
            {
                HostTenantScopeGuard.Dispose(hostScope, logger, HostTenantScopeGuard.CrossTenantRequest);
            }
        }
    }

    /// <summary>
    /// Says whether a request that targets another tenant would change it through code that reads the application's own
    /// tenant: a request that is not a read, in <see cref="CrossTenantAccessMode.ReadWrite"/>, with a tenant context the
    /// application bound itself.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="tenantContext">The registered tenant context.</param>
    /// <returns><see langword="true"/> when the request needs the application's tenant scope to be correct.</returns>
    /// <remarks>
    /// Tracon's own tenant resolution (<c>UseTenancy</c>) keeps no tenant scope outside <see cref="AmbientTenantScope"/>,
    /// so the ambient scope alone is the whole tenant there.
    /// </remarks>
    private bool WritesThroughTheApplicationsTenant(HttpContext httpContext, ITenantContext tenantContext)
        => _crossTenantAccess == CrossTenantAccessMode.ReadWrite
           && !HttpMethods.IsGet(httpContext.Request.Method)
           && !HttpMethods.IsHead(httpContext.Request.Method)
           && tenantContext is not HttpTenantContext;

    /// <summary>
    /// Judges the <see cref="TraconEndpointOptions.TargetTenantHeaderName"/> header of a request whose caller is known.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <returns>
    /// No tenant and no refusal when the request acts on the caller's own tenant; the canonical target tenant when it
    /// may act on another one; a refusal otherwise.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The order is fixed: the surface first (only the management API honours the header), then the format
    /// (<c>400</c>), then the caller's own tenant (no switch at all), then the mode and the separation of tenants, the
    /// allow list, the platform authority, and last the read-only rule. Every refusal is a <c>403</c> except the
    /// format.
    /// </para>
    /// <para>
    /// The value is never repeated in an answer or a log line: it is the client's text.
    /// </para>
    /// </remarks>
    private async ValueTask<TargetTenantDecision> ResolveTargetTenantAsync(HttpContext httpContext)
    {
        var headerName = WireIdentity.Of(httpContext.RequestServices).EffectiveTargetTenantHeaderName;
        var values = httpContext.Request.Headers[headerName];

        // No header, or one empty header, names no tenant: the same rule the tenant resolution header follows.
        if (values.Count == 0 || (values.Count == 1 && string.IsNullOrEmpty(values[0])))
        {
            return default;
        }

        var services = httpContext.RequestServices;
        var ownTenantId = services.GetRequiredService<ITenantContext>().TenantId;
        var single = values.Count == 1 && HttpTenantContext.IsValidTenantId(values[0])
            ? AmbientTenantScope.Normalize(values[0]!)
            : null;

        if (!_allowTargetTenant || OpenAIRefusalShape.Applies(httpContext))
        {
            return string.Equals(single, ownTenantId, StringComparison.Ordinal)
                ? default
                : new TargetTenantDecision(null, TargetTenantRefused(
                    "Cross-tenant access not available here",
                    $"The '{headerName}' header is honoured only on the management API. " +
                    "This surface runs in the caller's own tenant; remove the header."));
        }

        if (single is null)
        {
            return new TargetTenantDecision(null, TypedResults.Problem(
                title: "Target tenant header malformed",
                detail: $"The '{headerName}' header must be sent once, with one tenant " +
                        "id that matches ^[a-zA-Z0-9_.-]+$ and has at most 64 characters.",
                statusCode: StatusCodes.Status400BadRequest));
        }

        if (string.Equals(single, ownTenantId, StringComparison.Ordinal))
        {
            return default;
        }

        if (_crossTenantAccess == CrossTenantAccessMode.Off || !TenantSeparation.IsSeparated(services))
        {
            return new TargetTenantDecision(null, TargetTenantRefused(
                "Cross-tenant access disabled",
                _crossTenantAccess == CrossTenantAccessMode.Off
                    ? "Acting on another tenant is switched off for this installation."
                    : "This installation does not separate tenants, so there is no other tenant to act on."));
        }

        var tenancyOptions = services.GetService<IOptions<TraconTenancyOptions>>()?.Value;

        if (tenancyOptions is { AllowedTenants.Count: > 0 } && !HttpTenantContext.IsAllowed(single, tenancyOptions))
        {
            return new TargetTenantDecision(null, TargetTenantRefused(
                "Tenant rejected",
                "The target tenant is not on the allow list."));
        }

        if (await CrossTenantAuthority.CheckAsync(httpContext, single).ConfigureAwait(false) is { } denied)
        {
            return new TargetTenantDecision(null, denied);
        }

        if (_crossTenantAccess == CrossTenantAccessMode.ReadOnly
            && !HttpMethods.IsGet(httpContext.Request.Method)
            && !HttpMethods.IsHead(httpContext.Request.Method))
        {
            return new TargetTenantDecision(null, TargetTenantRefused(
                "Cross-tenant access is read-only",
                "This installation admits only GET and HEAD requests on another tenant."));
        }

        // The session management policy is evaluated lazily in the caller's own tenant only when a session endpoint asks.
        TargetTenantRequestContext.Set(httpContext, ownTenantId, single);

        return new TargetTenantDecision(single, null);
    }

    private static ProblemHttpResult TargetTenantRefused(string title, string detail)
        => TypedResults.Problem(title: title, detail: detail, statusCode: StatusCodes.Status403Forbidden);

    /// <summary>The outcome of <see cref="ResolveTargetTenantAsync"/>.</summary>
    /// <param name="TenantId">The canonical target tenant, or <see langword="null"/> for the caller's own.</param>
    /// <param name="Refusal">The refusal, or <see langword="null"/>.</param>
    private readonly record struct TargetTenantDecision(string? TenantId, ProblemHttpResult? Refusal);

    /// <summary>Builds the audit actor that stands for an API key.</summary>
    /// <remarks>
    /// The key's identifier is used, never its value or its hash. The name is
    /// carried as well so an operator reading the trail sees the label they gave
    /// the key rather than an opaque id.
    /// </remarks>
    private static ClaimsPrincipal ApiKeyActor(ApiKeyRecord record)
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, $"apikey:{record.Id}"),
                new Claim(ClaimTypes.Name, record.Name),
            ],
            authenticationType: "TraconApiKey"));

    /// <summary>
    /// Rejects a formally valid candidate tenant that is NOT on the allow list, while
    /// <see cref="TraconTenancyOptions.AllowedTenants"/> is populated.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without this check the <c>??</c> chain of <see cref="HttpTenantContext.TenantId"/>
    /// (<c>Resolve() ?? DefaultTenantId</c>) would SILENTLY drop a candidate that the allow
    /// list rejects down to the default tenant — exactly the case that the XML documentation
    /// of <see cref="TraconTenancyOptions.AllowedTenants"/> forbids ("a value that is not
    /// on the list does not fall back to the default tenant"). The candidate is therefore
    /// read and checked here, BEFORE the request reaches the endpoint, from the same source
    /// (claim or header — exactly the same precedence as
    /// <see cref="HttpTenantContext.Resolve"/>).
    /// </para>
    /// <para>
    /// When NO candidate is supplied at all (neither claim nor header), this check does not
    /// engage — falling back to the default tenant is the intended behavior in that case (the
    /// no-surprises rule: nothing changes until multi-tenancy is turned on). A candidate that is
    /// formally invalid does not engage it either, but it never gets here:
    /// <see cref="CheckTenantValueFormat"/> runs first and rejects it.
    /// </para>
    /// </remarks>
    private static ProblemHttpResult? CheckTenancyWhitelist(HttpContext httpContext)
    {
        var tenancyOptions = httpContext.RequestServices.GetService<IOptions<TraconTenancyOptions>>()?.Value;

        if (tenancyOptions is not { Enabled: true, AllowedTenants.Count: > 0 })
        {
            return null;
        }

        var candidate = HttpTenantContext.ReadCandidate(httpContext, tenancyOptions).Value;

        // 🚨 The same canonical form HttpTenantContext.Accept produces, through
        // the same helper. If the two surfaces folded letter case
        // differently, one of them would refuse a request the other admits.
        if (!HttpTenantContext.IsValidTenantId(candidate)
            || HttpTenantContext.IsAllowed(AmbientTenantScope.Normalize(candidate!), tenancyOptions))
        {
            return null;
        }

        return TypedResults.Problem(
            title: "Tenant rejected",
            detail: "The resolved tenant is not on the allow list. This request is NOT silently " +
                    "downgraded to the default tenant's data; it is rejected.",
            statusCode: StatusCodes.Status403Forbidden);
    }

    /// <summary>
    /// Runs both tenant value checks: the format first, then the allowlist.
    /// </summary>
    /// <remarks>
    /// The order matters. A value that is not a tenant id cannot be on the allowlist, and the allowlist
    /// check does not engage for it, so without the format check first a malformed value would reach the
    /// default tenant even when <see cref="TraconTenancyOptions.AllowedTenants"/> is set.
    /// </remarks>
    internal static ProblemHttpResult? CheckTenant(HttpContext httpContext)
        => CheckTenantValueFormat(httpContext) ?? CheckTenancyWhitelist(httpContext);

    /// <summary>
    /// Rejects a tenant value that is present and is not a well-formed tenant id, instead of letting
    /// <see cref="HttpTenantContext.TenantId"/> drop it to the default tenant.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only while tenancy is on and the value source is active, and only for a value that was SENT: no
    /// header, an empty header and a missing claim all stay the default tenant, as before. A malformed
    /// <strong>header</strong> is the client's mistake and answers <c>400</c>. A malformed
    /// <strong>claim</strong> is the identity provider's, which the client cannot correct, and answers
    /// <c>403</c>.
    /// </para>
    /// <para>
    /// The value is never put in the response: it is the client's text, and an echo of it would carry
    /// that text into logs and the interface (the reason <see cref="HttpTenantContext.IsValidTenantId"/>
    /// has a format at all). The header's NAME is configuration and may appear.
    /// </para>
    /// </remarks>
    internal static ProblemHttpResult? CheckTenantValueFormat(HttpContext httpContext)
    {
        var tenancyOptions = httpContext.RequestServices.GetService<IOptions<TraconTenancyOptions>>()?.Value;

        if (tenancyOptions is not { Enabled: true })
        {
            return null;
        }

        var candidate = HttpTenantContext.ReadCandidate(httpContext, tenancyOptions);

        if (!candidate.IsPresent || HttpTenantContext.IsValidTenantId(candidate.Value))
        {
            return null;
        }

        return candidate.Source == TenantCandidateSource.Claim
            ? TypedResults.Problem(
                title: "Tenant claim malformed",
                detail: "The tenant claim of the authenticated identity is not a valid tenant id. A tenant id " +
                        "matches ^[a-zA-Z0-9_.-]+$ and has at most 64 characters. The request is not " +
                        "downgraded to the default tenant; it is rejected.",
                statusCode: StatusCodes.Status403Forbidden)
            : TypedResults.Problem(
                title: "Tenant header malformed",
                detail: $"The '{tenancyOptions.HeaderName}' header is not a valid tenant id. A tenant id " +
                        "matches ^[a-zA-Z0-9_.-]+$ and has at most 64 characters. The request is not " +
                        "downgraded to the default tenant; it is rejected.",
                statusCode: StatusCodes.Status400BadRequest);
    }

    private static ProblemHttpResult Unauthorized(HttpContext httpContext)
    {
        httpContext.Response.Headers.WWWAuthenticate = "Bearer";

        return TypedResults.Problem(
            title: "Authentication failed",
            detail: "A valid 'Authorization: Bearer <token>' header is required.",
            statusCode: StatusCodes.Status401Unauthorized);
    }

    /// <summary>
    /// Rejects an API key whose tenant is not on <see cref="TraconTenancyOptions.AllowedTenants"/>
    /// while that list is populated.
    /// </summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="record">The key the request proved.</param>
    /// <returns>The <c>403</c>; <see langword="null"/> when the key's tenant may use the installation.</returns>
    /// <remarks>
    /// The list says which tenants may use the installation, and a tenant taken off it must
    /// stop at once. A key names its tenant as surely as a header or a claim does, and a
    /// key issued while the tenant was on the list outlives the change, so it is judged
    /// here with the same rule and the same canonical form as the other two.
    /// </remarks>
    internal static ProblemHttpResult? CheckKeyTenantAllowed(HttpContext httpContext, ApiKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(record);

        var tenancyOptions = httpContext.RequestServices.GetService<IOptions<TraconTenancyOptions>>()?.Value;

        if (tenancyOptions is not { Enabled: true, AllowedTenants.Count: > 0 }
            || HttpTenantContext.IsAllowed(AmbientTenantScope.Normalize(record.TenantId), tenancyOptions))
        {
            return null;
        }

        return TypedResults.Problem(
            title: "Tenant rejected",
            detail: "The tenant this API key is bound to is not on the allow list.",
            statusCode: StatusCodes.Status403Forbidden);
    }

    /// <summary>
    /// Rejects the request when the <c>X-Tracon-Tenant</c> header names a tenant that
    /// differs from the tenant of the API key.
    /// </summary>
    /// <remarks>
    /// The header CANNOT override the key. If it could, the tenant binding
    /// of the key would mean nothing. Both sides are compared in their
    /// canonical form: letter case never distinguishes two tenants, and the
    /// key's tenant is folded the same way when <c>HttpTenantContext</c>
    /// resolves it.
    /// </remarks>
    internal static ProblemHttpResult? CheckTenantHeaderConflict(HttpContext httpContext, ApiKeyRecord record)
    {
        var tenancyOptions = httpContext.RequestServices.GetService<IOptions<TraconTenancyOptions>>()?.Value;

        if (tenancyOptions is not { AllowHeaderResolution: true })
        {
            return null;
        }

        var declared = httpContext.Request.Headers[tenancyOptions.HeaderName].ToString();

        if (declared.Length == 0)
        {
            return null;
        }

        // A header that is not a tenant identifier (blank, or a character outside the alphabet) names no tenant and
        // cannot be folded; it stays a mismatch. The format check has already answered 400 for such a header, so this
        // only keeps the comparison from throwing if the order of the checks ever changes.
        if (AmbientTenantScope.TryNormalize(declared, out var canonicalDeclared)
            && string.Equals(
                canonicalDeclared,
                AmbientTenantScope.Normalize(record.TenantId),
                StringComparison.Ordinal))
        {
            return null;
        }

        return TypedResults.Problem(
            title: "Tenant mismatch",
            detail: $"The '{tenancyOptions.HeaderName}' header CANNOT override the tenant the API " +
                    "key is bound to. Remove the header or give a value matching the key's tenant.",
            statusCode: StatusCodes.Status403Forbidden);
    }

    /// <summary>
    /// Rejects the request when the called endpoint requires a scope that the key does not
    /// carry.
    /// </summary>
    /// <summary>
    /// Rejects a request that presented no API key on an endpoint that declares
    /// one mandatory, once the surface is reachable beyond loopback.
    /// </summary>
    /// <remarks>
    /// Scoped to <c>AllowRemoteAccess</c> on purpose, and to exactly the same
    /// condition <c>ExternalSurfaceGuard.EnsureRemoteAccessNotCombined</c> uses.
    /// On loopback the installation is already limited to the local machine and
    /// the zero-configuration default stays intact; the moment the surface is
    /// published, the key the startup guard demanded has to actually be presented.
    /// </remarks>
    private ProblemHttpResult? RejectWhenApiKeyIsMandatory(HttpContext httpContext)
    {
        if (!_allowRemoteAccess)
        {
            return null;
        }

        var requirement = httpContext.GetEndpoint()?.Metadata.GetMetadata<ApiKeyScopeRequirement>();

        if (requirement is not { Mandatory: true })
        {
            return null;
        }

        return TypedResults.Problem(
            title: "API key required",
            detail: $"This surface is published beyond loopback and can only be called with an API key " +
                    $"carrying the '{requirement.Scope}' scope. Create one through 'POST /api/api-keys' " +
                    "and send it as 'Authorization: Bearer <key>'.",
            statusCode: StatusCodes.Status401Unauthorized);
    }

    /// <summary>
    /// Rejects an API key that lacks the scope the matched endpoint declares.
    /// </summary>
    /// <remarks>
    /// Internal because the voice socket authenticates its key by hand (the
    /// credential travels in the subprotocol) and must judge the scope with this
    /// same function, reading the same endpoint metadata.
    /// </remarks>
    internal static ProblemHttpResult? CheckScope(HttpContext httpContext, ApiKeyRecord record)
    {
        var requirement = httpContext.GetEndpoint()?.Metadata.GetMetadata<ApiKeyScopeRequirement>();

        if (requirement is null || requirement.IsMetBy(record.Scopes))
        {
            return null;
        }

        return TypedResults.Problem(
            title: "Insufficient scope",
            detail: requirement.AlsoAccepted.Count == 0
                ? $"This endpoint requires the '{requirement.Scope}' scope; the key does not carry it."
                : $"This endpoint requires the {requirement.Describe()} scope; the key carries neither.",
            statusCode: StatusCodes.Status403Forbidden);
    }

    /// <summary>
    /// Updates the last-used stamp only when it is old enough.
    /// </summary>
    /// <remarks>
    /// Writing on every request would add an unnecessary <c>UPDATE</c> to the hot read path.
    /// </remarks>
    private static ValueTask TouchLastUsedIfStale(
        IApiKeyStore store,
        ApiKeyRecord record,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        if (record.LastUsedAt is { } lastUsedAt && now - lastUsedAt < LastUsedTouchInterval)
        {
            return default;
        }

        return store.TouchLastUsedAsync(record.Id, now, cancellationToken);
    }
}
