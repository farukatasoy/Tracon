using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace Tracon;

/// <summary>
/// An open connection to a single remote MCP server; carries its discovered
/// tools and (for Mode A/B) its resource cache.
/// </summary>
internal sealed class McpConnection : IAsyncDisposable
{
    // The first protocol revision the Tasks extension's requests work on.
    private const string TasksRevision = "2026-07-28";

    // The longest first-request window while tasks are on (DiscoverProbeWindow).
    private static readonly TimeSpan LongestDiscoverProbe = TimeSpan.FromSeconds(30);

    // Process-wide: two connections never share a generation, not even the
    // connection that replaces a deleted server re-added with the same definition.
    private static long _lastGeneration;

    private readonly McpClient _client;

    // The host's clock: the limit of a resource read runs on it, as the connect and the list limits do.
    private readonly TimeProvider _timeProvider;

    // The host's limit of any tool call; it still bounds the request that opens a task (McpTaskTool).
    private readonly TimeSpan _toolTimeout;

    // The calls that follow a task: a closing connection stops them and waits until they have cancelled their tasks.
    private readonly McpOpenCalls _calls = new();

    // The names of the tools the client's tool cache holds on this connection's behalf (ListToolsAsync).
    private readonly HashSet<string> _cachedToolNames = new(StringComparer.Ordinal);
    private readonly string _serverName;
    private readonly bool _requiresApproval;

    // Kept from the most recent RefreshCatalogAsync/ConnectAsync call so that
    // Mode B (the read_resource tool) can access the logger and options of
    // the type at its own call time.
    private TraconMcpOptions _options;
    private ILogger _logger;

    // Resource cache: URI -> the last content read. A subscription only
    // invalidates this entry (Invalidated = true); the content is not
    // re-read immediately, it is fetched fresh on the next request
    private readonly Dictionary<string, CachedResource> _resourceCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _subscribedUris = new(StringComparer.Ordinal);
    private readonly List<IAsyncDisposable> _subscriptions = [];
    private readonly SemaphoreSlim _resourceGate = new(1, 1);
    private volatile bool _closed;

    private List<Resource> DeclaredResourceCache { get; set; } = [];

    // When the tool/resource list was last read successfully; null until the first
    // listing. A failed refresh keeps the list while it is younger than
    // TraconMcpOptions.StaleToolRetention.
    private DateTimeOffset? _listedAt;

    private McpConnection(
        McpClient client,
        string serverName,
        bool requiresApproval,
        string fingerprint,
        string sourceFingerprint,
        TraconMcpOptions options,
        ILogger logger,
        TimeSpan toolTimeout,
        TimeProvider timeProvider)
    {
        _client = client;
        _toolTimeout = toolTimeout;
        _timeProvider = timeProvider;
        _serverName = serverName;
        _requiresApproval = requiresApproval;
        _options = options;
        _logger = logger;
        FingerprintValue = fingerprint;
        SourceFingerprint = sourceFingerprint;
        Generation = Interlocked.Increment(ref _lastGeneration);
        Tools = [];
        Skills = new McpSkillServer(serverName, new McpSkillProtocol(client), () => _options, timeProvider, logger);
    }

    /// <summary>The fingerprint of the definition the connection was established from.</summary>
    public string FingerprintValue { get; }

    // The fingerprint would be a proxy for the embedded object, the
    // exact mistake already made once for the definition version.
    /// <summary>
    /// The identity of this connection instance, unique for the life of the process.
    /// </summary>
    /// <remarks>
    /// Every tool in <see cref="Tools"/> calls the server through this instance, so a
    /// compiled agent that holds one of them is only valid while this instance is the
    /// tenant's live connection. The compiled-agent cache key carries it.
    /// <see cref="FingerprintValue"/> cannot stand in for it: a server deleted and
    /// re-added with the same definition gets a new connection with the same
    /// fingerprint, and the old one is closed.
    /// </remarks>
    public long Generation { get; }

