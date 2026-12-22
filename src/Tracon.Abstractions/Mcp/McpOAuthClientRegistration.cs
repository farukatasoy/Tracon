using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>
/// How Tracon identifies itself to the authorization server of an OAuth-protected MCP server.
/// </summary>
/// <remarks>
/// <para>
/// Tracon never registers a client dynamically (RFC 7591): that registration can return a client secret,
/// and Tracon does not create or store one. Every kind here hands the MCP client a client id of its own, so
/// the client library never has a reason to register one.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var server = new McpServerDefinition
/// {
///     Id = Guid.NewGuid(),
///     TenantId = "acme",
///     Name = "jira",
///     Endpoint = new Uri("https://mcp.example.com/mcp"),
///     OAuthEnabled = true,
///     OAuthClientRegistration = McpOAuthClientRegistration.ClientMetadataDocument,
/// };
/// </code>
/// </example>
[JsonConverter(typeof(JsonStringEnumConverter<McpOAuthClientRegistration>))]
public enum McpOAuthClientRegistration
{
    /// <summary>
    /// The client was registered with the provider by hand: <c>oauthClientId</c> names it, and
    /// <c>oauthClientSecretConfigurationKey</c> names its secret when the client is confidential.
    /// </summary>
    PreRegistered = 0,

    /// <summary>
    /// The client id is the HTTPS address of a client ID metadata document that Tracon publishes
    /// (<c>GET /api/mcp-servers/{name}/oauth/client-metadata</c>). The provider reads the document from that
    /// address, so nothing is registered in advance. The client is public: it has no secret, and
    /// <c>oauthClientId</c> and <c>oauthClientSecretConfigurationKey</c> stay empty.
    /// </summary>
    ClientMetadataDocument = 1,
}
