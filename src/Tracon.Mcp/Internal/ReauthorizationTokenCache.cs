using ModelContextProtocol.Authentication;

namespace Tracon;

/// <summary>
/// The token cache one OAuth provider of the MCP SDK reads, and the choice of authorization server that
/// goes with it: it notices that the server the registration belongs to is no longer the one the MCP server names.
/// </summary>
/// <remarks>
/// <para>
/// The registration's server is the recorded one (<see cref="McpServerDefinition.OAuthIssuer"/>). A registration that
/// has none recorded is compared with the server its stored token came from. With neither, there is nothing to compare:
/// the provider goes to the server the MCP server names, with the client secret when the registration holds one, and
/// the first token records that server.
/// </para>
/// <para>
/// The SDK compares too, for an explicitly configured client id, but only with the stored token's server.
/// <see cref="SelectAuthorizationServer"/> selects the same server as the SDK's own default, the first of the list.
/// </para>
/// <para>
/// When a change is <em>followed</em>, the stored token is hidden from this provider until a new token is stored, so
/// the SDK starts a new authorization. Only an administrator's interactive flow follows: for a registration that holds
/// no client secret, or when the recorded server already is the new one, which an administrator set. The stored token is
/// never removed: a flow that is abandoned leaves it where it was.
/// </para>
/// <para>
/// When the change is not followed, no server is selected, so the SDK ends the flow before it sends anything to the
/// new server.
/// </para>
/// </remarks>
internal sealed class ReauthorizationTokenCache : ITokenCache
{
    private readonly ITokenCache _inner;
    private readonly string? _recorded;
    private readonly McpAuthorizationFlow _flow;
    private readonly Action<McpAuthorizationServerChange>? _changed;
    private readonly Func<string, CancellationToken, ValueTask>? _record;
    private volatile string? _storedAuthorizationServer;
    private volatile bool _hidden;
    private volatile McpAuthorizationServerChange? _change;

    /// <summary>Initializes the view of one provider.</summary>
    /// <param name="inner">The cache that holds the token.</param>
    /// <param name="recorded">The authorization server the registration belongs to; <see langword="null"/> when none is recorded.</param>
    /// <param name="flow">Who runs the flow, and what it may follow.</param>
    /// <param name="changed">Called when a change is seen; used to log it.</param>
    /// <param name="record">
    /// Records the server a new token came from when it is not the recorded one. Called before the token is stored: a
    /// failure ends the flow, and no token is kept for a server the registration does not name.
    /// </param>
    public ReauthorizationTokenCache(
        ITokenCache inner,
        string? recorded,
        McpAuthorizationFlow flow,
        Action<McpAuthorizationServerChange>? changed = null,
        Func<string, CancellationToken, ValueTask>? record = null)
    {
        ArgumentNullException.ThrowIfNull(inner);

        _inner = inner;
        _recorded = string.IsNullOrEmpty(recorded) ? null : recorded;
        _flow = flow;
        _changed = changed;
        _record = record;
    }

    /// <summary>Gets the change this view saw; <see langword="null"/> when it saw none.</summary>
    public McpAuthorizationServerChange? Change => _change;

    /// <inheritdoc />
    public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
    {
        if (_hidden)
        {
            return null;
        }

        var tokens = await _inner.GetTokensAsync(cancellationToken).ConfigureAwait(false);

        // Remembered: a later read that finds nothing does not make the server the token came from unknown.
        if (tokens?.AuthorizationServer is { } server)
        {
            _storedAuthorizationServer = server;
        }

        return _hidden ? null : tokens;
    }

    /// <inheritdoc />
    public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        if (_record is not null
            && tokens.AuthorizationServer is { Length: > 0 } issuer
            && (_recorded is null || !IsSameServer(_recorded, issuer)))
        {
            await _record(issuer, cancellationToken).ConfigureAwait(false);
        }

        await _inner.StoreTokensAsync(tokens, cancellationToken).ConfigureAwait(false);

        _storedAuthorizationServer = tokens.AuthorizationServer;
        _hidden = false;
    }

    /// <summary>
    /// The SDK's choice of authorization server (<c>ClientOAuthOptions.AuthServerSelector</c>).
    /// </summary>
    /// <param name="servers">The servers the MCP server names.</param>
    /// <returns>
    /// The first of them; <see langword="null"/> when it is not the registration's server and the change is not
    /// followed.
    /// </returns>
    public Uri? SelectAuthorizationServer(IReadOnlyList<Uri> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);

        var selected = servers.Count > 0 ? servers[0] : null;

        if (selected is null)
        {
            return null;
        }

        var recordedDiffers = _recorded is not null && !IsSameServer(_recorded, selected.OriginalString);

        // The SDK compares the address text as the token stored it, so this does too.
        var tokenDiffers = _storedAuthorizationServer is { } stored
            && !string.Equals(stored, selected.OriginalString, StringComparison.Ordinal);

        if (!recordedDiffers && !tokenDiffers)
        {
            return selected;
        }

        // A recorded server that is the new one was set by an administrator: the token is what is out of date.
        var follow = _flow switch
        {
            McpAuthorizationFlow.InteractiveWithoutSecret => true,
            McpAuthorizationFlow.InteractiveWithSecret => _recorded is not null && !recordedDiffers,
            _ => false,
        };

        var change = new McpAuthorizationServerChange(
            recordedDiffers ? _recorded! : _storedAuthorizationServer!,
            selected.OriginalString,
            follow);
        _change = change;
        _changed?.Invoke(change);

        if (!follow)
        {
            return null;
        }

        _hidden = true;

        return selected;
    }

    /// <summary>
    /// Whether two addresses name the same authorization server: the scheme and the host in any letter case, with or
    /// without the default port and the <c>/</c> of an address that has no path; the path as written.
    /// </summary>
    internal static bool IsSameServer(string left, string right)
        => string.Equals(left, right, StringComparison.Ordinal)
            || (Uri.TryCreate(left, UriKind.Absolute, out var leftUri)
                && Uri.TryCreate(right, UriKind.Absolute, out var rightUri)
                && leftUri.UserInfo.Length == 0
                && rightUri.UserInfo.Length == 0
                && string.Equals(leftUri.AbsoluteUri, rightUri.AbsoluteUri, StringComparison.Ordinal));
}

/// <summary>Who runs an OAuth flow, which decides whether a changed authorization server is followed.</summary>
internal enum McpAuthorizationFlow
{
    /// <summary>The background connection: nobody is there to accept another server.</summary>
    Background,

    /// <summary>An administrator's flow for a registration that holds no client secret.</summary>
    InteractiveWithoutSecret,

    /// <summary>
    /// An administrator's flow for a registration that holds a client secret, which was given to one server.
    /// </summary>
    InteractiveWithSecret,
}
