using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Tracon;

[Description("Tenant of the current request.")]
internal sealed record CurrentTenantResponse
{
    [Description("Tenant identifier: the tenant this request acts on. While a platform operator targets another tenant this is the target.")]
    public required string TenantId { get; init; }

    [Description("The caller's own tenant. Differs from tenantId only while the request targets another tenant.")]
    public required string OwnTenantId { get; init; }

    [Description("Whether this caller may target another tenant with the X-Tracon-Target-Tenant header: cross-tenant access is on, tenants are separated and the caller has platform authority.")]
    public required bool CanSwitchTenant { get; init; }

    [Description("The cross-tenant access mode in effect for this caller: the installation's mode when canSwitchTenant is true, Off otherwise.")]
    public required CrossTenantAccessMode CrossTenantAccess { get; init; }
}

[Description("Request to create/update a tenant record.")]
internal sealed record TenantRequest
{
    [Description("Name shown in the UI. If left empty, the key is used.")]
    public string? DisplayName { get; init; }
}

/// <summary>
/// Request to create/update an MCP server.
/// </summary>
/// <remarks>
/// <strong>There is no secret field.</strong> A credential header's value is
/// not sent; only the name of the configuration key the value is to be read
/// from is sent (<c>HeaderConfigurationKeys</c>). The value is resolved
/// through <c>IConfiguration</c> at runtime and is never written to the
/// database.
/// </remarks>
public sealed record McpServerRequest
{
    /// <summary>Description.</summary>
    public string? Description { get; init; }

    /// <summary>Server address. Only <c>http</c> and <c>https</c> are accepted.</summary>
    public required string Endpoint { get; init; }

    /// <summary>Transport mode.</summary>
    public McpTransportMode Transport { get; init; }

    /// <summary>
    /// Extra request headers, sent as given with every request to the server.
    /// The values are stored as plain text, so a header whose name looks like
    /// a credential (<c>Authorization</c>, <c>X-Api-Key</c>, <c>Cookie</c>, any
    /// name ending in <c>-key</c>) is rejected with <c>400</c>: declare it in
    /// <c>HeaderConfigurationKeys</c>. Send every header with its real
    /// value on each save: a response masks the values as <c>***</c>, and a
    /// value of <c>***</c> is rejected with <c>400</c>. Absent or
    /// <see langword="null"/> keeps the stored headers; <c>{}</c> removes them.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>
    /// Credential request headers, as a map from the header name to the NAME
    /// of the configuration key its value is read from, for example
    /// <c>{"X-Api-Key": "Tracon:McpSecrets:acme:SearchKey"}</c>. Every name must
    /// sit inside the caller's tenant key space. A response returns the map
    /// unmasked: it carries no value. Absent or <see langword="null"/> keeps the
    /// stored map; <c>{}</c> removes it.
    /// </summary>
    public IReadOnlyDictionary<string, string>? HeaderConfigurationKeys { get; init; }

    /// <summary>Whether the server is enabled.</summary>
    [DefaultValue(true)]
    public bool Enabled { get; init; } = true;

    /// <summary>Whether this server's tools require approval. Default <see langword="true"/>.</summary>
    [DefaultValue(true)]
    public bool RequiresApproval { get; init; } = true;

    /// <summary>
    /// Whether OAuth authentication is enabled. While on,
    /// <c>HeaderConfigurationKeys</c> may not name <c>Authorization</c>.
    /// </summary>
    /// <remarks>
    /// <c>[JsonPropertyName]</c> is given DELIBERATELY — same rationale as
    /// <see cref="McpServerDefinition.OAuthEnabled"/>: the camelCase policy
    /// produces an unexpected result for a name like "OAuth" that starts with
    /// two capital letters.
    /// </remarks>
    [JsonPropertyName("oauthEnabled")]
    public bool OAuthEnabled { get; init; }

    /// <summary>
    /// OAuth client identifier. Required when <c>oauthEnabled</c> is on with a pre-registered client, empty
    /// with a client ID metadata document.
    /// </summary>
    [JsonPropertyName("oauthClientId")]
    public string? OAuthClientId { get; init; }

    /// <summary>
    /// How Tracon identifies itself to the authorization server. Absent means a pre-registered client.
    /// </summary>
    [JsonPropertyName("oauthClientRegistration")]
    public McpOAuthClientRegistration OAuthClientRegistration { get; init; }

    /// <summary>
    /// Configuration key the OAuth client secret's value is read from. The
    /// value itself is not sent; only the key's name is.
    /// </summary>
    [JsonPropertyName("oauthClientSecretConfigurationKey")]
    public string? OAuthClientSecretConfigurationKey { get; init; }

    /// <summary>Space-separated list of OAuth scopes.</summary>
    [JsonPropertyName("oauthScopes")]
    public string? OAuthScopes { get; init; }

