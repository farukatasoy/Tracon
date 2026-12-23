using ModelContextProtocol.Authentication;

namespace Tracon;

/// <summary>
/// The token cache one OAuth provider of the MCP SDK reads, and the choice of authorization server that
/// goes with it: it notices that the server a token came from is no longer the one the MCP server names.
/// </summary>
/// <remarks>
/// <para>
/// The SDK refuses such a change for an explicitly configured client id, by comparing the stored token's
/// authorization server with the one it selected. <see cref="SelectAuthorizationServer"/> selects the same
/// server as the SDK's own default, the first of the list, and only compares.
/// </para>
/// <para>
/// When the change is <em>followed</em> (the administrator's interactive flow, for a registration that holds no
/// client secret), the stored token is hidden from this provider until a new token is stored, so the SDK starts a
/// new authorization. The stored token is never removed: a flow that is abandoned leaves it where it was.
/// </para>
/// <para>
/// When the change is not followed, no server is selected, so the SDK ends the flow before it sends anything to the
/// new server.
/// </para>
/// <para>
/// A change is seen only against a stored token. With none to read (a new registration, a process that never held
/// one, a cache entry that ended or cannot be read) there is nothing to compare: the provider goes to the server the
/// MCP server names, with the client secret when the registration holds one.
/// </para>
/// </remarks>
internal sealed class ReauthorizationTokenCache : ITokenCache
{
    private readonly ITokenCache _inner;
    private readonly bool _follow;
    private readonly Action<McpAuthorizationServerChange>? _changed;
    private volatile string? _storedAuthorizationServer;
    private volatile bool _hidden;
    private volatile McpAuthorizationServerChange? _change;

    /// <summary>Initializes the view of one provider.</summary>
    /// <param name="inner">The cache that holds the token.</param>
    /// <param name="follow">Whether a changed authorization server is followed with a new authorization.</param>
    /// <param name="changed">Called when a change is seen; used to log it.</param>
    public ReauthorizationTokenCache(
        ITokenCache inner,
        bool follow,
        Action<McpAuthorizationServerChange>? changed = null)
    {
        ArgumentNullException.ThrowIfNull(inner);

        _inner = inner;
        _follow = follow;
        _changed = changed;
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

        await _inner.StoreTokensAsync(tokens, cancellationToken).ConfigureAwait(false);

        _storedAuthorizationServer = tokens.AuthorizationServer;
        _hidden = false;
    }

    /// <summary>
    /// The SDK's choice of authorization server (<c>ClientOAuthOptions.AuthServerSelector</c>).
    /// </summary>
    /// <param name="servers">The servers the MCP server names.</param>
    /// <returns>
    /// The first of them; <see langword="null"/> when it is not the one the stored token came from and the change
    /// is not followed.
    /// </returns>
    public Uri? SelectAuthorizationServer(IReadOnlyList<Uri> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);

        var selected = servers.Count > 0 ? servers[0] : null;

        // The SDK compares the address text as the token stored it, so this does too.
        if (selected is null
            || _storedAuthorizationServer is not { } stored
            || string.Equals(stored, selected.OriginalString, StringComparison.Ordinal))
        {
            return selected;
        }

        var change = new McpAuthorizationServerChange(stored, selected.OriginalString, _follow);
        _change = change;
        _changed?.Invoke(change);

        if (!_follow)
        {
            return null;
        }

        _hidden = true;

        return selected;
    }
}
