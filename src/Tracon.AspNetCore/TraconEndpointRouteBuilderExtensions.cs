using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Extensions that connect Tracon's HTTP surface to the application.
/// </summary>
public static class TraconEndpointRouteBuilderExtensions
{
    /// <summary>Default path prefix.</summary>
    public const string DefaultPrefix = "/tracon";

    /// <summary>
    /// Connects the Tracon management API and the OpenAI-compatible run
    /// endpoints.
    /// </summary>
    /// <param name="endpoints">
    /// The application itself (a <c>WebApplication</c> or any <see cref="IApplicationBuilder"/>), not a route group.
    /// </param>
    /// <param name="prefix">Path prefix. Default is <c>/tracon</c>.</param>
    /// <param name="configure">Hook that mutates access and streaming settings.</param>
    /// <returns>
    /// The convention builder for the protected endpoints. Every convention
    /// added <strong>only</strong> applies to the protected endpoints.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="prefix"/> is empty, or <paramref name="endpoints"/> is not an
    /// <see cref="IApplicationBuilder"/> (a <c>MapGroup(...)</c> result or the builder passed to <c>UseEndpoints</c>).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <c>AddTracon()</c> has not been called.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Endpoints fall into two groups. <c>{prefix}/api/meta</c> is reachable
    /// without authentication; it is needed for the UI to learn which
    /// authentication method to use and returns no sensitive data. Every other
    /// endpoint passes through the three-layer protection.
    /// </para>
    /// <para>
    /// Call it on the application, and pass the path as <paramref name="prefix"/> to mount it under one. The surface
    /// is more than routes: the request body limit, the <c>Idempotency-Key</c> buffering, the CORS answer, the
    /// mapping of a malformed body and of an unreachable store to their problem replies, and the WebSocket
    /// middleware are added to the application's pipeline, which a route group cannot hold. On a group the
    /// endpoints would still answer, without those, and every request with an <c>Idempotency-Key</c> would fail
    /// with <c>400</c>; the call is refused instead.
    /// </para>
    /// <para>
    /// The returned builder represents <strong>only the protected group</strong>.
    /// This is deliberate: if the meta endpoint were also locked when the
    /// caller writes <c>MapTracon(...).RequireAuthorization()</c>, the UI
    /// could never learn the authentication method and could never open a
    /// session.
    /// </para>
    /// <example>
    /// <code>
    /// app.MapTracon("/tracon", options =>
    /// {
    ///     options.RequireAuthorization("TraconAdmin");
    /// });
    /// </code>
    /// </example>
    /// </remarks>
    public static IEndpointConventionBuilder MapTracon(
        this IEndpointRouteBuilder endpoints,
        string prefix = DefaultPrefix,
        Action<TraconEndpointOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        if (endpoints is not IApplicationBuilder app)
        {
            throw new ArgumentException(
                "MapTracon must be called on the application itself (for example app.MapTracon(\"/tracon\")), not on " +
                "a route group or inside UseEndpoints(...). It adds middleware to the application pipeline (request " +
                "body limit, Idempotency-Key buffering, CORS, problem mapping, WebSockets); a route group has no " +
                "pipeline, so its endpoints would run without them. To mount Tracon under a path, pass the path as " +
                "the prefix argument.",
                nameof(endpoints));
        }

        var options = new TraconEndpointOptions();
        configure?.Invoke(options);

        var services = endpoints.ServiceProvider;

        if (services.GetService<IAgentCatalog>() is null)
        {
            throw new InvalidOperationException(
                "Tracon services are not registered. Call builder.AddTracon() " +
                "(or services.AddTracon()) before calling MapTracon().");
        }

        var normalizedPrefix = '/' + prefix.Trim('/');

        // Registration status of the role policies is resolved once. If a
        // policy is not registered the corresponding field is null and
        // RequireRole adds nothing — the endpoint only passes through the
        // three-layer protection (legacy behavior).
        var roles = TraconRolePolicies.Resolve(services, options);

        // The same answer is a production decision (UnregisteredRolePolicies). It is known
        // only here, after Build(), so it joins the profile checks the container registered instead of
        // being asked a second time. Nothing reads it unless the host called RequireProductionProfile.
        services.GetService<LateProductionProfileChecks>()?.Add(new RolePolicyProfileCheck(roles));

        // And whether an anonymous caller is still the local operator: the endpoint options exist only here.
        services.GetService<LateProductionProfileChecks>()?.Add(new UnauthenticatedLocalOperatorProfileCheck(options));

        // Meta group: no authentication, no filter. What it tells an unknown caller is narrowed inside the endpoint.
        services.GetService<IOptions<TraconTenancyOptions>>()?.Value.ApplyIdentity(WireIdentity.Of(services));

        if (options.MapMetaEndpoint)
        {
            var metaGroup = endpoints.MapGroup(normalizedPrefix).WithTags("Tracon");
            MetaEndpoints.Map(metaGroup, options, normalizedPrefix, roles);
        }

        // CORS. Off by default (AllowedOrigins is empty); added
        // before the idempotency/JSON-binding middleware below so a preflight
        // OPTIONS request (which never reaches a route handler) still gets a
        // CORS response.
        TraconCorsMiddleware.Map(endpoints, options, normalizedPrefix);

        // A JSON body longer than MaxJsonBodyBytes is refused with 413 before any reader holds it. 🚨 It is registered
        // BEFORE the idempotency buffering below, so the buffer wraps the counting stream and not the other way round:
        // the counting stream cannot seek, and the idempotency filter rewinds the body it read only when it can. Wrapped
        // the wrong way round, every request that carried an Idempotency-Key reached its endpoint with an empty body.
        app.Use(RequestBodyLimitMiddleware.InvokeAsync);

        // Idempotency-Key support. Because the body can be consumed
        // BEFORE the filter's InvokeAsync (by minimal API's automatic binding
        // on some endpoints), reading the raw bytes afterward is only possible
        // if they were buffered BEFOREHAND. For a request that does NOT carry
        // the header, this middleware does nothing (no silent cost). Nor does it for a body the filter will not read.
        app.Use(static (httpContext, next) =>
        {
            if (httpContext.Request.Headers.ContainsKey(IdempotencyFilter.HeaderName)
                && IdempotencyFilter.ReadsBody(httpContext.Request))
            {
                httpContext.Request.EnableBuffering();
            }

            return next(httpContext);
        });

        // When body binding hits a JsonException it
        // must fall into this library's own 400 contract, not a generic 500 —
        // see JsonBindingProblemMiddleware.
        app.Use(JsonBindingProblemMiddleware.InvokeAsync);

        // A content type no route accepts is answered by the routing layer with a bare 415 before any code of ours runs;
        // this gives that answer the body every other refusal has. See UnsupportedMediaTypeProblemMiddleware.
        UnsupportedMediaTypeProblemMiddleware.Map(app, normalizedPrefix);

        // A store that cannot answer must say so. Attached OUTSIDE
        // the binding mapping above so that it also covers a DbException thrown
        // while that middleware is unwinding.
        app.Use(StoreUnavailableProblemMiddleware.InvokeAsync);

        // A store that ANSWERED and refused a value (a text over its column) is the caller's
        // fault, not an outage. Attached INSIDE the mapping above so that the exception
        // reaches it first; whatever it does not recognize still becomes the 503.
        app.Use(StoreDataFaultProblemMiddleware.InvokeAsync);

        // A name or an id can hold a '/', which the server leaves encoded in a route value. This covers every endpoint
        // tagged Tracon in the application, the AG-UI ones too.
        app.Use(SentRouteValue.InvokeAsync);

        // A route segment that is only whitespace is not found; a store's argument guard must not turn it into a 500.
        app.Use(BlankRouteValueProblemMiddleware.InvokeAsync);

        var idempotencyFilter = new IdempotencyFilter(
            services.GetRequiredService<IOptionsMonitor<TraconIdempotencyOptions>>());

        // The workflow run endpoints stream unless the caller queues the
        // run, so their key is accepted only with 'Prefer: respond-async'.
        var queuedOnlyIdempotencyFilter = new IdempotencyFilter(
            services.GetRequiredService<IOptionsMonitor<TraconIdempotencyOptions>>(),
            requireRespondAsync: true);

        // Protected group: loopback + bearer token filter, optional policy.
        var group = endpoints.MapGroup(normalizedPrefix).WithTags("Tracon");

        // Every SSE stream under the group keeps itself alive at this cadence;
        // SseWriter reads it from the endpoint.
        group.WithMetadata(new SseKeepAliveMetadata(options.StreamKeepAliveInterval));

        // A refused role or policy check answers with a problem body once the host asked for it
        // (UseProblemDetailsOnDenial); the mark keeps that to Tracon's own endpoints.
        group.WithMetadata(ProblemDetailsOnDenialMarker.Instance);
        group.WithMetadata(new JsonBodyLimitMetadata(options.MaxJsonBodyBytes, normalizedPrefix + "/v1/"));
        // The one group that honours the target tenant header (CrossTenantAccess). Every other filter instance, and the
        // OpenAI-compatible routes inside this group, refuse a header that names another tenant.
        group.AddEndpointFilter(new TraconEndpointFilter(options, rolePolicies: roles, allowTargetTenant: true));

        // Rate limiting. The filter is always added but is OFF BY
        // DEFAULT: until the setting is turned on no request is rejected, so
        // existing setups do not see an unexpected 429 after an upgrade
        // The filter applies only to Tracon's own endpoint group;
        // it does not compete with a consumer's general limit set up via
        // AddRateLimiter().
        if (TraconRateLimitFilter.ForManagementApi(services) is { } rateLimitFilter)
        {
            group.AddEndpointFilter(rateLimitFilter);
        }

        // A number that names no member of an enum parameter is a bad request for every endpoint of the group,
        // whether it is read from the query or the route: one check, so an endpoint added later is covered
        // without anyone remembering to ask. It runs after the caller is known, so it answers nobody who may not call.
        group.AddEndpointFilterFactory(EnumQueryParameter.Filter);

        // The same for a number, flag, date or GUID that cannot be read: the binder marks the request 400 and says nothing
        // about which parameter, so the answer names it.
        group.AddEndpointFilterFactory(ScalarQueryParameter.Filter);

        // A name in the path of a PUT is stored as it is sent, and SQL Server holds an identifier in 200 characters: a
        // longer one is a 400 that names the parameter on every store, not a truncation on one of them.
        group.AddEndpointFilter(ClientTextLimits.RouteFilter);

        // The document lists the 415 of every route that takes a body.
        ((IEndpointConventionBuilder)group).Finally(UnsupportedMediaTypeProblemMiddleware.Declare);

        if (options.AuthorizationPolicy is { Length: > 0 } policy)
        {
            group.RequireAuthorization(policy);
        }

        AgentEndpoints.Map(group, roles, normalizedPrefix, idempotencyFilter);
        AttachmentEndpoints.Map(group, roles);
        SkillEndpoints.Map(group, roles);
        SkillScriptGrantEndpoints.Map(group, roles);
        SessionEndpoints.Map(group, roles);
        RunEndpoints.Map(group, options, roles, normalizedPrefix);
        WorkflowEndpoints.Map(group, roles, normalizedPrefix, queuedOnlyIdempotencyFilter, options.RunEventPollInterval);
        SchedulingEndpoints.Map(group, roles);
        EvalEndpoints.Map(group, roles);
        ExperimentEndpoints.Map(group, roles);
        CatalogEndpoints.Map(group, roles);
        QuotaEndpoints.Map(group, roles);
        WebhookEndpoints.Map(group, roles);
        ApiKeyEndpoints.Map(group, roles);
        TenantProviderEndpoints.Map(group, roles);
        TenantToolPolicyEndpoints.Map(group, roles);
        TriggerEndpoints.Map(group, roles);
        ApprovalEndpoints.Map(group, roles);
        RetentionEndpoints.Map(group, roles);
        KnowledgeEndpoints.Map(group, roles);
        ModelHealthEndpoints.Map(group, roles);
        VoiceEndpoints.Map(group, roles);

        // 🚨 Mapped only while UseLiveVoice() registered the launcher. A capability
        // that changes the hosting model must not appear as "present but off": with
        // the call absent the address does not exist (404), and only a missing
        // PROVIDER produces the 501.
        if (services.GetService<LiveVoiceSessionLauncher>() is not null)
        {
            LiveVoiceEndpoints.Map(group, roles);
        }

        if (services.GetRequiredService<IOptions<TraconImageOptions>>().Value.Enabled)
        {
            // Resolve eagerly: enabled image generation without a provider must
            // fail while the HTTP surface is composed, not on its first paid call.
            _ = services.GetRequiredService<ImageGeneratorResolver>().Resolve();
            ImageEndpoints.Map(group, roles);
        }

        ObservabilityEndpoints.Map(group, roles);
        GovernanceEndpoints.Map(group, roles, options.CrossTenantAccess);
        AuditEndpoints.Map(group, roles);
        DataSubjectEndpoints.Map(group, roles);
        DefinitionTransferEndpoints.Map(group, roles);

        if (options.EnableDiagnosticsEndpoint)
        {
            DiagnosticsEndpoints.Map(group, services, roles);
        }

        OpenAIResponsesEndpoints.Map(group, ResolveSessionStore(services), roles, normalizedPrefix, idempotencyFilter);
        OpenAIChatCompletionsEndpoints.Map(group, roles, normalizedPrefix, idempotencyFilter, options.IgnoreChatCompletionsTuningSettings);
        if (options.MapOpenAIConversations)
        {
            OpenAIConversationsEndpoints.Map(group, roles);
        }

        MapUi(endpoints, services, options, normalizedPrefix);

        if (options.MapMcpOAuthCallback)
        {
            MapMcpOAuthCallback(endpoints, options, normalizedPrefix);
        }

        if (options.MapMcpOAuthClientMetadata)
        {
            MapMcpOAuthClientMetadata(endpoints, options, normalizedPrefix);
        }

        if (options.MapInboundTriggers)
        {
            MapInboundTriggerAccept(endpoints, options, normalizedPrefix);
        }

        MapVoiceConversation(endpoints, services, options, normalizedPrefix, roles);

        // MapTraconMcpServer/MapTraconA2A are separate,
        // optional endpoints but MUST use the SAME access protection
        // (loopback + bearer + policy). Registering with IServiceCollection is
        // NOT POSSIBLE (the app is already Build()-ed); IApplicationBuilder.Properties
        // is therefore used for shared state — an extension called later on
        // the same `app` can read this instance back.
        app.Properties[SharedEndpointOptionsKey] = options;

        return group;
    }

