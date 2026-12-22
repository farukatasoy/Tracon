using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace Tracon;

/// <summary>
/// Extensions that register tool discovery from remote MCP servers.
/// </summary>
public static class TraconMcpBuilderExtensions
{
    /// <summary>
    /// Registers the Model Context Protocol client. Tools from every registered
    /// and enabled MCP server are discovered and listed alongside the tools
    /// registered in code.
    /// </summary>
    /// <param name="builder">The Tracon configuration chain.</param>
    /// <returns>The chain, for further configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// <strong>Security boundary.</strong> Adding an MCP server means accepting
    /// tool definitions from an external source, and is a deliberate exception
    /// to the code-only tools rule ("tools are defined only in code"). It comes with the
    /// following safeguards:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>Only <em>remote</em> HTTP servers; there is no local process (stdio) transport.</description></item>
    ///   <item><description>MCP tools <strong>require approval</strong> by default.</description></item>
    ///   <item><description>A tool name already registered in code can never be hijacked by MCP.</description></item>
    /// <item>
    /// <description>The server definition carries no secret; the authentication value is resolved from configuration.</description>
    /// </item>
    /// <item>
    /// <description>Every call is written to the <c>tool_invocations</c> table with the source server name.</description>
    /// </item>
    /// </list>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .UseOpenAI(apiKey)
    ///        .UsePostgreSql(connectionString)
    ///        .UseMcp()
    ///        .UseUI();
    /// </code>
    /// </example>
    /// </remarks>
    public static ITraconBuilder UseMcp(this ITraconBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return UseMcpCore(builder, configure: null);
    }

    /// <summary>
    /// Registers the Model Context Protocol client with settings given in code.
    /// </summary>
    /// <param name="builder">The Tracon configuration chain.</param>
    /// <param name="configure">The option modifier.</param>
    /// <returns>The chain, for further configuration.</returns>
    /// <exception cref="ArgumentNullException">One of the parameters is <see langword="null"/>.</exception>
    public static ITraconBuilder UseMcp(
        this ITraconBuilder builder,
        Action<TraconMcpOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        return UseMcpCore(builder, configure);
    }

    /// <summary>
    /// Registers the MCP client, reading options from the <c>Tracon:Mcp</c> section.
    /// </summary>
    /// <param name="builder">The Tracon configuration chain.</param>
    /// <param name="configurationSection">
    /// The section options are read from. Typically
    /// <c>configuration.GetSection(TraconMcpOptions.SectionName)</c>.
    /// </param>
    /// <param name="configure">
    /// The option modifier that runs AFTER the section is bound. A value given
    /// in code overrides the value coming from configuration. Pass
    /// <see langword="null"/> when configuration alone is enough.
    /// </param>
    /// <returns>The chain, for further configuration.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="builder"/> or <paramref name="configurationSection"/>
    /// is <see langword="null"/>.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Configuration is provided <strong>explicitly</strong>; Tracon never
    /// reads <c>IConfiguration</c> on its own. This follows the no-surprises rule
    /// and stays consistent with the other <c>Use*</c>
    /// extensions in the repository.
    /// </para>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .UseMcp(builder.Configuration.GetSection(TraconMcpOptions.SectionName), configure: null);
    /// </code>
    /// </example>
    /// </remarks>
    public static ITraconBuilder UseMcp(
        this ITraconBuilder builder,
        IConfiguration configurationSection,
        Action<TraconMcpOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configurationSection);