    /// <summary>
    /// The fingerprint of the endpoint this connection's tools come from
    /// (<see cref="ToolSourceFingerprint.ForEndpoint"/>). A standing approval rule
    /// records it and holds only while it stays the same.
    /// </summary>
    public string SourceFingerprint { get; }

    /// <summary>The tool registrations discovered from this server (remote tools + <c>read_resource</c> if present).</summary>
    public IReadOnlyList<TraconToolRegistration> Tools { get; private set; }

    /// <summary>The server's skills over this connection; the list cache lives and ends with the connection.</summary>
    public McpSkillServer Skills { get; }

    /// <summary>The capabilities reported by the server.</summary>
    public ServerCapabilities ServerCapabilities => _client.ServerCapabilities;

    /// <summary>Whether a call still needs this connection, so that closing it waits.</summary>
    public bool HasOpenCalls => _calls.HasLeases;

    /// <summary>Whether the server reports the <c>prompts</c> capability.</summary>
    public bool SupportsPrompts => ServerCapabilities.Prompts is not null;

    /// <summary>Whether the server reports the <c>resources</c> capability.</summary>
    public bool SupportsResources => ServerCapabilities.Resources is not null;

    // A tool is called as a task only when the installation turned tasks on and the server offers the extension on a
    // connection that can use it: tasks/get and tasks/cancel need the 2026-07-28 revision or later, and a server on an
    // older one may still name the extension.
    private bool CallsToolsAsTasks =>
        _options.EnableTasks
        && ServerCapabilities.Extensions?.ContainsKey(TasksProtocol.ExtensionId) == true
        && string.CompareOrdinal(_client.NegotiatedProtocolVersion, TasksRevision) >= 0;

