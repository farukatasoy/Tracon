using System.Text;

namespace Tracon;

/// <summary>
/// The name the installation shows on the wire: header names, the user agent of outgoing webhooks, the API key prefix,
/// the voice WebSocket sub-protocols, the AG-UI event names, the health check entry and the MCP implementation names.
/// </summary>
/// <remarks>
/// <para>
/// One value, <see cref="Name"/>, derives every name. Each derived name can also be set on its own; a value set on its
/// own wins over the derived one. The defaults reproduce the names Tracon always used, so an installation that sets
/// nothing sends exactly what it sent before.
/// </para>
/// <list type="table">
/// <listheader><term>Surface</term><description>Default (<c>Name = "tracon"</c>) and with <c>Name = "acme"</c></description></listheader>
/// <item><term>Headers</term><description><c>X-Tracon-Tenant</c>, <c>X-Tracon-Target-Tenant</c>, <c>X-Tracon-Signature</c> … → <c>X-Acme-Tenant</c>, <c>X-Acme-Target-Tenant</c>, <c>X-Acme-Signature</c> …</description></item>
/// <item><term>Webhook user agent</term><description><c>Tracon/1.0</c> → <c>Acme/1.0</c></description></item>
/// <item><term>API key prefix</term><description><c>ap_</c> → <c>acme_</c></description></item>
/// <item><term>Voice sub-protocols</term><description><c>tracon.voice.v1</c>, <c>tracon.token.</c> → <c>acme.voice.v1</c>, <c>acme.token.</c></description></item>
/// <item><term>AG-UI events</term><description><c>CUSTOM</c> event names <c>tracon.run</c>, <c>tracon.client_call_withheld</c>, <c>tracon.snapshot_unavailable</c> → <c>acme.run</c>, <c>acme.client_call_withheld</c>, <c>acme.snapshot_unavailable</c></description></item>
/// <item><term>Health check</term><description>the entry <c>AddTraconHealthChecks()</c> registers, <c>tracon</c> → <c>acme</c></description></item>
/// <item><term>MCP</term><description>server and client name <c>tracon</c> → <c>acme</c>; tool names <c>tracon_{agent}</c> → <c>acme_{agent}</c></description></item>
/// </list>
/// <para>
/// API keys are looked up by their hash, never by their prefix: a key issued before the prefix changed keeps working for a
/// caller the host's own authentication did not identify. For a caller it did identify, only a value with the prefix in
/// effect is judged as a key; an older value is the host's credential and is not looked up, so issue new keys and revoke
/// the old ones after a rename.
/// The path the endpoints are mapped under is a separate choice: pass the same name to <c>MapTracon</c>
/// (<c>MapTracon("/acme")</c>) so the addresses do not carry the old one.
/// </para>
/// <para>
/// The options are bound from <c>Tracon:Identity</c> with the rest of <see cref="TraconOptions"/>. The values are read when the host starts and are checked there; a value outside the rules below stops the host.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // appsettings.json
/// // { "Tracon": { "Identity": { "Name": "acme" } } }
///
/// builder.Services.AddTracon(builder.Configuration.GetSection("Tracon"));
/// app.MapTracon("/acme");
/// </code>
/// </example>
public sealed class TraconIdentityOptions
{
    /// <summary>The default <see cref="Name"/>.</summary>
    internal const string DefaultName = "tracon";

    /// <summary>The API key prefix the default name keeps.</summary>
    internal const string DefaultApiKeyPrefix = "ap_";

    /// <summary>The version the MCP implementation names carry when none is set.</summary>
    internal const string DefaultImplementationVersion = "1.0.0";

    /// <summary>
    /// Gets or sets the name every wire name derives from. Defaults to <c>tracon</c>. From 1 to 32 characters: an ASCII
    /// letter, then ASCII letters, digits and <c>-</c>.
    /// </summary>
    public string Name { get; set; } = DefaultName;

    /// <summary>
    /// Gets or sets the prefix of every header name, without the trailing <c>-</c>. Default <c>X-</c> and
    /// <see cref="Name"/> with each part capitalized: <c>acme-ai</c> gives <c>X-Acme-Ai</c>. From 1 to 48 characters:
    /// an ASCII letter, then ASCII letters, digits and <c>-</c>.
    /// </summary>
    public string? HeaderPrefix { get; set; }