    /// <summary>OAuth authorization flow.</summary>
    [JsonPropertyName("oauthAuthorizationMode")]
    public McpOAuthAuthorizationMode OAuthAuthorizationMode { get; init; } = McpOAuthAuthorizationMode.AuthorizationCode;

    /// <summary>
    /// Address of the authorization server this registration belongs to. The first authorization that succeeds
    /// records it; set it to decide the server before that, or together with a client registered at another server.
    /// Absent or <see langword="null"/> keeps the stored address; an empty string removes it.
    /// </summary>
    [JsonPropertyName("oauthIssuer")]
    public string? OAuthIssuer { get; init; }
}

[Description("Result of an MCP tool refresh.")]
internal sealed record McpRefreshResponse
{
    [Description("Total number of tools available after the refresh.")]
    public required int ToolCount { get; init; }
}

[Description("Request to resolve an MCP prompt with arguments.")]
internal sealed record McpPromptArgumentsRequest
{
    [Description("Prompt arguments.")]
    public IReadOnlyDictionary<string, string>? Arguments { get; init; }
}

/// <summary>The client ID metadata document of one MCP server, as RFC 7591 names its members.</summary>
[Description("Client ID metadata document: what the authorization server reads about Tracon as a client.")]
internal sealed record McpOAuthClientMetadataResponse
{
    [JsonPropertyName("client_id")]
    [Description("The client id: the address of this document.")]
    public required string ClientId { get; init; }

    [JsonPropertyName("client_name")]
    [Description("Name the authorization server can show on its consent screen.")]
    public required string ClientName { get; init; }

    [JsonPropertyName("redirect_uris")]
    [Description("The only address the authorization server may redirect back to.")]
    public required IReadOnlyList<string> RedirectUris { get; init; }

    [JsonPropertyName("grant_types")]
    [Description("Grant types the client uses.")]
    public required IReadOnlyList<string> GrantTypes { get; init; }

    [JsonPropertyName("response_types")]
    [Description("Response types the client uses.")]
    public required IReadOnlyList<string> ResponseTypes { get; init; }

    [JsonPropertyName("token_endpoint_auth_method")]
    [Description("Token endpoint authentication of the client: none, it is a public client.")]
    public required string TokenEndpointAuthMethod { get; init; }

    [JsonPropertyName("token_endpoint_auth_methods_supported")]
    [Description("Token endpoint authentication methods the client supports.")]
    public required IReadOnlyList<string> TokenEndpointAuthMethodsSupported { get; init; }
}

[Description("Response for starting OAuth Mode 1.")]
internal sealed record McpOAuthStartResponse
{
    [Description("Authorization address the admin is redirected to.")]
    public required string AuthorizationUri { get; init; }

    [Description("Single-use state value generated for CSRF protection.")]
    public required string State { get; init; }
}

/// <summary>
/// Tool approval decision sent from the UI.
/// </summary>
/// <remarks>
/// The decision is carried in the body of the next run request. Microsoft
/// Agent Framework expects the approval response as a <c>ChatMessage</c>
/// content item; there is no separate "continue" endpoint, because approval
/// is the input to the next turn.
/// </remarks>
public sealed record ToolApprovalDecision
{
    /// <summary>
    /// Identifier of the approved request. This is the
    /// <c>ToolApprovalRequestContent.RequestId</c> value received in the stream.
    /// </summary>
    public required string RequestId { get; init; }

    /// <summary>Whether the call is approved.</summary>
    public required bool Approved { get; init; }

    /// <summary>Reason for the decision. Passed on to the model.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Whether the decision should be saved as a permanent rule ("don't ask
    /// again"). Meaningful only while <c>Approved</c> is <see langword="true"/>.
    /// </summary>
    public bool Remember { get; init; }

    /// <summary>
    /// Whether the permanent rule covers only a call with the same arguments.
    /// If <see langword="false"/>, it covers every call to the tool.
    /// </summary>
    public bool RememberArgumentsOnly { get; init; }
}

/// <remarks>
/// This is a separate creation path from the "remember this decision" rule
/// <see cref="ToolApprovalResolver"/> writes from the approve/reject flow — that
/// path fingerprints an exact call (<c>ArgumentsHash</c>); this one writes a
/// standing, admin-authored comparison instead. There is no free-text expression
/// field here — the code-only tools rule applies to the HTTP surface too.
/// </remarks>
[Description("Request to create a persistent, argument-conditioned approval rule.")]
internal sealed record ToolApprovalRuleRequest
{
    [Description("The agent the rule holds for. When empty it covers every agent of the tenant.")]
    public string? AgentName { get; init; }

    [Description("The tool the rule holds for.")]
    public required string ToolName { get; init; }

    [Description(
        "All conditions must match for the rule to apply (`AND`). An empty list\n" +
        "(the default) matches every call of the tool.")]
    public IReadOnlyList<ToolArgumentCondition> ArgumentConditions { get; init; } = [];
}
