namespace Tracon;

/// <summary>
/// Access and behavior settings for the endpoints connected via <c>MapTracon</c>.
/// </summary>
/// <remarks>
/// <para>
/// Access protection has three layers, applied in this order:
/// </para>
/// <list type="number">
/// <item>
/// <description>
/// <strong>Loopback restriction</strong> — while <see cref="AllowRemoteAccess"/>
/// is off (default), a request from outside loopback gets <c>403</c>. Protects
/// against accidental exposure to the outside.
/// </description>
/// </item>
/// <item>
/// <description>
/// <strong>Bearer token</strong> — when <see cref="AuthToken"/> is set, the
/// <c>Authorization: Bearer</c> header is checked with a constant-time comparison.
/// </description>
/// </item>
/// <item>
/// <description>
/// <strong>Authorization policy</strong> — <see cref="RequireAuthorization(string)"/>
/// connects to the ASP.NET Core authentication pipeline. This is the path used
/// in production. The three role policies (<see cref="TraconPolicies.Reader"/>,
/// <see cref="TraconPolicies.Operator"/>, <see cref="TraconPolicies.Admin"/>) are not this layer,
/// but when all three are registered a remote request whose caller the host's authentication has
/// identified (a cookie, say) is not refused as an anonymous one. A request from this machine is judged
/// as before.
/// </description>
/// </item>
/// </list>
/// <para>
/// This type is deliberately <strong>not</strong> a <c>record</c>. A <c>record</c>'s
/// compiler-generated <c>ToString</c> writes every property and a single log
/// line would leak the <see cref="AuthToken"/> value.
/// </para>
/// </remarks>
public sealed class TraconEndpointOptions
{
    /// <summary>
    /// Whether requests from outside loopback are allowed. Default
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Reverse proxy warning.</strong> If the application sits behind a
    /// reverse proxy, the connection's remote address is the proxy's address,
    /// which is usually loopback. In that case the loopback restriction
    /// protects nothing. Behind a reverse proxy, configure the
    /// <c>ForwardedHeaders</c> middleware and base protection on
    /// <see cref="AuthToken"/> or <see cref="RequireAuthorization(string)"/>.
    /// </para>
    /// </remarks>
    public bool AllowRemoteAccess { get; set; }

    /// <summary>
    /// Expected bearer token. If left empty, no token check is performed.
    /// </summary>
    /// <remarks>
    /// This is a <strong>secret</strong>. Do not write it to a configuration
    /// file; use <c>dotnet user-secrets</c> or an environment variable. The
    /// value never appears in any response, in <c>/api/meta</c> output, or in
    /// a log line.
    /// </remarks>
    public string? AuthToken { get; set; }

    /// <summary>
    /// Name of the ASP.NET Core authorization policy applied to the endpoints.
    /// Set via <see cref="RequireAuthorization(string)"/>.
    /// </summary>
    public string? AuthorizationPolicy { get; private set; }

    /// <summary>
    /// Interval between polls while streaming events for a running run.
    /// Default 250 ms.
    /// </summary>
    /// <remarks>
    /// The event store offers no notification channel; live streaming is
    /// achieved by polling the store for new events. A smaller value reduces
    /// latency but increases database load.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The value is outside one millisecond to about 49.7 days, the range the poll
    /// delay accepts.
    /// </exception>
    public TimeSpan RunEventPollInterval
    {
        get;

        set
        {
            // The delay runs inside the SSE loop after the headers are sent;
            // an out-of-range value threw there.
            if (!TimerPeriod.IsValid(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, TimerPeriod.Failure(nameof(RunEventPollInterval), value));
            }

            field = value;
        }
    } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The longest a server-sent event stream stays silent. When nothing else
    /// has been written for this long, the stream writes a keep-alive comment.
    /// Default 15 seconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Applies to every streaming endpoint: agent runs, workflow runs, resumes
    /// and responses, and the OpenAI-compatible endpoints. A run whose producer
    /// is busy but quiet (a long workflow node, a slow tool call) would otherwise
    /// send no bytes, and a reader with an idle limit would take the silence for
    /// a dead connection: the console stops reading after 30 seconds, and a
    /// reverse proxy after its read timeout. A closed connection cancels the run.
    /// </para>
    /// <para>
    /// Keep the value below the shortest idle timeout between the server and
    /// its readers, and below 30 seconds while the console is in use. The
    /// keep-alive is an SSE comment line, which SSE readers ignore.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The value is outside one millisecond to about 49.7 days, the range the delay accepts.
    /// </exception>
    public TimeSpan StreamKeepAliveInterval
    {
        get;

        set
        {
            if (!TimerPeriod.IsValid(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, TimerPeriod.Failure(nameof(StreamKeepAliveInterval), value));
            }

            field = value;
        }
    } = DefaultStreamKeepAliveInterval;