    /// <summary>
    /// The fingerprint of the fields in the server definition that require
    /// the connection to be re-established.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>RequiresApproval</c> and the OAuth fields are <strong>included</strong>
    /// in the fingerprint: when any of them changes, the connection must be
    /// re-established. <c>Description</c> is not included; it does not affect
    /// the connection.
    /// </para>
    /// <para>
    /// <c>HeaderConfigurationKeys</c> enters as sorted <c>header=keyName</c>
    /// pairs — the key NAMES, never the resolved values, so a credential never
    /// sits in the fingerprint: rotating a value in configuration does not
    /// reconnect; a manual refresh does.
    /// </para>
    /// </remarks>
    public static string ComputeFingerprint(McpServerDefinition server)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{server.Endpoint}|{server.Transport}|" +
            $"{server.RequiresApproval}|{server.OAuthEnabled}|{server.OAuthClientRegistration}|{server.OAuthClientId}|" +
            $"{server.OAuthClientSecretConfigurationKey}|{server.OAuthScopes}|{server.OAuthAuthorizationMode}|{server.OAuthIssuer}|" +
            $"{string.Join(",", server.Headers.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => $"{pair.Key}={pair.Value}"))}|" +
            $"{string.Join(",", server.HeaderConfigurationKeys.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(static pair => $"{pair.Key}={pair.Value}"))}");
    }

    /// <summary>
    /// How long a server's first answer is waited for while tasks are on: half of the connection limit, at most
    /// <see cref="LongestDiscoverProbe"/> and at least the SDK's own window. The SDK gives its whole initialization 60
    /// seconds, so the older handshake that follows a silent first request keeps at least half of them.
    /// </summary>
    private static TimeSpan DiscoverProbeWindow(TimeSpan connectionTimeout, TimeSpan sdkWindow)
    {
        var half = connectionTimeout / 2 < LongestDiscoverProbe ? connectionTimeout / 2 : LongestDiscoverProbe;

        return half > sdkWindow ? half : sdkWindow;
    }

    /// <summary>
    /// Connects to the server and discovers its tools.
    /// </summary>
    /// <returns>
    /// The connection (<see langword="null"/> if it could not be established),
    /// and whether the connection attempt failed with a REAL network error
    /// (timeout, connection refused) or with a deliberate skip (<c>Unreachable</c>).
    /// </returns>
    public static async ValueTask<(McpConnection? Connection, bool Unreachable)> ConnectAsync(
        McpServerDefinition server,
        IConfiguration configuration,
        TraconMcpOptions options,
        ITokenCache tokenCache,
        ILoggerFactory loggerFactory,
        ILogger logger,
        EgressSocketGuard? egressGuard,
        McpKeySpace keySpace,
        TimeSpan toolTimeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (ShouldSkipConnection(server, options, logger))
        {
            return (null, false);
        }

        // The limit runs on the host's clock: a host that stands in for time moves it, a real one waits it out.
        using var limit = new CancellationTokenSource(options.ConnectionTimeout, timeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        try
        {
            var transportOptions = McpTransportFactory.BuildTransportOptions(
                server,
                configuration,
                options,
                keySpace,
                tokenCache,
                logger);
            var transport = McpTransportFactory.CreateTransport(transportOptions, egressGuard, loggerFactory, options.MaxResponseBytes);

            // Declaring the handler is what makes the SDK announce the elicitation capability (form mode
            // only: Tracon asks for fields, it does not open addresses). A server that never asks costs
            // nothing; one that asks gets an answer instead of a dropped call.
            var clientOptions = new McpClientOptions
            {
                ClientInfo = options.ClientInfo,
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = new McpElicitationHandler(server.Name, logger).HandleAsync,
                },
            };

            // Tasks need the protocol revision the SDK negotiates with its first request. A server that answers it
            // after the window is spoken to with the older handshake, and its tools are then called directly. With
            // tasks on, the window is longer than the SDK's (DiscoverProbeWindow) and runs on the host's clock.
            if (options.EnableTasks)
            {
                clientOptions.DiscoverProbeTimeout = DiscoverProbeWindow(options.ConnectionTimeout, clientOptions.DiscoverProbeTimeout);
                clientOptions.TimeProvider = timeProvider;
            }

            // 🚨 The connection is created on a clean execution context. The SDK's receive loop keeps the
            // context it was started in and delivers every request the server sends on its own, outside a
            // tool call, from there. A connection opened inside a run would otherwise carry that run's
            // ambient state into the loop of a connection that is shared by every run of the tenant, and an
            // old server's direct request would be answered on behalf of the wrong run.
            Task<McpClient> creating;

            using (ExecutionContext.SuppressFlow())
            {
                creating = Task.Run(
                    () => McpClient.CreateAsync(transport, clientOptions, loggerFactory, timeout.Token),
                    CancellationToken.None);
            }

            var client = await creating.ConfigureAwait(false);

            var connection = new McpConnection(
                client,
                server.Name,
                server.RequiresApproval,
                ComputeFingerprint(server),
                ToolSourceFingerprint.ForEndpoint(server.Endpoint),
                options,
                logger,
                toolTimeout,
                timeProvider);

            // A new connection has no earlier list to keep: anything but a listing fails it.
            var refresh = await connection.RefreshCatalogAsync(options, logger, timeProvider, cancellationToken).ConfigureAwait(false);

            if (refresh == McpCatalogRefresh.Listed)
            {
                return (connection, false);
            }

            await connection.DisposeAsync().ConfigureAwait(false);

            return (null, true);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            // A remote server crashing does not stop Tracon: that server's
            // tools drop out of the list, the others keep working. BUT this is
            // a REAL network error (timeout/connection refused) — the caller
            // must be able to tell this apart from "the server was deliberately
            // skipped".
            logger.LogWarning(
                ex,
                "MCP server '{ServerName}' ({Endpoint}) could not connect; its tools will not be listed in this refresh.",
                server.Name,
                server.Endpoint);

            return (null, true);
        }
    }

    /// <summary>Checks for conditions that require the connection attempt to never be made at all.</summary>
    private static bool ShouldSkipConnection(McpServerDefinition server, TraconMcpOptions options, ILogger logger)
    {
        if (!McpToolNaming.IsValidServerName(server.Name))
        {
            logger.LogWarning(
                "MCP server '{ServerName}' skipped: the name may contain only letters, digits, underscores, and hyphens. " +
                "Tool names are prefixed with the server name, so the provider enforces this constraint.",
                server.Name);

            return true;
        }

        if (!McpTransportFactory.IsRemoteHttp(server.Endpoint))
        {
            logger.LogWarning(
                "MCP server '{ServerName}' skipped: only http and https addresses are accepted. " +
                "Local process (stdio) transport is deliberately not supported.",
                server.Name);

            return true;
        }

        if (McpTransportFactory.RequiresUnconfiguredCallback(server, options))
        {
            if (options.OAuthCallbackBaseUri is null)
            {
                logger.LogWarning(
                    "MCP server '{ServerName}' skipped: OAuth is enabled but Tracon:Mcp:OAuthCallbackBaseUri " +
                    "is not set. Without a callback address, no redirect registered with the provider can be established.",
                    server.Name);
            }
            else
            {
                logger.LogWarning(
                    "MCP server '{ServerName}' skipped: it has no OAuth client id to present. A pre-registered client " +
                    "needs 'oauthClientId'; a client ID metadata document needs an HTTPS " +
                    "Tracon:Mcp:OAuthCallbackBaseUri. Tracon does not register a client dynamically.",
                    server.Name);
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// Re-reads the server's tool list and (if supported) resource list.
    /// </summary>
    /// <param name="options">The MCP options; <see cref="TraconMcpOptions.StaleToolRetention"/> decides whether a failed read keeps the last list.</param>
    /// <param name="logger">The logger a failed read is reported to.</param>
    /// <param name="timeProvider">The clock the age of the last list is measured with.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see cref="McpCatalogRefresh.Listed"/> when the read succeeded;
    /// <see cref="McpCatalogRefresh.Kept"/> when it failed and the last list is still
    /// young enough to keep; <see cref="McpCatalogRefresh.Failed"/> when it failed and the
    /// list was dropped.
    /// </returns>
    public async ValueTask<McpCatalogRefresh> RefreshCatalogAsync(
        TraconMcpOptions options,
        ILogger logger,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        _options = options;
        _logger = logger;

        // A refresh asks the server again, its skill list included.
        Skills.Invalidate();

        using var limit = new CancellationTokenSource(options.ConnectionTimeout, timeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        try
        {
            // The capability check is mandatory: if the server does not
            // declare tools, the request is never sent at all
            // ("Verified API").
            var toolRegistrations = ServerCapabilities.Tools is null
                ? []
                : await ListToolsAsync(options, logger, timeout.Token).ConfigureAwait(false);

            DeclaredResourceCache = SupportsResources
                ? await ListResourcesAsync(options, logger, timeout.Token).ConfigureAwait(false)
                : [];

            if (DeclaredResourceCache.Count > 0)
            {
                toolRegistrations.Add(CreateReadResourceTool());
            }

            Tools = toolRegistrations;
            _listedAt = timeProvider.GetUtcNow();

            return McpCatalogRefresh.Listed;
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            // One failed tools/list used to drop the server's tools at once, and
            // every agent that used them was refused until the next good refresh. The
            // connection is still registered with the same definition, so the tool
            // objects still call a live client; they are kept for a while. The same
            // objects keep the compiled-agent cache key, and the same endpoint keeps a
            // standing approval rule resolving.
            if (_listedAt is { } listedAt && timeProvider.GetUtcNow() - listedAt < options.StaleToolRetention)
            {
                logger.LogWarning(
                    ex,
                    "Could not read the tool/resource list of MCP server '{ServerName}'; keeping the list read at " +
                    "{ListedAt} until {KeptUntil} (Tracon:Mcp:StaleToolRetention).",
                    _serverName,
                    listedAt,
                    listedAt + options.StaleToolRetention);

                return McpCatalogRefresh.Kept;
            }

            logger.LogWarning(
                ex,
                "Could not read the tool/resource list of MCP server '{ServerName}'; the previous list was dropped.",
                _serverName);

            Tools = [];
            DeclaredResourceCache = [];

            return McpCatalogRefresh.Failed;
        }
    }

    /// <summary>Resolves a prompt's content with arguments.</summary>
    public async ValueTask<GetPromptResult> GetPromptAsync(
        string name,
        IReadOnlyDictionary<string, object?>? arguments,
        CancellationToken cancellationToken)
        => await _client.GetPromptAsync(name, arguments, options: null, cancellationToken).ConfigureAwait(false);

    /// <summary>Returns the resource list reported by the server (raw protocol type).</summary>
    public IReadOnlyList<Resource> DeclaredResources => DeclaredResourceCache;

    /// <summary>
    /// Mode A: reads a resource through the cache. Only declared URIs can be
    /// read; an accepted read subscribes to the resource (if supported) on
    /// first use.
    /// </summary>
    public async ValueTask<(McpOperationStatus Status, McpResourceContent? Content)> ReadDeclaredResourceAsync(
        string uri,
        int maxBytesPerResource,
        TraconMcpOptions options,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!SupportsResources)
        {
            return (McpOperationStatus.CapabilityUnsupported, null);
        }

        if (!DeclaredResourceCache.Exists(resource => string.Equals(resource.Uri, uri, StringComparison.Ordinal)))
        {
            return (McpOperationStatus.UriNotDeclared, null);
        }

        await _resourceGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_resourceCache.TryGetValue(uri, out var cached) && !cached.Invalidated)
            {
                return (McpOperationStatus.Ok, ToContent(uri, cached));
            }

            using var limit = new CancellationTokenSource(options.ConnectionTimeout, _timeProvider);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

            var result = await _client.ReadResourceAsync(uri, options: null, timeout.Token).ConfigureAwait(false);
            var fresh = BuildCacheEntry(result, maxBytesPerResource);
            _resourceCache[uri] = fresh;

            await EnsureSubscribedAsync(uri, logger, cancellationToken).ConfigureAwait(false);

            return (McpOperationStatus.Ok, ToContent(uri, fresh));
        }
        catch (McpProtocolException ex) when (ex.ErrorCode == McpErrorCode.ResourceNotFound)
        {
            return (McpOperationStatus.ItemNotFound, null);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Could not read resource '{Uri}' of MCP server '{ServerName}'.", uri, _serverName);

            return (McpOperationStatus.ConnectionFailed, null);
        }
        finally
        {
            _resourceGate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // First, so a call that fails because of what follows can say why: the client is about to be closed.
        _closed = true;

        Tools = [];
        DeclaredResourceCache = [];
        _resourceCache.Clear();

        foreach (var subscription in _subscriptions)
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }

        _subscriptions.Clear();
        _subscribedUris.Clear();

        // Calls that follow a task stop waiting and ask the server to cancel it, each request bounded; the client
        // stays open until they have.
        await _calls.DisposeAsync().ConfigureAwait(false);

        // _resourceGate is not disposed: a read that is inside the gate when the connection is closed still
        // releases it in its finally, and a closed gate would turn that Release into an ObjectDisposedException
        // that replaces the read's own status. It is a binary lock with no wait handle, so it holds nothing.
        await _client.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Subscribes if the server supports <c>resources.subscribe</c> and no
    /// subscription has been established for this URI yet. The only job of
    /// the subscription is to invalidate the cache entry when a notification
    /// arrives; the content is NOT re-read on notification.
    /// </summary>
    private async ValueTask EnsureSubscribedAsync(string uri, ILogger logger, CancellationToken cancellationToken)
    {
        if (ServerCapabilities.Resources?.Subscribe is not true || !_subscribedUris.Add(uri))
        {
            return;
        }

        try
        {
            var subscription = await _client
                .SubscribeToResourceAsync(uri, (_, _) => Invalidate(uri), options: null, cancellationToken)
                .ConfigureAwait(false);

            _subscriptions.Add(subscription);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            // Failing to subscribe does not fail the read: the resource
            // stays in the cache until the next run and is not invalidated.
            _subscribedUris.Remove(uri);
            logger.LogWarning(ex, "Could not subscribe to resource '{Uri}' of MCP server '{ServerName}'.", uri, _serverName);
        }
    }

    private ValueTask Invalidate(string uri)
    {
        if (_resourceCache.TryGetValue(uri, out var cached))
        {
            cached.Invalidated = true;
        }

        return ValueTask.CompletedTask;
    }

    private static McpResourceContent ToContent(string uri, CachedResource cached)
        => new()
        {
            Uri = uri,
            MimeType = cached.MimeType,
            Text = cached.Text,
            IsBinary = cached.IsBinary,
            ByteSize = cached.ByteSize,
            Truncated = cached.Truncated,
        };

    private static CachedResource BuildCacheEntry(ReadResourceResult result, int maxBytesPerResource)
    {
        var contents = result.Contents.FirstOrDefault();

        return contents switch
        {
            TextResourceContents text => BuildTextEntry(text, maxBytesPerResource),
            BlobResourceContents blob => new CachedResource
            {
                MimeType = blob.MimeType,
                Text = null,
                IsBinary = true,
                ByteSize = blob.DecodedData.Length,
                Truncated = false,
            },
            _ => new CachedResource { MimeType = null, Text = string.Empty, IsBinary = false, ByteSize = 0, Truncated = false },
        };
    }

    private static CachedResource BuildTextEntry(TextResourceContents text, int maxBytesPerResource)
    {
        var raw = text.Text ?? string.Empty;
        var byteSize = System.Text.Encoding.UTF8.GetByteCount(raw);

        var (trimmed, truncated) = TextTrimming.Trim(raw, maxBytesPerResource);

        return new CachedResource
        {
            MimeType = text.MimeType,
            Text = trimmed,
            IsBinary = false,
            ByteSize = byteSize,
            Truncated = truncated,
        };
    }

    private TraconToolRegistration CreateReadResourceTool()
    {
        var qualifiedName = $"{_serverName}_read_resource";

        var function = AIFunctionFactory.Create(
            ReadResourceToolBodyAsync,
            name: qualifiedName,
            description: $"Reads a resource declared by the '{_serverName}' MCP server. " +
                          "Only URIs present in the server's resource list are accepted.");

        return CreateRegistration(function, _serverName, _requiresApproval);
    }

    /// <summary>
    /// Builds the registration for a tool that comes from an MCP server. Every
    /// MCP-sourced registration goes through here, so the server name and the
    /// approval setting cannot be dropped on one path and kept on another.
    /// </summary>
    /// <param name="function">The tool, already named with its qualified name.</param>
    /// <param name="serverName">The configured server name; becomes <see cref="TraconToolRegistration.Source"/>.</param>
    /// <param name="requiresApproval">The server's approval setting.</param>
    /// <param name="timeout">The tool's own timeout; <see langword="null"/> takes the host's tool timeout.</param>
    /// <returns>The registration.</returns>
    internal static TraconToolRegistration CreateRegistration(
        AIFunctionDeclaration function,
        string serverName,
        bool requiresApproval,
        TimeSpan? timeout = null) =>
        new(function) { RequiresApproval = requiresApproval, Source = serverName, Timeout = timeout };

    [Description("Reads a declared MCP resource.")]
    private async Task<string> ReadResourceToolBodyAsync(
        [Description("The URI of the resource to read; must match one from the server's declared resource list.")]
        string uri,
        CancellationToken cancellationToken)
    {
        // A closed connection holds no declared resources, which read as "not among the resources declared": a message about
        // the server's list when the connection is what is gone.
        if (_closed)
        {
            throw new InvalidOperationException($"The connection to MCP server '{_serverName}' is closed, so '{uri}' was not read.");
        }

        var (status, content) = await ReadDeclaredResourceAsync(
            uri,
            _options.MaxResourceBytesPerResource,
            _options,
            _logger,
            cancellationToken).ConfigureAwait(false);

        return status switch
        {
            McpOperationStatus.Ok when content is { IsBinary: true } =>
                $"[binary content, {content.ByteSize} bytes, {content.MimeType ?? "unknown type"}]",
            McpOperationStatus.Ok => content?.Text ?? string.Empty,
            McpOperationStatus.UriNotDeclared =>
                throw new InvalidOperationException($"'{uri}' is not among the resources declared by server '{_serverName}'."),
            McpOperationStatus.CapabilityUnsupported =>
                throw new InvalidOperationException($"Server '{_serverName}' does not support reading resources."),
            McpOperationStatus.ItemNotFound =>
                throw new InvalidOperationException($"'{uri}' was not found on server '{_serverName}'."),
            _ => throw new InvalidOperationException($"'{uri}' could not be read."),
        };
    }

    /// <summary>
    /// Reads the server's tool list page by page and stops when <see cref="TraconMcpOptions.MaxToolsPerServer"/> is full.
    /// </summary>
    /// <param name="options">The MCP options; the tool limit.</param>
    /// <param name="logger">Where a dropped tool is reported.</param>
    /// <param name="cancellationToken">The cancellation token; the connection timeout reaches the read through it.</param>
    /// <returns>The registrations of the tools that were kept.</returns>
    /// <remarks>
    /// <para>
    /// The SDK's <c>ListToolsAsync(RequestOptions)</c> collects every page before it returns, so a server that kept
    /// handing out a next cursor filled memory (3 GB in ten seconds) before the limit was ever looked at. The pages are
    /// read here one at a time instead (<see cref="McpPaging"/>), and the read ends with the first tool past the limit: the
    /// cursor is not followed further and the rest of the list is never held. A single page is still read whole; only the
    /// number of pages is bounded, and the connection timeout bounds the time a server that sends nothing but unusable
    /// tools can take.
    /// </para>
    /// <para>
    /// The collecting overload also does two things for the transport that its page-level sibling does not: it fills the
    /// client's tool cache, which is how a <c>tools/call</c> finds the <c>x-mcp-header</c> annotations of its tool and
    /// sends their <c>Mcp-Param-*</c> headers, and it leaves out a tool whose annotations are not valid. Both are done
    /// here with <see cref="McpClient.AddKnownTools"/>, one tool at a time so that a single bad tool does not take the rest
    /// with it, and the entries of tools that left the list are removed once a list has been read to its end.
    /// </para>
    /// </remarks>
    private async ValueTask<List<TraconToolRegistration>> ListToolsAsync(
        TraconMcpOptions options,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var registrations = new List<TraconToolRegistration>();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        var tasks = CallsToolsAsTasks
            ? new McpTaskContext(
                _serverName,
                _toolTimeout,
                options.ConnectionTimeout,
                options.TaskMinPollInterval,
                options.TaskMaxPollInterval,
                _timeProvider,
                _calls,
                logger)
            : null;

        var progress = options.ToolProgress.Enabled
            ? new McpToolProgressSettings(
                options.ToolProgress.MaxEventsPerCall,
                options.ToolProgress.MinInterval,
                _timeProvider,
                logger)
            : null;

        await foreach (var tool in McpPaging.ToolsAsync(_client, cancellationToken).ConfigureAwait(false))
        {
            if (registrations.Count >= options.MaxToolsPerServer)
            {
                logger.LogWarning(
                    "MCP server '{ServerName}' exceeded the {Limit} tool limit; the excess is being dropped. " +
                    "The limit is changed with Tracon:Mcp:MaxToolsPerServer.",
                    _serverName,
                    options.MaxToolsPerServer);

                break;
            }

            if (McpToolNaming.TryQualify(_serverName, tool.Name) is not { } qualified)
            {
                logger.LogWarning(
                    "Tool '{ToolName}' of MCP server '{ServerName}' was skipped: the name may contain only " +
                    "letters, digits, underscores, and hyphens, and the server name, an underscore and the tool name " +
                    "together may be at most {MaxLength} characters.",
                    tool.Name,
                    _serverName,
                    McpToolNaming.MaxQualifiedNameLength);

                continue;
            }

            try
            {
                _client.AddKnownTools([tool]);
            }
            catch (ArgumentException)
            {
                // The tool's x-mcp-header annotations are not valid. The client has logged which and why.
                continue;
            }

            _cachedToolNames.Add(tool.Name);
            listed.Add(tool.Name);

            var discovered = new McpClientTool(_client, tool, serializerOptions: null).WithName(qualified);
            AIFunction remote = tasks is null ? discovered : new McpTaskTool(discovered, _client, tasks);

            // Progress is not asked for a call that may run as a task: the Tasks extension sends none for a task, and
            // a server that reports from inside one anyway may fail the task, because the request its token came with
            // is already answered.
            if (progress is not null && tasks is null)
            {
                remote = new McpProgressTool(remote, progress);
            }

            // The remote tool definition lives on the server, not in code,
            // and the server can change it at any time. This is why
            // approval defaults to required.
            registrations.Add(CreateRegistration(
                new McpElicitingTool(remote, _serverName, () => _closed),
                _serverName,
                _requiresApproval,
                tasks is null ? null : options.TaskTimeout));
        }

        // Only a list that was read to its end (or to the limit) says which tools are gone; a read that failed half-way
        // leaves the entries of the list it replaces in place, as the tools it keeps still call through them.
        var gone = _cachedToolNames.Where(name => !listed.Contains(name)).ToArray();

        if (gone.Length > 0)
        {
            _client.RemoveKnownTools(gone);
            _cachedToolNames.ExceptWith(gone);
        }

        return registrations;
    }

    /// <summary>Reads the server's resource list page by page and stops at <see cref="TraconMcpOptions.MaxResourcesPerServer"/>.</summary>
    /// <param name="options">The MCP options; the resource limit.</param>
    /// <param name="logger">Where a dropped resource is reported.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resources that were kept.</returns>
    private async ValueTask<List<Resource>> ListResourcesAsync(
        TraconMcpOptions options,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var (kept, exceeded) = await McpPaging
            .TakeAsync(McpPaging.ResourcesAsync(_client, cancellationToken), options.MaxResourcesPerServer)
            .ConfigureAwait(false);

        if (exceeded)
        {
            logger.LogWarning(
                "MCP server '{ServerName}' declared more than {Limit} resources; the excess is being dropped. " +
                "The limit is changed with Tracon:Mcp:MaxResourcesPerServer.",
                _serverName,
                options.MaxResourcesPerServer);
        }

        return kept;
    }

    private sealed class CachedResource
    {
        public required string? MimeType { get; init; }

        public required string? Text { get; init; }

        public required bool IsBinary { get; init; }

        public required int ByteSize { get; init; }

        public required bool Truncated { get; init; }

        public bool Invalidated { get; set; }
    }
}

/// <summary>The outcome of one <see cref="McpConnection.RefreshCatalogAsync"/> call.</summary>
internal enum McpCatalogRefresh
{
    /// <summary>The server listed its tools; the list is fresh.</summary>
    Listed,

    /// <summary>The listing failed; the last good list is still served (<see cref="TraconMcpOptions.StaleToolRetention"/>).</summary>
    Kept,

    /// <summary>The listing failed and the list was dropped.</summary>
    Failed,
}
