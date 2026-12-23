using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace Tracon;

/// <summary>
/// Builds transport options from a <see cref="McpServerDefinition"/>.
/// </summary>
/// <remarks>
/// <see cref="McpConnection"/> (the long-lived, cached connection) and the
/// short-lived prompt/resource clients share the same setup logic; this
/// class collects it in one place to avoid duplication.
/// </remarks>
internal static class McpTransportFactory
{
    /// <summary>
    /// The guard used when a caller supplies none. It rejects every private
    /// network address.
    /// </summary>
    /// <remarks>
    /// Deliberately fail-closed. A construction site that forgets to pass
    /// the configured guard then <em>over</em>-rejects, which an operator
    /// sees immediately, instead of silently connecting unguarded.
    /// </remarks>
    private static readonly EgressSocketGuard StrictGuard = new(static () => EgressAddressPolicy.Deny);

    /// <summary>
    /// The response timeout the MCP transport applies to its own
    /// <see cref="HttpClient"/>. Measured against ModelContextProtocol.Core 2.5.0 (the release before built it the same way): the transport builds a plain <c>HttpClient</c>.
    /// </summary>
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(100);

    /// <summary>Builds a transport whose every connection passes through the egress guard.</summary>
    /// <param name="transportOptions">The transport options.</param>
    /// <param name="guard">The configured guard, or <see langword="null"/> to use the strict one.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="maxResponseBytes">The largest response the server may send (<see cref="TraconMcpOptions.MaxResponseBytes"/>).</param>
    /// <returns>The transport. It owns the <see cref="HttpClient"/> and disposes it.</returns>
    /// <remarks>
    /// <para>
    /// Every MCP connection is built here. Constructing an
    /// <c>HttpClientTransport</c> without this method leaves that path
    /// unguarded, which is why all three call sites go through it.
    /// </para>
    /// <para>
    /// Supplying the client also replaces the one the transport would have
    /// built, so its response timeout has to be restated here.
    /// <see cref="ResponseTimeout"/> keeps the transport's own value; without
    /// it, a server that accepts a connection and never answers would hang the
    /// prompt and resource paths forever — those bound only the connect step.
    /// </para>
    /// </remarks>
    public static HttpClientTransport CreateTransport(
        HttpClientTransportOptions transportOptions,
        EgressSocketGuard? guard,
        ILoggerFactory loggerFactory,
        int maxResponseBytes)
        => new(
            transportOptions,
            new HttpClient(
                new McpTaskPollHandler
                {
                    InnerHandler = new McpResponseLimitHandler(maxResponseBytes) { InnerHandler = (guard ?? StrictGuard).CreateHandler() },
                },
                disposeHandler: true)
            {
                Timeout = ResponseTimeout,
            },
            loggerFactory,
            ownsHttpClient: true);