    private const string SharedEndpointOptionsKey = "Tracon.SharedEndpointOptions";

    /// <summary>
    /// Reads back the access settings registered by <c>MapTracon</c>. The
    /// MCP/A2A external surfaces inherit access protection (loopback, bearer
    /// token, authorization policy) from here; a second settings set is not built.
    /// </summary>
    /// <param name="endpoints">The application's routing builder.</param>
    /// <param name="protocol">Name of the calling external surface (for the error message).</param>
    /// <exception cref="InvalidOperationException"><c>MapTracon</c> has not been called yet.</exception>
    internal static TraconEndpointOptions RequireSharedEndpointOptions(IEndpointRouteBuilder endpoints, string protocol)
    {
        if (endpoints is IApplicationBuilder app &&
            app.Properties.TryGetValue(SharedEndpointOptionsKey, out var value) &&
            value is TraconEndpointOptions options)
        {
            return options;
        }

        // A route group is not the application, so the options MapTracon stored on the application are out of its
        // reach however early MapTracon ran; telling the caller to call MapTracon first would send them in circles.
        throw new InvalidOperationException(
            endpoints is IApplicationBuilder
                ? $"app.MapTracon(...) must be called before exposing {protocol}. " +
                  "Access protection (loopback, bearer token, authorization policy) is inherited from there."
                : $"{protocol} must be exposed from the application itself, not from a route group or from inside " +
                  "UseEndpoints(...): the access protection it inherits from app.MapTracon(...) is stored on the application.");
    }

