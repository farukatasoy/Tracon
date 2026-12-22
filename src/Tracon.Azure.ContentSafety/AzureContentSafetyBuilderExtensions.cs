using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Extensions that add the Azure AI Content Safety guard to the Tracon chain.</summary>
public static class AzureContentSafetyBuilderExtensions
{
    /// <summary>
    /// Inspects the model calls of every provider with Azure AI Content Safety: Prompt Shields, text moderation and image
    /// moderation.
    /// </summary>
    /// <param name="builder">The Tracon chain.</param>
    /// <param name="configure">
    /// Settings applied after the <c>Tracon:ContentGuard:AzureContentSafety</c> section, so a value set here wins.
    /// </param>
    /// <returns>The continuation of the chain.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// Registers an <see cref="IContentGuard"/> for text and an <see cref="IMediaContentGuard"/> for images, both named
    /// <c>azure-content-safety</c>. Other registered guards keep running; a second call merges its settings and registers
    /// nothing twice. A missing endpoint or credential stops the host at start.
    /// </para>
    /// <para>
    /// The guard fails closed. A request that the service does not answer, after its retries, fails the run; a text too
    /// long to inspect and an image the service cannot read are blocked. Its Azure charges are not part of a run's cost.
    /// </para>
    /// <para>
    /// With <c>Tracon:ContentGuard:BufferStreamingOutput</c> off, every streamed frame is inspected on its own, so every
    /// frame costs a request to the service and an attack or harmful text split over two frames can pass.
    /// </para>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .AddAzureContentSafetyGuard(options =>
    ///        {
    ///            options.Endpoint = new Uri("https://my-resource.cognitiveservices.azure.com/");
    ///            options.ApiKeyConfigurationName = "Secrets:ContentSafetyKey";
    ///        });
    /// </code>
    /// </example>
    /// </remarks>
    public static ITraconBuilder AddAzureContentSafetyGuard(
        this ITraconBuilder builder,
        Action<AzureContentSafetyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var services = builder.Services;

        UnreadableConfigurationValidator.Add<AzureContentSafetyOptions>(services);

        // Bound once, before any configure action of this or a later call: the value written in code wins.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConfigureOptions<AzureContentSafetyOptions>, AzureContentSafetyOptionsSetup>(
                static provider => new AzureContentSafetyOptionsSetup(provider.GetService<IConfiguration>())));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<AzureContentSafetyOptions>, AzureContentSafetyOptionsValidator>(
                static provider => new AzureContentSafetyOptionsValidator(provider.GetService<IConfiguration>())));

        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.TryAddSingleton(static provider => new AzureContentSafetyMetrics(provider.GetService<IMeterFactory>()));
        services.TryAddSingleton(static provider => new AzureContentSafetyClient(
            provider.GetRequiredService<IOptions<AzureContentSafetyOptions>>().Value,
            provider.GetService<IConfiguration>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetRequiredService<AzureContentSafetyMetrics>(),
            provider.GetService<ILogger<AzureContentSafetyClient>>()));
        services.TryAddSingleton(static provider =>
        {
            var options = provider.GetRequiredService<IOptions<AzureContentSafetyOptions>>().Value;

            return new VerdictCache(
                options.VerdictCacheSize,
                options.VerdictCacheDuration,
                provider.GetService<TimeProvider>() ?? TimeProvider.System);
        });

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IContentGuard, AzureContentSafetyTextGuard>(
            static provider => new AzureContentSafetyTextGuard(
                provider.GetRequiredService<IOptions<AzureContentSafetyOptions>>().Value,
                provider.GetRequiredService<AzureContentSafetyClient>(),
                provider.GetRequiredService<VerdictCache>(),
                provider.GetRequiredService<AzureContentSafetyMetrics>())));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMediaContentGuard, AzureContentSafetyImageGuard>(
            static provider => new AzureContentSafetyImageGuard(
                provider.GetRequiredService<IOptions<AzureContentSafetyOptions>>().Value,
                provider.GetRequiredService<AzureContentSafetyClient>(),
                provider.GetRequiredService<VerdictCache>(),
                provider.GetRequiredService<AzureContentSafetyMetrics>())));

        return builder;
    }
}