    /// <summary>
    /// Gets or sets the prefix of the voice WebSocket sub-protocols, the AG-UI event names, the health check entry and the
    /// MCP names. Default <see cref="Name"/> in lower case. From 1
    /// to 32 characters: a lower-case ASCII letter, then lower-case ASCII letters, digits and <c>-</c>.
    /// </summary>
    public string? ProtocolPrefix { get; set; }

    /// <summary>
    /// Gets or sets the prefix of a new API key. Default <c>ap_</c> for the name <c>tracon</c>, otherwise
    /// <see cref="Name"/> in lower case with <c>-</c> written as <c>_</c>, and a trailing <c>_</c>; a name that would derive a
    /// prefix longer than 16 characters must set this. From 2 to 16
    /// characters: a lower-case ASCII letter, then lower-case ASCII letters, digits and <c>_</c>, ending in <c>_</c>.
    /// </summary>
    /// <remarks>
    /// A presented bearer value that starts with this prefix is always judged as an API key, even when the host's own
    /// authentication identified the caller: a revoked or mistyped key is refused instead of running with the
    /// caller's wider rights. Keys issued under an earlier prefix keep working, since a key is looked up by its hash.
    /// </remarks>
    public string? ApiKeyPrefix { get; set; }

    /// <summary>
    /// Gets earlier API key prefixes that the installation still judges as API keys even when the host's own
    /// authentication identified the caller. Empty by default.
    /// </summary>
    /// <remarks>
    /// After an installation changes <see cref="Name"/> or <see cref="ApiKeyPrefix"/>, adding the previous prefix here
    /// (for example <c>"ap_"</c>) ensures that a revoked or mistyped key carrying the old prefix is refused instead of
    /// being treated as the host's credential. Each entry follows the same format rule as <see cref="ApiKeyPrefix"/>.
    /// </remarks>
    public IList<string> LegacyApiKeyPrefixes { get; } = [];

    /// <summary>
    /// Gets or sets the <c>User-Agent</c> header of outgoing webhook deliveries. Default <see cref="Name"/> with each
    /// part capitalized and <c>/1.0</c>: <c>Acme/1.0</c>. Must be a valid <c>User-Agent</c> value.
    /// </summary>
    public string? UserAgent { get; set; }

    /// <summary>Gets or sets the name the MCP server reports in its <c>serverInfo</c>. Default the protocol prefix.</summary>
    /// <remarks>An <c>McpServerOptions.ServerInfo</c> the application sets itself wins.</remarks>
    public string? McpServerName { get; set; }

    /// <summary>Gets or sets the version the MCP server reports. Defaults to a fixed neutral version: the library build is not shown.</summary>
    public string? McpServerVersion { get; set; }

    /// <summary>Gets or sets the name the MCP client reports in its <c>clientInfo</c>. Default the protocol prefix.</summary>
    public string? McpClientName { get; set; }

    /// <summary>Gets or sets the version the MCP client reports. Defaults to a fixed neutral version: the library build is not shown.</summary>
    public string? McpClientVersion { get; set; }

    /// <summary>Gets the header prefix in effect, without the trailing <c>-</c>.</summary>
    public string EffectiveHeaderPrefix
        => HeaderPrefix is { Length: > 0 } prefix ? prefix.TrimEnd('-') : "X-" + Capitalize(Name);

    /// <summary>Gets the sub-protocol prefix in effect.</summary>
    /// <remarks>
    /// It also names the AG-UI <c>CUSTOM</c> events of a run's live signals: <c>&lt;prefix&gt;.citation</c>,
    /// <c>.content</c>, <c>.context</c> and <c>.tool.progress</c>, after the reserved custom types they carry.
    /// </remarks>
    public string EffectiveProtocolPrefix
        => ProtocolPrefix is { Length: > 0 } prefix ? prefix : Name.ToLowerInvariant();

    /// <summary>Gets the API key prefix in effect.</summary>
    public string EffectiveApiKeyPrefix
        => ApiKeyPrefix is { Length: > 0 } prefix
            ? prefix
            : string.Equals(Name, DefaultName, StringComparison.OrdinalIgnoreCase)
                ? DefaultApiKeyPrefix
                : Name.ToLowerInvariant().Replace('-', '_') + "_";

    /// <summary>Gets the webhook <c>User-Agent</c> in effect.</summary>
    public string EffectiveUserAgent
        => UserAgent is { Length: > 0 } userAgent ? userAgent : Capitalize(Name) + "/1.0";