    /// <summary>The default of <see cref="StreamKeepAliveInterval"/>.</summary>
    internal static readonly TimeSpan DefaultStreamKeepAliveInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Gets or sets the longest JSON request body, in bytes, that the endpoints accept. A longer body answers
    /// <c>413</c>. The default is 8 MiB.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A body is read whole, parsed, recorded with its run and echoed, which costs about thirty times its size in memory
    /// at once. Nothing bounded it before this limit; only the server's own (30 MB on Kestrel) did. The limit counts
    /// bytes as they arrive, so a body that lies about its length, or is sent chunked, stops at it too.
    /// </para>
    /// <para>
    /// It applies to every JSON body under the endpoints, the definition import included. A file upload keeps its own
    /// limit, and the MCP, A2A and AG-UI endpoints are not under it. A reverse proxy in front should set its own limit
    /// no higher than this one.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is below one byte.</exception>
    public long MaxJsonBodyBytes
    {
        get;

        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);

            field = value;
        }
    } = DefaultMaxJsonBodyBytes;

    /// <summary>The default of <see cref="MaxJsonBodyBytes"/>.</summary>
    internal const long DefaultMaxJsonBodyBytes = 8L * 1024 * 1024;

    /// <summary>
    /// Attaches the endpoints to an ASP.NET Core authorization policy.
    /// </summary>
    /// <param name="policyName">Name of the policy to apply.</param>
    /// <exception cref="ArgumentException"><paramref name="policyName"/> is empty.</exception>
    /// <remarks>
    /// The policy applies to every endpoint but three, which a caller of the policy cannot use: <c>{prefix}/api/meta</c>,
    /// so the UI can learn which authentication method to use (it returns no sensitive data);
    /// <c>{prefix}/api/triggers/{tenantId}/{name}</c> (<see cref="MapInboundTriggers"/>), whose request signature is its
    /// authentication; and, while <see cref="MapMcpOAuthClientMetadata"/> is on,
    /// <c>{prefix}/api/mcp-servers/{name}/oauth/client-metadata</c>, which an MCP server's authorization server reads.
    /// </remarks>
    public void RequireAuthorization(string policyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyName);
        AuthorizationPolicy = policyName;
    }

    /// <summary>
    /// Requires that the endpoint role policies (<see cref="TraconPolicies"/>)
    /// be registered in the consumer's authorization configuration. Default
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>When off</strong> (default), an unregistered role policy is
    /// silently skipped; the corresponding endpoint only passes through the
    /// existing three-layer protection. This exists so a version upgrade does
    /// not break existing setups.
    /// </para>
    /// <para>
    /// <strong>When on</strong>, <c>MapTracon()</c> fails at startup if any
    /// of the <c>Tracon.Reader</c>, <c>Tracon.Operator</c>,
    /// <c>Tracon.Admin</c> policies is not defined via <c>AddAuthorization</c>.
    /// A production setup should turn this on; a door left silently open is
    /// worse than a door believed to be closed.
    /// </para>
    /// <para>
    /// The console shell (its HTML, scripts and styles) and the OAuth callback of an MCP server are mapped outside the
    /// role policies: a browser cannot attach a token to a script request, and the redirect of a provider carries none.
    /// The shell carries no data. Only a general <see cref="RequireAuthorization(string)"/> policy covers them. The client
    /// ID metadata document (<see cref="MapMcpOAuthClientMetadata"/>) takes no policy at all.
    /// </para>
    /// <para>
    /// A policy provider that THROWS while a role name is resolved is treated
    /// as "not registered" in both modes. It is written to the log as a
    /// warning (category <c>Tracon.RolePolicies</c>); when this option is on,
    /// the startup exception carries the provider's exception as its inner
    /// exception.
    /// </para>
    /// </remarks>
    public bool RequireRolePolicies { get; set; }

    /// <summary>
    /// Whether the <c>GET /api/diagnostics</c> endpoint is connected. Default
    /// <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A diagnostics endpoint reveals information about the setup (persistence
    /// provider, migration status, which configuration keys are resolved) even
    /// though it carries no <c>secret</c> value. Per the no-surprises rule it must be explicitly
    /// enabled; default off.
    /// </para>
    /// <para>
    /// When enabled the endpoint requires the <see cref="TraconPolicies.Admin"/>
    /// role. If the role policy is not registered, the endpoint still passes
    /// through the three-layer protection (loopback + bearer token).
    /// </para>
    /// </remarks>
    public bool EnableDiagnosticsEndpoint { get; set; }

    /// <summary>
    /// Whether the OpenAI-compatible <c>/v1/conversations</c> endpoints are
    /// connected. Default <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// These four endpoints exist so an OpenAI client library can list, read
    /// and delete a conversation by the same identifier it passes to
    /// <c>/v1/responses</c>. A deployment that drives Tracon only through
    /// its own <c>/api/sessions</c> routes never calls them, and turning them
    /// off removes the routes entirely: the paths answer <c>404</c> and vanish
    /// from the OpenAPI document.
    /// </para>
    /// <para>
    /// Default <see langword="true"/> because the surface has shipped and
    /// silently withdrawing it would break existing clients. It is a switch for
    /// a deployment that wants a smaller attack surface, not a security
    /// control: the endpoints go through the same role policies, API key
    /// scopes, session ownership and <see cref="IRunAuthorizationHandler"/>
    /// gate as every other session route, and leaving them mapped opens no door
    /// that <c>/api/sessions</c> does not open already.
    /// </para>
    /// <para>
    /// The other OpenAI-compatible surfaces — <c>/v1/responses</c> and
    /// <c>/v1/chat/completions</c> — are NOT governed by this flag. They start
    /// runs rather than reach a stored conversation, and a deployment that
    /// wants them gone should not have to give up the conversation routes to
    /// say so.
    /// </para>
    /// </remarks>
    public bool MapOpenAIConversations { get; set; } = true;

    /// <summary>
    /// Whether the inbound trigger accept endpoint, <c>POST /api/triggers/{tenantId}/{name}</c>, is connected. Default
    /// <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This endpoint is how a third-party server (a chat platform, a source host) starts a run. It is reachable from the
    /// open internet by design: it applies neither the loopback restriction nor <see cref="AuthToken"/> nor the
    /// authorization policy, because the caller cannot complete either. The request's signature is its only
    /// authentication, so a request without a valid one is refused before any work.
    /// </para>
    /// <para>
    /// A deployment that defines no trigger never receives such a request, and turning this off removes the route entirely:
    /// the path answers <c>404</c> and vanishes from the OpenAPI document, so the host carries no unauthenticated address it
    /// does not use. The management routes that create and list triggers (<c>/api/triggers</c>) are not governed by this
    /// flag. Default <see langword="true"/> because the surface has shipped and silently withdrawing it would stop every
    /// existing trigger.
    /// </para>
    /// </remarks>
    public bool MapInboundTriggers { get; set; } = true;

    /// <summary>
    /// Whether the OAuth callback of an MCP server that signs in with the authorization code flow,
    /// <c>GET /api/mcp-servers/{name}/oauth/callback</c>, is connected. Default <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The browser the provider redirects to the callback cannot carry the bearer token, so this route is outside the bearer
    /// layer; the loopback restriction and the authorization policy still apply, and the single-use <c>state</c> value
    /// is what authenticates the redirect. A deployment that connects no MCP server through OAuth never receives one.
    /// Turning this off removes the route entirely: the path answers <c>404</c> and vanishes from the OpenAPI document.
    /// </para>
    /// <para>
    /// With it off, an MCP server that signs in with the authorization code flow cannot complete its sign-in. Servers
    /// that use a static header or a client credential are not affected. Default <see langword="true"/> because the
    /// surface has shipped.
    /// </para>
    /// </remarks>
    public bool MapMcpOAuthCallback { get; set; } = true;

    /// <summary>
    /// Whether the client ID metadata document of an MCP server,
    /// <c>GET /api/mcp-servers/{name}/oauth/client-metadata</c>, is connected. Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Turn it on for an MCP server saved with <c>oauthClientRegistration</c> set to
    /// <c>ClientMetadataDocument</c>: the authorization server reads the document from that address to learn who the
    /// client is. The address comes from <c>Tracon:Mcp:OAuthCallbackBaseUri</c>, which has to be HTTPS.
    /// </para>
    /// <para>
    /// The route is anonymous: the caller is the authorization server, which carries no bearer token and cannot pass
    /// <see cref="AuthorizationPolicy"/>; the loopback restriction does not apply either. The document is a function
    /// of the server name in the path and of the configured address only. It reads no store, so it says nothing about
    /// which servers or tenants exist, and it holds no secret. Turned off, the path answers <c>404</c> and vanishes
    /// from the OpenAPI document.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// app.MapTracon("/tracon", options => options.MapMcpOAuthClientMetadata = true);
    /// </code>
    /// </example>
    public bool MapMcpOAuthClientMetadata { get; set; }

    /// <summary>
    /// Whether the discovery endpoint, <c>GET /api/meta</c>, is connected. Default <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The user interface reads this endpoint before sign-in to learn the authentication method, so it answers every
    /// caller. A caller the other endpoints would not admit gets only the prefix, the authentication method and its role
    /// levels; the build version and the store implementations are <see langword="null"/> for it.
    /// </para>
    /// <para>
    /// A host that does not serve the user interface does not need the endpoint. Turning this off removes the route
    /// entirely: the path answers <c>404</c> and vanishes from the OpenAPI document. The user interface cannot start
    /// without it.
    /// </para>
    /// </remarks>
    public bool MapMetaEndpoint { get; set; } = true;

    /// <summary>
    /// Whether <c>POST /v1/chat/completions</c> drops the generation tuning fields of a request instead of refusing the
    /// request. Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The agent definition sets how its model generates, so by default a request that sets <c>temperature</c> or
    /// <c>max_tokens</c> is refused with <c>400</c> and the message names every such field: a setting is applied or
    /// refused, never ignored. A voice platform or another orchestrator that sends the same tuning fields with every
    /// request (ElevenLabs, for one) cannot be configured to stop, so a host that serves one turns this on. A client that
    /// used <c>max_tokens</c> to cap an answer loses that cap: set <c>MaxOutputTokens</c> on the agent's model binding.
    /// </para>
    /// <para>
    /// Turned on, these fields are dropped and the definition decides them: <c>temperature</c>, <c>top_p</c>,
    /// <c>max_tokens</c>, <c>max_completion_tokens</c>, <c>frequency_penalty</c>, <c>presence_penalty</c>, <c>seed</c> and
    /// <c>logit_bias</c>. Every other setting is still refused: <c>tools</c>, <c>functions</c>, <c>tool_choice</c>,
    /// <c>response_format</c>, <c>stop</c>, <c>n</c>, <c>logprobs</c>, <c>reasoning_effort</c>, <c>modalities</c>, <c>audio</c>
    /// and <c>web_search_options</c> change what the answer is or what the agent can do, not how it samples. The names of the
    /// dropped fields, never their values, are written to the log at the Debug level.
    /// </para>
    /// <para>
    /// The setting is read once, when <c>MapTracon</c> maps the endpoint. It applies to every client of the endpoint, and it
    /// does not touch <c>/v1/responses</c>, which keeps refusing them.
    /// </para>
    /// </remarks>
    public bool IgnoreChatCompletionsTuningSettings { get; set; }

    /// <summary>
    /// The request header a caller with platform authority uses to name the tenant a management API request acts on.
    /// Value: <c>X-Tracon-Target-Tenant</c>, the name under the default identity. An installation that names its own
    /// identity reads the header named by <see cref="TraconIdentityOptions.EffectiveTargetTenantHeaderName"/>
    /// (<c>X-Acme-Target-Tenant</c> for the name <c>acme</c>).
    /// </summary>
    /// <remarks>
    /// Distinct from the tenant resolution header (<c>X-Tracon-Tenant</c>) on purpose. That header is the caller's own
    /// tenant when tenancy reads it; this one asks to act on another tenant and is judged by
    /// <see cref="CrossTenantAccess"/>. A request that sends it more than once, or with a value outside the tenant
    /// alphabet, is refused with <c>400</c> and the value is not repeated in the answer.
    /// </remarks>
    public const string TargetTenantHeaderName = "X-Tracon-Target-Tenant";

    /// <summary>
    /// Whether a caller with platform authority may act on another tenant through the management API, named in the
    /// <see cref="TargetTenantHeaderName"/> header. Default <see cref="CrossTenantAccessMode.Off"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While <see cref="CrossTenantAccessMode.Off"/>, a header that names a tenant other than the caller's own is refused
    /// with <c>403</c>. <see cref="CrossTenantAccessMode.ReadOnly"/> admits <c>GET</c> and <c>HEAD</c> and refuses every
    /// other method with <c>403</c>; <see cref="CrossTenantAccessMode.ReadWrite"/> admits every method, and each endpoint
    /// still applies its own role policy and API key scope. The audit trail records the operator who made a change, not
    /// the tenant.
    /// </para>
    /// <para>
    /// The header is accepted only when tenants are separated (a single-tenant installation refuses it), the tenant is
    /// on <c>TraconTenancyOptions.AllowedTenants</c> when that list is set, and the caller has platform authority: an
    /// API key with the <see cref="ApiKeyScope.PlatformAdmin"/> scope, the static <see cref="AuthToken"/>, a claims
    /// principal that satisfies the <see cref="TraconPolicies.PlatformAdmin"/> policy (a policy that is not registered
    /// denies), or the anonymous local operator. Only the management API honours it; the OpenAI-compatible routes,
    /// AG-UI, A2A, MCP, the voice socket and the inbound triggers refuse it with <c>403</c>.
    /// </para>
    /// <para>
    /// The target tenant is carried in <see cref="AmbientTenantScope"/> for the whole request, streamed answers
    /// included. The built-in tenant contexts read it first. <strong>An application that registers its own
    /// <see cref="ITenantContext"/> must return <see cref="AmbientTenantScope.Current"/> when it is set</strong>, the
    /// rule background jobs already depend on; a context that ignores it is detected and the request is refused with
    /// <c>403</c> rather than run in the caller's own tenant.
    /// </para>
    /// <para>
    /// The setting is read once, when <c>MapTracon</c> maps the endpoints.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddAuthorizationBuilder()
    ///     .AddPolicy(TraconPolicies.PlatformAdmin, policy => policy.RequireRole("platform-operator"));
    ///
    /// app.MapTracon("/tracon", options =>
    /// {
    ///     options.RequireAuthorization("TraconOperators");
    ///     options.CrossTenantAccess = CrossTenantAccessMode.ReadOnly;
    /// });
    /// </code>
    /// </example>
    public CrossTenantAccessMode CrossTenantAccess { get; set; }

    /// <summary>
    /// Origins allowed to call the Tracon endpoints from a browser. Empty
    /// by default — no <c>Access-Control-Allow-Origin</c> header is ever
    /// sent, so a cross-origin browser request is blocked by the browser
    /// itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There is no <c>AllowAnyOrigin</c> option: an endpoint that carries a
    /// bearer token or an API key must not make a wildcard origin easy to
    /// reach for. Add exact origins, for example
    /// <c>options.AllowedOrigins.Add("https://shop.example.com")</c>.
    /// </para>
    /// <para>
    /// This exists for the embeddable chat component: a
    /// consumer's own page, served from its own origin, calls
    /// <c>{prefix}/api/agents/{name}/run</c> directly from the browser.
    /// </para>
    /// <para>
    /// An allowed origin can read a response from <strong>any</strong>
    /// endpoint under <c>{prefix}</c>, not only the run endpoint — CORS is
    /// applied to the whole group, not path by path. This is deliberately
    /// broad rather than a source of extra privilege WHEN a credential layer
    /// is configured: reading a response then requires a valid bearer token or
    /// a correctly scoped API key, and CORS only controls whether the browser
    /// lets the page's own script read what that credential already permits.
    /// <strong>With no credential layer configured</strong> - no
    /// <see cref="AuthToken"/> and no <see cref="AuthorizationPolicy"/>, which
    /// is the default - an allowed origin needs no credential at all, and every
    /// script on that origin can read every endpoint under the prefix. Add an
    /// origin only where you also control which credential reaches it, and do
    /// not add one before the credential layer is on.
    /// </para>
    /// </remarks>
    public IList<string> AllowedOrigins { get; } = [];
}
