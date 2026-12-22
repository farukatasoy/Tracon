using ModelContextProtocol.Protocol;

namespace Tracon;

/// <summary>Options for connecting to remote MCP servers.</summary>
public sealed class TraconMcpOptions
{
    /// <summary>The default name of the configuration section.</summary>
    public const string SectionName = "Tracon:Mcp";

    /// <summary>
    /// Whether MCP tool discovery is on. When turned off, no server is
    /// connected to and only the tools registered in code are visible.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The refresh interval of the tool list. A remote server may change its
    /// tool definitions; discovery repeats at this interval.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a server's last good tool list is kept when a refresh cannot list
    /// its tools. The default is 15 minutes, three refreshes at the default interval.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A network blip on one <c>tools/list</c> call no longer takes a server's
    /// tools away: while the server stays registered with the same definition, its
    /// connection keeps serving the tools it last listed for this long after that
    /// listing, and agents that use them keep running. A call that reaches a server
    /// that is really down fails as a tool error, as it would during the next refresh
    /// interval. Once the time has passed, the next failed refresh drops the tools,
    /// and an agent that names one is refused because the tool is not registered.
    /// </para>
    /// <para>
    /// A server whose definition changes, or that is deleted or disabled, drops its
    /// tools at once; this setting only covers a failed listing of an unchanged
    /// server. <see cref="TimeSpan.Zero"/> drops them at the first failed listing.
    /// Must not be negative; a negative value fails at startup.
    /// </para>
    /// </remarks>
    public TimeSpan StaleToolRetention { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The upper time bound for connecting to a server and listing its tools.</summary>
    /// <remarks>Must be from one millisecond to about 49.7 days; any other value fails at startup.</remarks>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The maximum number of tools accepted from a single server. Tools
    /// beyond this limit are dropped and a warning is logged.
    /// </summary>
    /// <remarks>
    /// The remote server is treated as untrusted. An unbounded tool list
    /// would produce uncontrolled growth both in the model context and in
    /// the UI. Must be at least 1; any other value fails at startup.
    /// </remarks>
    public int MaxToolsPerServer { get; set; } = 100;

    /// <summary>
    /// The largest response, in bytes, a server may send. A larger response fails the call.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The SDK reads a response to its end and builds the whole message from it: a 20 MB tool result cost about 500 MB of
    /// memory before <see cref="TraconToolOptions.DefaultMaxOutputBytes"/> could trim it. A <c>text/event-stream</c> response is
    /// counted per event, since the stream a client keeps open for notifications has no end. A body that declares a larger
    /// length is refused without being read.
    /// </para>
    /// <para>
    /// Applies to a connection when it is opened, so a changed value reaches the next refresh that reconnects. Must be at
    /// least 1; tool results are trimmed to <see cref="TraconToolOptions.DefaultMaxOutputBytes"/> (1 MiB by default) after
    /// they arrive, so a limit below that trims nothing the server was allowed to send.
    /// </para>
    /// </remarks>
    public int MaxResponseBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// Whether a tool of a server that offers the MCP Tasks extension is called as a task. The default is <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When on, and the server declares the <c>io.modelcontextprotocol/tasks</c> extension on a connection that speaks the
    /// 2026-07-28 protocol revision or later, <c>tools/call</c> answers at once with a task id and Tracon polls
    /// <c>tasks/get</c> for the result. Every request stays short, so a proxy with a first-byte limit does not cut a
    /// long call. The run waits for the task and the model receives the same result a direct call gives. A server
    /// that does not offer the extension is called as before, and so is every server while this is off.
    /// </para>
    /// <para>
    /// While this is on, a connection waits for the server's first answer for half of <see cref="ConnectionTimeout"/>,
    /// at most 30 seconds and at least 5, before it falls back to the older handshake, which cannot run tasks.
    /// </para>
    /// <para>
    /// A tool called this way is bounded by <see cref="TaskTimeout"/> instead of
    /// <see cref="TraconToolOptions.DefaultTimeout"/>, which still bounds the request that opens the task. A run that is
    /// cancelled, a task that runs past <see cref="TaskTimeout"/> and a connection that closes (a changed, disabled or
    /// removed server, or a stopping host) send <c>tasks/cancel</c> to the server.
    /// </para>
    /// <para>
    /// A task is followed by the process that opened it; nothing about it is stored. If that process stops, the remote
    /// task keeps running until its own time-to-live ends.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .UseMcp(o =>
    ///        {
    ///            o.EnableTasks = true;
    ///            o.TaskTimeout = TimeSpan.FromMinutes(30);
    ///        });
    /// </code>
    /// </example>
    public bool EnableTasks { get; set; }

    /// <summary>
    /// The longest one tool call may take when it runs as a task. The default is 10 minutes.
    /// </summary>
    /// <remarks>
    /// Used only when <see cref="EnableTasks"/> is on. Past it the call ends with a tool timeout and the server is asked
    /// to cancel the task. Must be at least <see cref="TraconToolOptions.DefaultTimeout"/> and at most about 49.7 days;
    /// any other value fails at startup.
    /// </remarks>
    public TimeSpan TaskTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The shortest wait between two <c>tasks/get</c> requests. The default is 1 second.
    /// </summary>
    /// <remarks>
    /// A server suggests the wait in <c>pollIntervalMs</c>; Tracon keeps it between this value and
    /// <see cref="TaskMaxPollInterval"/>, and uses this value when the server suggests none. Used only when
    /// <see cref="EnableTasks"/> is on. Must be at least 100 milliseconds and no longer than
    /// <see cref="TaskMaxPollInterval"/>; any other value fails at startup.
    /// </remarks>
    public TimeSpan TaskMinPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest wait between two <c>tasks/get</c> requests. The default is 30 seconds.
    /// </summary>
    /// <remarks>
    /// Caps the wait a server suggests, so a server cannot make Tracon stop polling. Used only when
    /// <see cref="EnableTasks"/> is on. Must be at most about 49.7 days; any other value fails at startup.
    /// </remarks>
    public TimeSpan TaskMaxPollInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How the progress a server reports about a running tool call is recorded. On by default.
    /// </summary>
    /// <remarks>See <see cref="McpToolProgressOptions"/>. The values are read when a server's tool list is read.</remarks>
    public McpToolProgressOptions ToolProgress { get; } = new();

    /// <summary>
    /// The maximum number of resources accepted from a single server. Resources
    /// beyond this limit are dropped and a warning is logged.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The list is read page by page and the read stops at the first resource past the
    /// limit, so a server that never ends its list cannot fill memory. Only a declared
    /// resource can be read, so a resource past the limit is refused as not declared.
    /// A value below one keeps no resource.
    /// </para>
    /// </remarks>
    public int MaxResourcesPerServer { get; set; } = 1000;

    /// <summary>
    /// The maximum number of prompts accepted from a single server. Prompts beyond
    /// this limit are dropped and a warning is logged.
    /// </summary>
    /// <remarks>
    /// The list is read page by page and the read stops at the first prompt past the
    /// limit. A value below one keeps no prompt.
    /// </remarks>
    public int MaxPromptsPerServer { get; set; } = 100;

    /// <summary>
    /// The maximum number of skills accepted from a single server (the MCP Skills extension). Skills beyond
    /// this limit are dropped and a warning is logged.
    /// </summary>
    /// <remarks>
    /// The list is read page by page and the read stops at the first skill past the limit. It must be at least
    /// one; an agent that should read no remote skill names none. A skill's files are limited by
    /// <see cref="MaxResourceBytesPerResource"/>: a larger <c>SKILL.md</c> or resource is refused, not cut,
    /// because a cut file no longer matches its digest. A skill that declares more than 256 files is refused.
    /// </remarks>
    public int MaxSkillsPerServer { get; set; } = 100;

    /// <summary>
    /// The maximum number of bytes read from a single resource. In Mode A (<see cref="AgentDefinition.McpResourceUris"/>)
    /// content beyond this limit is trimmed; a file of a remote skill (<see cref="AgentDefinition.McpSkills"/>) over it is
    /// refused. Must be at least 1; any other value fails at startup.
    /// </summary>
    public int MaxResourceBytesPerResource { get; set; } = 64 * 1024;

    /// <summary>
    /// In Mode A, the total byte limit across all resources of an agent
    /// definition. Resources beyond this limit are trimmed; resources beyond
    /// the total limit are skipped entirely. Must be at least 1; any other value fails at startup.
    /// </summary>
    public int MaxResourceBytesTotal { get; set; } = 256 * 1024;

    /// <summary>
    /// The base URI of the OAuth Mode 1 (authorization code) callback
    /// addresses. Must already be registered with the provider. When
    /// <see langword="null"/>, no connection is made to a server with OAuth enabled, and
    /// <c>/oauth/start</c> answers that OAuth is not configured.
    /// </summary>
    /// <remarks>
    /// The callback address of a server is this address followed by
    /// <c>api/mcp-servers/{name}/oauth/callback</c>, and the client ID metadata document of a server with
    /// <see cref="McpOAuthClientRegistration.ClientMetadataDocument"/> is this address followed by
    /// <c>api/mcp-servers/{name}/oauth/client-metadata</c>; a document needs an HTTPS address. Include the path prefix Tracon is mapped under
    /// and end the address with a slash: <c>https://myapp.example.com/tracon/</c> for the default prefix.
    /// Without the slash the last path segment is replaced, and the provider redirects to an address
    /// that has no <c>/tracon</c>; the application does not start with such a value, and the message shows
    /// the address it would have become.
    /// </remarks>
    public Uri? OAuthCallbackBaseUri { get; set; }

    /// <summary>
    /// Where the OAuth tokens of the servers that use OAuth are kept. The default is
    /// <see cref="McpOAuthTokenStore.Memory"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With <see cref="McpOAuthTokenStore.Memory"/> a token lives in the memory of one process.
    /// With two instances, the instance that did not start an authorization cannot finish it,
    /// and the instance that did not obtain a token cannot use it.
    /// </para>
    /// <para>
    /// With <see cref="McpOAuthTokenStore.DistributedCache"/> the token is kept in the
    /// application's <c>IDistributedCache</c>, encrypted with <c>IContentProtector</c>; the
    /// encryption key stays in configuration and the token is never written to the Tracon
    /// database. The application does not start when no <c>IDistributedCache</c> is registered or
    /// content protection is off. A cache that lives in one process
    /// (<c>AddDistributedMemoryCache</c>) starts with a warning: it is not shared between instances.
    /// </para>
    /// <para>
    /// Every time the MCP client needs the token it reads the cache; the process keeps no copy,
    /// because a copy could refresh with a refresh token the provider has already replaced.
    /// </para>
    /// </remarks>
    public McpOAuthTokenStore OAuthTokenStore { get; set; }

    /// <summary>
    /// How long a token stays in the distributed cache without being read or written. The default is
    /// 30 days. It is used only by <see cref="McpOAuthTokenStore.DistributedCache"/>, but the value must be greater than
    /// zero in either mode.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the cache's sliding expiration: a read starts the time again, as does a write. A server
    /// that is switched on is read at every refresh interval, so its entry does not end. The entry of a
    /// server that was deleted ends after this time unless the refresh that notices the deletion
    /// removes it first. The entry of a server that stays switched off, and so is never read, ends too,
    /// and the server then asks for authorization again. The value is an estimate, not a measurement:
    /// a provider does not tell how long its refresh token lives. Must be greater than zero.
    /// </para>
    /// </remarks>
    public TimeSpan OAuthTokenSlidingLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// The <c>clientInfo</c> every connection reports: the identity's MCP client name and version
    /// (<c>Tracon:Identity</c>), so a server learns neither the host application nor the library build.
    /// </summary>
    internal Implementation ClientInfo { get; set; } = new()
    {
        Name = TraconIdentityOptions.DefaultName,
        Version = TraconIdentityOptions.DefaultImplementationVersion,
    };
}