    /// <summary>
    /// Connects the WebSocket endpoint and sets up the transport middleware
    /// when the voice conversation layer is enabled.
    /// </summary>
    /// <param name="endpoints">The application's routing builder.</param>
    /// <param name="services">Service provider.</param>
    /// <param name="options">Access settings.</param>
    /// <param name="prefix">Normalized path prefix.</param>
    /// <param name="roles">Resolved role policies.</param>
    /// <remarks>
    /// <para>
    /// If <c>UseVoiceConversation()</c> was not called, <see cref="VoiceConversationDriver"/>
    /// is not registered and <strong>nothing is connected</strong>: neither the
    /// endpoint nor the middleware. A capability that changes the hosting model
    /// is not silently enabled.
    /// </para>
    /// <para>
    /// <c>UseWebSockets()</c> is called HERE. Kestrel does not provide
    /// <c>IHttpWebSocketFeature</c>; <c>WebSocketMiddleware</c> sets it up.
    /// Requiring a separate call from the consumer would break
    /// <c>MapTracon</c>'s rule of being the single entry point, and the
    /// error would only surface on the first conversation attempt. If the
    /// middleware is already installed, a second instance finds
    /// <c>IHttpWebSocketFeature</c> already set and passes through untouched.
    /// </para>
    /// <para>
    /// The endpoint is connected to a <strong>separate group</strong>: a
    /// browser cannot attach an <c>Authorization</c> header to a WebSocket
    /// handshake, so the token is carried in the sub-protocol and validated by
    /// the endpoint itself. Details: <see cref="VoiceConversationEndpoint"/>.
    /// </para>
    /// </remarks>
    private static void MapVoiceConversation(
        IEndpointRouteBuilder endpoints,
        IServiceProvider services,
        TraconEndpointOptions options,
        string prefix,
        TraconRolePolicies roles)
    {
        if (services.GetService<VoiceConversationDriver>() is null)
        {
            return;
        }

        if (endpoints is IApplicationBuilder app)
        {
            app.UseWebSockets();
        }

        var voiceGroup = endpoints.MapGroup(prefix).WithTags("Tracon");
        voiceGroup.WithMetadata(ProblemDetailsOnDenialMarker.Instance);
        voiceGroup.AddEndpointFilter(new TraconEndpointFilter(options, requireBearerToken: false));

        if (options.AuthorizationPolicy is { Length: > 0 } policy)
        {
            voiceGroup.RequireAuthorization(policy);
        }

        VoiceConversationEndpoint.Map(voiceGroup, options, roles);
    }