    /// <summary>Only remote http/https addresses are accepted; there is no stdio.</summary>
    [SuppressMessage(
        "Design",
        "MA0089:Optimize string method usage",
        Justification = "The scheme comparison must be case-insensitive.")]
    public static bool IsRemoteHttp(Uri endpoint)
        => endpoint.IsAbsoluteUri
            && (string.Equals(endpoint.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || string.Equals(endpoint.Scheme, "http", StringComparison.OrdinalIgnoreCase));

    /// <summary>The longest server name a client ID metadata document is published for: the stored name's width.</summary>
    private const int LongestDocumentServerName = 200;

    /// <summary>Builds a server's OAuth callback address.</summary>
    /// <remarks>
    /// Must already be registered with the provider; this is why it is
    /// derived from the fixed <see cref="TraconMcpOptions.OAuthCallbackBaseUri"/>
    /// setting, not from the request.
    /// </remarks>
    public static Uri BuildCallbackUri(Uri baseUri, string serverName)
        => new(baseUri, $"api/mcp-servers/{Uri.EscapeDataString(serverName)}/oauth/callback");

    /// <summary>Builds the address of a server's client ID metadata document, which is its client id.</summary>
    public static Uri BuildClientMetadataUri(Uri baseUri, string serverName)
        => new(baseUri, $"api/mcp-servers/{Uri.EscapeDataString(serverName)}/oauth/client-metadata");

    /// <summary>
    /// Whether a client ID metadata document can be published for a server name under a callback base: the
    /// client id has to be an HTTPS address without user information (the MCP authorization specification and
    /// the client ID metadata document draft), and the name a server name.
    /// </summary>
    public static bool CanPublishClientMetadata([NotNullWhen(true)] Uri? baseUri, string serverName)
        => baseUri is { IsAbsoluteUri: true }
            && baseUri.UserInfo.Length == 0
            && string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            && serverName.Length <= LongestDocumentServerName
            && McpToolNaming.IsValidServerName(serverName);

    /// <summary>
    /// The client id Tracon presents for a server: the registered one, or the address of the document it
    /// publishes. <see langword="null"/> when the server has none, and it is then not connected with OAuth at all.
    /// </summary>
    /// <remarks>
    /// Never an empty string: the SDK registers a client dynamically (RFC 7591) when the id is empty, and
    /// keeps the client secret that registration returns with the token.
    /// </remarks>
    public static string? ResolveClientId(McpServerDefinition server, Uri? callbackBaseUri)
        => server.OAuthClientRegistration switch
        {
            McpOAuthClientRegistration.PreRegistered
                => string.IsNullOrWhiteSpace(server.OAuthClientId) ? null : server.OAuthClientId,
            McpOAuthClientRegistration.ClientMetadataDocument
                => CanPublishClientMetadata(callbackBaseUri, server.Name)
                    ? BuildClientMetadataUri(callbackBaseUri, server.Name).AbsoluteUri
                    : null,
            _ => null,
        };

    /// <summary>
    /// Builds transport options from a server definition for the (non-interactive)
    /// connection reused in the background.
    /// </summary>
    /// <remarks>
    /// While OAuth is enabled, <see cref="ClientOAuthOptions.AuthorizationCallbackHandler"/>
    /// deliberately <strong>fails immediately</strong>: this is the background
    /// refresh loop, and there is no administrator present to complete an
    /// interactive authorization. Valid tokens are reused through
    /// <paramref name="tokenCache"/>; otherwise the connection is logged as
    /// "unreachable" and that server's tools drop out of the list —
    /// re-authorization is expected via <c>/oauth/start</c>.
    /// </remarks>
    public static HttpClientTransportOptions BuildTransportOptions(
        McpServerDefinition server,
        IConfiguration configuration,
        TraconMcpOptions mcpOptions,
        McpKeySpace keySpace,
        ITokenCache tokenCache,
        ILogger logger)
        => new()
        {
            Name = server.Name,
            Endpoint = server.Endpoint,
            TransportMode = server.Transport == McpTransportMode.Sse
                ? HttpTransportMode.Sse
                : HttpTransportMode.StreamableHttp,
            AdditionalHeaders = McpHeaderBuilder.Build(server, configuration, keySpace, logger),
            OAuth = BuildNonInteractiveOAuthOptions(
                server,
                configuration,
                mcpOptions,
                keySpace,
                tokenCache,
                logger),
        };

    /// <summary>
    /// When OAuth is enabled but <see cref="TraconMcpOptions.OAuthCallbackBaseUri"/>
    /// is not set, or the server has no client id to present, the server must be skipped; this prevents an
    /// attempt to connect with a callback address that is not registered with the provider, or with no client id.
    /// </summary>
    public static bool RequiresUnconfiguredCallback(McpServerDefinition server, TraconMcpOptions mcpOptions)
        => server.OAuthEnabled
            && (mcpOptions.OAuthCallbackBaseUri is null || ResolveClientId(server, mcpOptions.OAuthCallbackBaseUri) is null);

    /// <summary>
    /// Whether a registration holds a client secret: a pre-registered client that names a configuration key for one.
    /// A configured key counts even while its value is empty, because the registration is a confidential client.
    /// </summary>
    /// <remarks>
    /// Such a secret was given to one authorization server (<see cref="McpServerDefinition.OAuthIssuer"/>), so a changed
    /// server is followed only for a client without a secret. While no server is recorded and no token is stored there
    /// is nothing to compare, and the secret goes to the server the MCP server names.
    /// </remarks>
    public static bool HoldsClientSecret(McpServerDefinition server)
        => server.OAuthClientRegistration == McpOAuthClientRegistration.PreRegistered
            && server.OAuthClientSecretConfigurationKey is { Length: > 0 };

    /// <summary>
    /// Builds the OAuth settings of a connection, for the background and the interactive path alike; the two
    /// differ in the authorization callback and in whether a changed authorization server is followed.
    /// </summary>
    /// <returns>
    /// The settings; <see langword="null"/> when OAuth is off, no callback base is configured, or the server has
    /// no client id to present.
    /// </returns>
    public static ClientOAuthOptions? BuildOAuthOptions(
        McpServerDefinition server,
        IConfiguration configuration,
        TraconMcpOptions mcpOptions,
        McpKeySpace keySpace,
        ReauthorizationTokenCache tokenCache,
        ILogger logger,
        Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>> authorizationCallback)
    {
        if (!server.OAuthEnabled
            || mcpOptions.OAuthCallbackBaseUri is not { } baseUri
            || ResolveClientId(server, baseUri) is not { } clientId)
        {
            return null;
        }

        // ClientMetadataDocumentUri and DynamicClientRegistration stay unset: with the id above, the SDK takes
        // neither path, and no setting of Tracon turns dynamic registration on.
        return new ClientOAuthOptions
        {
            ClientId = clientId,
            ClientSecret = ResolveClientSecret(server, configuration, keySpace, logger),
            Scopes = ParseScopes(server.OAuthScopes),
            RedirectUri = BuildCallbackUri(baseUri, server.Name),
            TokenCache = tokenCache,
            // The SDK's default choice, plus the check that the server is still the registration's own.
            AuthServerSelector = tokenCache.SelectAuthorizationServer,
            AuthorizationCallbackHandler = authorizationCallback,
        };
    }

    // Non-interactive path: if there is no valid token, this fails immediately, falls into
    // McpConnection.ConnectAsync's general "could not connect to server" catch, and that server's tools are not
    // listed in this refresh. Real authorization only happens through McpOAuthAuthorizationCoordinator (the
    // admin UI, /oauth/start).
    private static ClientOAuthOptions? BuildNonInteractiveOAuthOptions(
        McpServerDefinition server,
        IConfiguration configuration,
        TraconMcpOptions mcpOptions,
        McpKeySpace keySpace,
        ITokenCache tokenCache,
        ILogger logger)
        => BuildOAuthOptions(
            server,
            configuration,
            mcpOptions,
            keySpace,
            // No administrator is here to accept another authorization server, so none is followed.
            new ReauthorizationTokenCache(
                tokenCache,
                server.OAuthIssuer,
                McpAuthorizationFlow.Background,
                change => LogServerChange(server, change, logger)),
            logger,
            (_, _) => Task.FromException<AuthorizationResult?>(
                new InvalidOperationException(
                    $"MCP server '{server.Name}' requires OAuth authorization. " +
                    "Start the /oauth/start flow from the admin UI with 'Authorize'.")));

    private static void LogServerChange(McpServerDefinition server, McpAuthorizationServerChange change, ILogger logger)
        => logger.LogWarning(
            "The authorization server of MCP server '{ServerName}' changed from '{PreviousServer}' to '{CurrentServer}', " +
            "so its stored token is not used with it. Check that the new server is the right one, then select " +
            "'Authorize' on the server; for a registration with a client secret, first save it with the client id and " +
            "secret registered at the new server and with 'oauthIssuer' set to its address.",
            server.Name,
            McpAuthorizationServerChange.Describe(change.Previous),
            McpAuthorizationServerChange.Describe(change.Current));

    /// <summary>Resolves the OAuth client secret from configuration.</summary>
    /// <remarks>A client identified by a metadata document is public: it has no secret, whatever a row names.</remarks>
    public static string? ResolveClientSecret(
        McpServerDefinition server,
        IConfiguration configuration,
        McpKeySpace keySpace,
        ILogger logger)
    {
        if (server.OAuthClientRegistration != McpOAuthClientRegistration.PreRegistered
            || server.OAuthClientSecretConfigurationKey is not { Length: > 0 } key)
        {
            return null;
        }

        // 🚨 Same second layer as BuildHeaders.
        keySpace.Require(key, server, "oauthClientSecretConfigurationKey");

        if (configuration[key] is { Length: > 0 } value)
        {
            return value;
        }

        logger.LogWarning(
            "OAuth configuration key '{ConfigurationKey}' for MCP server '{ServerName}' is empty.",
            key,
            server.Name);

        return null;
    }

    /// <summary>Converts a space-separated scope string into a list.</summary>
    public static IEnumerable<string>? ParseScopes(string? scopes)
        => string.IsNullOrWhiteSpace(scopes)
            ? null
            : scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
