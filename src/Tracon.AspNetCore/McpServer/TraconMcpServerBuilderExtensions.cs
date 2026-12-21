using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tracon;

/// <summary>
/// Extensions that register the services needed to publish Tracon agents
/// as MCP tools.
/// </summary>
public static class TraconMcpServerBuilderExtensions
{
    /// <summary>
    /// Registers the MCP server services. The HTTP endpoint must still be
    /// connected separately with <c>app.MapTraconMcpServer(...)</c>.
    /// </summary>
    /// <param name="builder">The Tracon configuration chain.</param>
    /// <param name="configure">Options mutator.</param>
    /// <returns>The chain, for further configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// Registration happens HERE, not in <c>MapTraconMcpServer</c>: the MCP
    /// SDK's <c>AddMcpServer()</c> call operates on <see cref="IServiceCollection"/>
    /// and must happen BEFORE the application is <c>Build()</c>-ed. The
    /// `Map...` extensions only connect already-built services to HTTP.
    /// </para>
    /// <para>
    /// By default <strong>no agent is exposed</strong>. Exposing one
    /// requires an explicit choice via
    /// <see cref="TraconMcpServerOptions.ExposedAgents"/> or
    /// <see cref="TraconMcpServerOptions.ExposeAllAgents"/>.
    /// </para>
    /// <para>
    /// Also registers the MCP Tasks extension, gated OFF by default
    /// through <see cref="TraconMcpServerOptions.EnableTasks"/>: the
    /// execution-mode selector returns <see cref="McpTaskExecutionMode.Synchronous"/>
    /// when it is off, which is the SDK's own fast path back to today's
    /// behavior — <c>CreateTaskAsync</c> is never called. The task-provisioning
    /// filter (<see cref="McpTaskRunProvisioningFilter"/>) is still registered
    /// unconditionally; it is value-transparent when tasks are off, since it
    /// only replaces <see cref="CatalogToolCallHandler"/>'s own id-minting with
    /// an equivalent one handed down ambiently.
    /// </para>
    /// <para>
    /// Every <c>tools/call</c> that names an exposed agent is first put to the
    /// installation's <see cref="IRunAuthorizationHandler"/>
    /// (<see cref="McpRunAuthorizationFilter"/>), task mode or not.
    /// </para>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .UseOpenAI(apiKey)
    ///        .UsePostgreSql(connectionString)
    ///        .UseMcpServer(o => o.ExposedAgents.Add("asistan"));
    /// // ...
    /// app.MapTracon("/tracon");
    /// app.MapTraconMcpServer();
    /// </code>
    /// </example>
    /// </remarks>
#pragma warning disable MCPEXP002
#pragma warning disable MCPEXP005
    public static ITraconBuilder UseMcpServer(
        this ITraconBuilder builder,
        Action<TraconMcpServerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var services = builder.Services;

        services.AddOptions<TraconMcpServerOptions>();

        if (configure is not null)
        {
            services.Configure(configure);
        }

        // After every configure: a tool prefix the application named wins, otherwise the identity's applies.
        services.AddOptions<TraconMcpServerOptions>()
            .PostConfigure<IOptions<TraconOptions>>(static (options, core) => options.ApplyIdentity(core.Value.Identity));

        // Without a value the SDK reports the entry assembly's name and version, which names the host application and its
        // build. This fills only an empty value, so a ServerInfo the application sets itself wins whatever the order of
        // registration.
        services.AddOptions<McpServerOptions>()
            .Configure<IOptions<TraconOptions>>(static (options, core) => options.ServerInfo ??= new Implementation
            {
                Name = core.Value.Identity.EffectiveMcpServerName,
                Version = core.Value.Identity.EffectiveMcpServerVersion,
            });

        // Registered BEFORE .WithTasks(...) below: McpRequestFilters.CallToolWithAlternateFilters
        // runs in registration order, so this filter (which provisions the run
        // id every task-mode call will use) runs ahead of the Tasks
        // extension's own filter, which is exactly what CreateTaskAsync needs.
        services.Configure<McpServerOptions>(McpTaskRunProvisioningFilter.Register);

        // Registered AFTER the provisioning filter and inserted first, so it runs ahead of it: a call the installation's
        // IRunAuthorizationHandler refuses is answered before a run id is minted, a task is created or a row is opened.
        // It reads the caller from the request, so the accessor is registered with it.
        services.AddHttpContextAccessor();
        services.Configure<McpServerOptions>(McpRunAuthorizationFilter.Register);

        var taskStore = new RunBackedMcpTaskStore();
        services.AddSingleton(taskStore);

        var probe = new TraconMcpServerOptions();
        configure?.Invoke(probe);
        var skillsEnabled = probe.ExposeAllSkills || probe.ExposedSkills.Count > 0;

        var mcpBuilder = services.AddMcpServer()
            .WithHttpTransport()
            .WithListToolsHandler(CatalogToolListHandler.HandleAsync)
            .WithCallToolHandler(CatalogToolCallHandler.HandleAsync);

        if (skillsEnabled)
        {
            mcpBuilder
                .WithReadResourceHandler(CatalogSkillHandlers.ReadResourceAsync)
                .WithSkills(static skills =>
                {
                    skills.ListSkillsHandler = CatalogSkillHandlers.ListAsync;
                    skills.GetSkillHandler = CatalogSkillHandlers.GetAsync;
                });
        }

        mcpBuilder.WithTasks(taskStore, taskOptions => taskOptions.ExecutionModeSelector = SelectExecutionMode);

        return builder;
    }

    private static McpTaskExecutionMode SelectExecutionMode(RequestContext<ModelContextProtocol.Protocol.CallToolRequestParams> request)
    {
        var services = CatalogToolListHandler.RequireServices(request);
        var enabled = services.GetRequiredService<IOptionsMonitor<TraconMcpServerOptions>>().CurrentValue.EnableTasks;

        // A new expansion point defaults off, zero surprises.
        // Optional, not Required, once enabled: Required would break a client
        // that never opted into the tasks capability; Optional keeps today's
        // synchronous response for such a client while still letting a
        // task-aware client opt into polling (option A).
        return enabled ? McpTaskExecutionMode.Optional : McpTaskExecutionMode.Synchronous;
    }
}
#pragma warning restore MCPEXP005
#pragma warning restore MCPEXP002