    /// <summary>
    /// Connects the static asset routes when a UI resource is registered.
    /// </summary>
    /// <param name="endpoints">The application's routing builder.</param>
    /// <param name="services">Service provider.</param>
    /// <param name="options">Access settings.</param>
    /// <param name="prefix">Normalized path prefix.</param>
    /// <remarks>
    /// <para>
    /// The UI is connected to a third group. The reason is that its security
    /// layers differ: the shell passes through the authorization policy, but
    /// is exempt from the bearer token check AND the loopback restriction — if
    /// either blocked the shell from downloading its JS bundle,
    /// <c>AccessGate</c> itself could never run. The shell
    /// carries no data; the real protection comes from the filter instances on
    /// the data endpoints (where the loopback restriction is on by default).
    /// Details: <see cref="TraconEndpointFilter"/>.
    /// </para>
    /// <para>
    /// If nothing is registered, no route is added. If the <c>Tracon.UI</c>
    /// package is not installed or <c>UseUI()</c> was not called, the HTTP
    /// surface is unchanged.
    /// </para>
    /// </remarks>
    private static void MapUi(
        IEndpointRouteBuilder endpoints,
        IServiceProvider services,
        TraconEndpointOptions options,
        string prefix)
    {
        if (services.GetService<ITraconUiProvider>() is not { HasAssets: true } provider)
        {
            return;
        }

        if (!options.MapMetaEndpoint)
        {
            var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Tracon.Endpoints");
            logger?.LogWarning(
                "Tracon UI is mapped while TraconEndpointOptions.MapMetaEndpoint is false. " +
                "The UI reads /api/meta at startup and cannot open unless that endpoint is served separately.");
        }

        var uiGroup = endpoints.MapGroup(prefix).WithTags("Tracon");
        uiGroup.AddEndpointFilter(new TraconEndpointFilter(options, requireBearerToken: false, requireLoopback: false));

        if (options.AuthorizationPolicy is { Length: > 0 } policy)
        {
            uiGroup.RequireAuthorization(policy);
        }

        UiEndpoints.Map(uiGroup, provider, prefix);
    }

