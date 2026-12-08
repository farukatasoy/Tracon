using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Extensions that register Tracon with dependency injection.</summary>
public static partial class TraconServiceCollectionExtensions
{
    /// <summary>
    /// Adds Tracon to the host application builder and reads settings from
    /// the <c>Tracon</c> section.
    /// </summary>
    /// <param name="builder">The host application builder.</param>
    /// <returns>The configuration chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// The one call every Tracon application starts with. On its own it
    /// runs with in-memory stores and needs no database; a provider and a store
    /// are added to the chain it returns.
    /// </para>
    /// <para>
    /// <strong>Background loops.</strong> Two run by default: the job worker (<c>Tracon:Scheduling:Enabled</c> and
    /// <c>RunWorker</c>, both <see langword="true"/>) and the scan that closes expired approvals
    /// (<c>Tracon:Approvals:ExpirationEnabled</c>, <see langword="true"/>). Six are off until you turn them on: the
    /// run heartbeat and the reconciliation of interrupted runs (<c>Tracon:RunReconciliation:Enabled</c>), the canary
    /// auto-rollback, the model provider health probe, and the job queue depth and quota usage gauges. With a SQL
    /// provider the job worker leases from the database's own queue, which every process connected to that database
    /// shares: a host that connects to a shared database and has no <c>Tracon:Scheduling</c> section joins the
    /// queue. Set <c>Tracon:Scheduling:RunWorker</c> to <see langword="false"/> to keep a process out of it.
    /// </para>
    /// <example>
    /// <code>
    /// var builder = WebApplication.CreateBuilder(args);
    ///
    /// builder.AddTracon()
    ///        .UseOpenAI(builder.Configuration.GetSection(OpenAIProviderOptions.SectionName))
    ///        .UsePostgreSql(builder.Configuration.GetConnectionString("Tracon")!);
    /// </code>
    /// </example>
    /// </remarks>
    public static ITraconBuilder AddTracon(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Services.AddTracon(builder.Configuration.GetSection(TraconOptions.SectionName));
    }

    /// <summary>Adds Tracon to the service collection.</summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configurationSection">
    /// The <c>Tracon</c> section itself, usually
    /// <c>configuration.GetSection(TraconOptions.SectionName)</c>, not the configuration root.
    /// <see langword="null"/> reads no configuration: every <c>Tracon:*</c> setting is ignored and
    /// each option keeps its default until code changes it.
    /// </param>
    /// <returns>The configuration chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// Use this overload where only an <see cref="IServiceCollection"/> is in reach, such as a
    /// module that is not given the host builder. <see cref="AddTracon(IHostApplicationBuilder)"/>
    /// passes the <c>Tracon</c> section for you.
    /// </para>
    /// <para>
    /// All services are registered with <c>TryAdd</c>. If you register your own
    /// implementation <em>before</em> this call, yours wins; Tracon does not overwrite it.
    /// </para>
    /// <para>
    /// When no additional configuration is done, Tracon runs with
    /// in-memory stores and requires no database.
    /// </para>
    /// </remarks>
    public static ITraconBuilder AddTracon(
        this IServiceCollection services,
        IConfiguration? configurationSection = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // One hosted service runs every start-up check, and it is the first one Tracon registers: every gate has
        // passed before the first of Tracon's loops starts, so a refused start leaves no loop running.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TraconStartupChecks>());

        RegisterOptions(services, configurationSection);
        RegisterAuditChain(services, configurationSection);
        RegisterCoreInfrastructure(services);
        RegisterStorageAndJobs(services);
        RegisterCatalogAssembly(services);

        return new TraconBuilder(services);
    }

    /// <summary>
    /// Manually binds a configuration section to the settings object.
    /// </summary>
    /// <remarks>
    /// This method must also be extended when a new setting is added. In
    /// exchange, Tracon.Core stays reflection-free and AOT-compatible.
    /// </remarks>
    private static void Bind(IConfiguration section, TraconOptions options)
    {
        BindCoreFields(section, options);

        // Every sub-section is responsible for ITS OWN existence check. An
        // early return causes later sections to never be read at all when the
        // first one is undefined; measured: Observability was being silently
        // ignored in a configuration where RunRecording was not written.
        BindRunRecording(section.GetSection(nameof(TraconOptions.RunRecording)), options.RunRecording, options);
        BindObservability(section.GetSection(nameof(TraconOptions.Observability)), options.Observability, options);
        BindCircuitBreaker(section.GetSection(nameof(TraconOptions.CircuitBreaker)), options.CircuitBreaker, options);
        BindHealth(section.GetSection(nameof(TraconOptions.Health)), options.Health, options);
        BindAudit(section.GetSection(nameof(TraconOptions.Audit)), options.Audit);
        BindDeployment(section.GetSection(nameof(TraconOptions.Deployment)), options.Deployment, options);
        BindSkills(section.GetSection(nameof(TraconOptions.Skills)), options.Skills, options);
        BindAgentGraph(section.GetSection(nameof(TraconOptions.AgentGraph)), options.AgentGraph, options);
        BindAttachments(section.GetSection(nameof(TraconOptions.Attachments)), options.Attachments, options);
        BindPricing(section.GetSection(nameof(TraconOptions.Pricing)), options.Pricing, options);
        BindUtilityModel(section.GetSection(nameof(TraconOptions.UtilityModel)), options);
        BindValidation(section.GetSection(nameof(TraconOptions.Validation)), options.Validation, options);
        BindPreflight(section.GetSection(nameof(TraconOptions.Preflight)), options.Preflight, options);
        BindModelConcurrency(section.GetSection(nameof(TraconOptions.ModelConcurrency)), options.ModelConcurrency, options);
        BindTools(section.GetSection(nameof(TraconOptions.Tools)), options.Tools, options);
        BindAgentCache(section.GetSection(nameof(TraconOptions.AgentCache)), options.AgentCache, options);
        BindIdentity(section.GetSection(nameof(TraconOptions.Identity)), options.Identity);
    }
}