        return UseMcpCore(builder, options =>
        {
            Bind(configurationSection, options);
            configure?.Invoke(options);
        });
    }

    private static ITraconBuilder UseMcpCore(
        ITraconBuilder builder,
        Action<TraconMcpOptions>? configure)
    {
        var services = builder.Services;

        // Validated at startup: RefreshInterval feeds the discovery loop's
        // delay, and a value it refuses stopped the host after startup.
        UnreadableConfigurationValidator.Add<TraconMcpOptions>(services);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<TraconMcpOptions>, TraconMcpOptionsValidator>());

        // The token store mode needs services that only the container knows: the check runs
        // where the options are validated at start, and a missing service stops the application.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<TraconMcpOptions>, McpOAuthTokenStoreValidator>());

        if (configure is not null)
        {
            services.Configure(configure);
        }

        // The name every connection reports comes from the installation's identity, not from the SDK's default (the
        // entry assembly's name and version).
        services.AddOptions<TraconMcpOptions>()
            .PostConfigure<IOptions<TraconOptions>>(static (options, core) => options.ClientInfo = new Implementation
            {
                Name = core.Value.Identity.EffectiveMcpClientName,
                Version = core.Value.Identity.EffectiveMcpClientVersion,
            });

        // The production decision this mode answers when the deployment declares more than one instance
        // (Tracon:Deployment:Instances).
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IProductionProfileCheck, InstanceMcpTokensProfileCheck>());

        services.TryAddSingleton(McpOAuthDistributedBackend.FromServices);
        services.TryAddSingleton<McpOAuthTokenCacheRegistry>();
        services.TryAddSingleton<McpToolCatalog>();

        // The registry is REPLACED, not added with TryAdd: AddTracon() runs
        // earlier in the chain and has already registered ToolRegistry. The new
        // registry wraps the old one; tools registered in code keep priority.
        //
        // 🚨 The inner registry is built through ToolRegistry.Create, not a
        // second hand-written construction. Create() also gates the
        // code-defined `generate_image` tool on TraconImageOptions; a
        // duplicated construction here previously skipped that gate, so an
        // enabled image tool silently disappeared whenever MCP was also
        // configured (measured 2026-08-23).
        services.Replace(ServiceDescriptor.Singleton<IToolRegistry>(static provider => new McpToolRegistry(
            ToolRegistry.Create(provider),
            provider.GetRequiredService<McpToolCatalog>(),
            provider.GetRequiredService<ITenantContext>())));

        services.TryAddSingleton<IMcpToolRefresher, McpToolRefresher>();

        // Mode A: AgentDefinitionCompiler (Tracon.Core) resolves this
        // factory as an optional dependency; if it is not registered, a
        // definition using McpResourceUris fails to compile.
        services.TryAddSingleton<IMcpResourceContextProviderFactory, McpResourceContextProviderFactory>();

        // Remote skills: the compiler adds this source to its one skill chain; without
        // it a definition that names McpSkills fails to compile.
        services.TryAddSingleton<IMcpSkillsSourceFactory, McpSkillsSourceFactory>();

        // Prompts/Resources and OAuth Mode 1: GovernanceEndpoints
        // (Tracon.AspNetCore) resolves these abstractions as optional
        // services; if not registered, the corresponding endpoints return 501.
        services.TryAddSingleton<IMcpPromptClient, McpPromptClient>();
        services.TryAddSingleton<IMcpResourceClient, McpResourceClient>();
        services.TryAddSingleton<IMcpSkillClient, McpSkillClient>();
        services.TryAddSingleton<IMcpOAuthCoordinator, McpOAuthAuthorizationCoordinator>();

        services.TryAddGatedLoop<McpDiscoveryService>();

        return builder;
    }

    /// <summary>
    /// Manually binds the <c>Tracon:Mcp</c> section.
    /// </summary>
    /// <remarks>
    /// Manual binding is an AOT requirement: <c>Bind()</c> relies on
    /// reflection and produces <c>IL2026</c> + <c>IL3050</c>; in trimmed
    /// applications the options would silently stay empty.
    /// When a new option is added to <see cref="TraconMcpOptions"/>, it
    /// must also be added to this method; otherwise the option silently fails
    /// to bind.
    /// </remarks>
    private static void Bind(IConfiguration section, TraconMcpOptions options)
    {
        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(TraconMcpOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.TimeSpan(
            nameof(TraconMcpOptions.RefreshInterval),
            static o => o.RefreshInterval,
            static (o, v) => o.RefreshInterval = v);

        read.TimeSpan(
            nameof(TraconMcpOptions.StaleToolRetention),
            static o => o.StaleToolRetention,
            static (o, v) => o.StaleToolRetention = v);

        read.TimeSpan(
            nameof(TraconMcpOptions.ConnectionTimeout),
            static o => o.ConnectionTimeout,
            static (o, v) => o.ConnectionTimeout = v);

        read.Int32(
            nameof(TraconMcpOptions.MaxToolsPerServer),
            static o => o.MaxToolsPerServer,
            static (o, v) => o.MaxToolsPerServer = v);

        read.Int32(
            nameof(TraconMcpOptions.MaxResponseBytes),
            static o => o.MaxResponseBytes,
            static (o, v) => o.MaxResponseBytes = v);

        read.Boolean(
            nameof(TraconMcpOptions.EnableTasks),
            static o => o.EnableTasks,
            static (o, v) => o.EnableTasks = v);

        read.TimeSpan(
            nameof(TraconMcpOptions.TaskTimeout),
            static o => o.TaskTimeout,
            static (o, v) => o.TaskTimeout = v);

        read.TimeSpan(
            nameof(TraconMcpOptions.TaskMinPollInterval),
            static o => o.TaskMinPollInterval,
            static (o, v) => o.TaskMinPollInterval = v);

        read.TimeSpan(
            nameof(TraconMcpOptions.TaskMaxPollInterval),
            static o => o.TaskMaxPollInterval,
            static (o, v) => o.TaskMaxPollInterval = v);

        var progress = ConfigurationValueReader.For(
            section.GetSection(nameof(TraconMcpOptions.ToolProgress)), options.ToolProgress, options);

        progress.Boolean(
            nameof(McpToolProgressOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        progress.Int32(
            nameof(McpToolProgressOptions.MaxEventsPerCall),
            static o => o.MaxEventsPerCall,
            static (o, v) => o.MaxEventsPerCall = v);

        progress.TimeSpan(
            nameof(McpToolProgressOptions.MinInterval),
            static o => o.MinInterval,
            static (o, v) => o.MinInterval = v);

        read.Int32(
            nameof(TraconMcpOptions.MaxResourcesPerServer),
            static o => o.MaxResourcesPerServer,
            static (o, v) => o.MaxResourcesPerServer = v);

        read.Int32(
            nameof(TraconMcpOptions.MaxPromptsPerServer),
            static o => o.MaxPromptsPerServer,
            static (o, v) => o.MaxPromptsPerServer = v);

        read.Int32(
            nameof(TraconMcpOptions.MaxSkillsPerServer),
            static o => o.MaxSkillsPerServer,
            static (o, v) => o.MaxSkillsPerServer = v);

        read.Int32(
            nameof(TraconMcpOptions.MaxResourceBytesPerResource),
            static o => o.MaxResourceBytesPerResource,
            static (o, v) => o.MaxResourceBytesPerResource = v);

        read.Int32(
            nameof(TraconMcpOptions.MaxResourceBytesTotal),
            static o => o.MaxResourceBytesTotal,
            static (o, v) => o.MaxResourceBytesTotal = v);

        read.Uri(
            nameof(TraconMcpOptions.OAuthCallbackBaseUri),
            static o => o.OAuthCallbackBaseUri,
            static (o, v) => o.OAuthCallbackBaseUri = v);

        read.Enum<McpOAuthTokenStore>(
            nameof(TraconMcpOptions.OAuthTokenStore),
            static o => o.OAuthTokenStore,
            static (o, v) => o.OAuthTokenStore = v);

        read.TimeSpan(
            nameof(TraconMcpOptions.OAuthTokenSlidingLifetime),
            static o => o.OAuthTokenSlidingLifetime,
            static (o, v) => o.OAuthTokenSlidingLifetime = v);
    }
}