    /// <summary>
    /// Connects the OAuth Mode 1 callback endpoint.
    /// </summary>
    /// <remarks>
    /// Connected to a separate group: the browser request redirected by the
    /// provider cannot carry our bearer token — <see cref="TraconEndpointFilter"/>
    /// is set up with <c>requireBearerToken: false</c>, just like the UI shell
    /// (<see cref="MapUi"/>). The loopback restriction and authorization policy
    /// still apply; the real source of security is the single-use <c>state</c>
    /// value.
    /// </remarks>
    private static void MapMcpOAuthCallback(IEndpointRouteBuilder endpoints, TraconEndpointOptions options, string prefix)
    {
        var callbackGroup = endpoints.MapGroup(prefix).WithTags("Tracon");
        callbackGroup.AddEndpointFilter(new TraconEndpointFilter(options, requireBearerToken: false));

        if (options.AuthorizationPolicy is { Length: > 0 } policy)
        {
            callbackGroup.RequireAuthorization(policy);
        }

        GovernanceEndpoints.MapMcpOAuthCallback(callbackGroup);
    }

    /// <summary>
    /// Connects the client ID metadata document of MCP servers to its own group.
    /// </summary>
    /// <remarks>
    /// The caller is an authorization server on the open internet: it has no bearer token, cannot pass the host's
    /// <see cref="TraconEndpointOptions.AuthorizationPolicy"/> and is not on this machine, so none of the three
    /// layers applies. The document holds no secret and reads no store.
    /// </remarks>
    private static void MapMcpOAuthClientMetadata(IEndpointRouteBuilder endpoints, TraconEndpointOptions options, string prefix)
    {
        var metadataGroup = endpoints.MapGroup(prefix).WithTags("Tracon");
        metadataGroup.AddEndpointFilter(new TraconEndpointFilter(options, requireBearerToken: false, requireLoopback: false));

        GovernanceEndpoints.MapMcpOAuthClientMetadata(metadataGroup);
    }