    /// <summary>Gets the name of the header that names the caller's tenant (<c>X-Tracon-Tenant</c> by default).</summary>
    public string EffectiveTenantHeaderName => EffectiveHeaderPrefix + "-Tenant";

    /// <summary>Gets the name of the header a platform operator names another tenant in (<c>X-Tracon-Target-Tenant</c> by default).</summary>
    public string EffectiveTargetTenantHeaderName => EffectiveHeaderPrefix + "-Target-Tenant";

    /// <summary>Gets the name of the data subject export's count header (<c>X-Tracon-Unresolved-Conversations</c> by default).</summary>
    public string EffectiveUnresolvedConversationsHeaderName => EffectiveHeaderPrefix + "-Unresolved-Conversations";

    /// <summary>Gets the name of the webhook event header (<c>X-Tracon-Event</c> by default).</summary>
    public string EffectiveWebhookEventHeaderName => EffectiveHeaderPrefix + "-Event";

    /// <summary>Gets the name of the webhook delivery header (<c>X-Tracon-Delivery</c> by default).</summary>
    public string EffectiveWebhookDeliveryHeaderName => EffectiveHeaderPrefix + "-Delivery";

    /// <summary>
    /// Gets the name of the timestamp header of outgoing webhooks and inbound triggers (<c>X-Tracon-Timestamp</c> by default).
    /// </summary>
    public string EffectiveWebhookTimestampHeaderName => EffectiveHeaderPrefix + "-Timestamp";

    /// <summary>
    /// Gets the name of the signature header of outgoing webhooks and inbound triggers (<c>X-Tracon-Signature</c> by default).
    /// </summary>
    public string EffectiveWebhookSignatureHeaderName => EffectiveHeaderPrefix + "-Signature";

    /// <summary>Gets the voice WebSocket sub-protocol (<c>tracon.voice.v1</c> by default).</summary>
    public string EffectiveVoiceSubProtocol => EffectiveProtocolPrefix + ".voice.v1";

    /// <summary>Gets the prefix of the voice sub-protocol that carries the bearer token (<c>tracon.token.</c> by default).</summary>
    public string EffectiveVoiceTokenSubProtocolPrefix => EffectiveProtocolPrefix + ".token.";

    /// <summary>
    /// Gets the name of the AG-UI <c>CUSTOM</c> event that carries the run id, the first event after <c>RUN_STARTED</c>
    /// (<c>tracon.run</c> by default).
    /// </summary>
    public string EffectiveAGUIRunEventName => EffectiveProtocolPrefix + ".run";

    /// <summary>
    /// Gets the name of the AG-UI <c>CUSTOM</c> event that tells the front end a client tool call was held back
    /// (<c>tracon.client_call_withheld</c> by default). The run's own record keeps the custom type
    /// <see cref="RunEventCustomTypes.ClientCallWithheld"/>: that is a stored name, not a wire name.
    /// </summary>
    public string EffectiveAGUIClientCallWithheldEventName => EffectiveProtocolPrefix + ".client_call_withheld";

    /// <summary>Gets the MCP server name in effect.</summary>
    public string EffectiveMcpServerName
        => McpServerName is { Length: > 0 } name ? name : EffectiveProtocolPrefix;

    /// <summary>Gets the MCP client name in effect.</summary>
    public string EffectiveMcpClientName
        => McpClientName is { Length: > 0 } name ? name : EffectiveProtocolPrefix;

    /// <summary>The MCP server version in effect.</summary>
    internal string EffectiveMcpServerVersion
        => McpServerVersion is { Length: > 0 } version ? version : DefaultImplementationVersion;

    /// <summary>The MCP client version in effect.</summary>
    internal string EffectiveMcpClientVersion
        => McpClientVersion is { Length: > 0 } version ? version : DefaultImplementationVersion;

    /// <summary>The prefix of the MCP tool names the server publishes, when the server options do not set one.</summary>
    internal string EffectiveMcpToolNamePrefix => EffectiveProtocolPrefix;

    /// <summary>Capitalizes the first letter of every <c>-</c>-separated part and keeps the rest as written.</summary>
    private static string Capitalize(string name)
    {
        var builder = new StringBuilder(name.Length);
        var start = true;

        foreach (var ch in name)
        {
            builder.Append(start ? char.ToUpperInvariant(ch) : ch);
            start = ch == '-';
        }

        return builder.ToString();
    }
}