    /// <summary>
    /// Connects the inbound trigger accept endpoint.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Connected to its own group, the same pattern as <see cref="MapMcpOAuthCallback"/>
    /// and <see cref="MapUi"/>: <c>requireBearerToken: false</c> because the
    /// caller (an external system such as Slack) cannot present our bearer
    /// token, and <c>requireLoopback: false</c> because, unlike the OAuth
    /// callback, the caller is NOT the operator's own browser — it is a
    /// third-party server reaching in from the open internet by design.
    /// </para>
    /// <para>
    /// Deliberately does NOT apply <see cref="TraconEndpointOptions.AuthorizationPolicy"/>,
    /// unlike every other <c>requireBearerToken: false</c> group: a consumer's
    /// ASP.NET Core authorization policy is normally satisfied by an
    /// interactive human (SSO, a cookie) — a webhook sender can never
    /// complete that challenge. Applying it here would let turning on SSO for
    /// the admin console silently break every inbound trigger at the same
    /// time. The HMAC signature IS this endpoint's complete authentication
    /// story; it does not layer under a second one.
    /// </para>
    /// </remarks>
    private static void MapInboundTriggerAccept(IEndpointRouteBuilder endpoints, TraconEndpointOptions options, string prefix)
    {
        var triggerGroup = endpoints.MapGroup(prefix).WithTags("Tracon");
        triggerGroup.AddEndpointFilter(new TraconEndpointFilter(options, requireBearerToken: false, requireLoopback: false));

        TriggerEndpoints.MapAccept(triggerGroup, prefix);
    }

    /// <summary>
    /// Selects the session store used by the OpenAI-compatible endpoints.
    /// </summary>
    /// <param name="services">The application's service provider.</param>
    /// <returns>The session store to use.</returns>
    /// <remarks>
    /// <para>
    /// If the consumer registered their own <see cref="AgentSessionStore"/>
    /// implementation, it wins (the replaceable-extension rule). For example a multi-tenant setup
    /// might register a store that keeps each caller's sessions apart.
    /// </para>
    /// <para>
    /// If nothing is registered, the default bridge built on
    /// <see cref="AgentSessionManager"/> is used. This keeps
    /// <c>MapTracon()</c> as the single entry point and requires no extra
    /// registration step (the no-surprises rule).
    /// </para>
    /// </remarks>
    // MAAI001: AgentSessionStore is marked "evaluation purposes only" since
    // Microsoft Agent Framework 1.22 (same rationale as TraconAgentSessionStore).
#pragma warning disable MAAI001
    private static AgentSessionStore ResolveSessionStore(IServiceProvider services)
        => services.GetService<AgentSessionStore>()
           ?? new TraconAgentSessionStore(
               services.GetRequiredService<AgentSessionManager>(),
               services.GetRequiredService<SessionDeletion>());
#pragma warning restore MAAI001
}
