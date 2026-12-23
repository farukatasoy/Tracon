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

    /// <summary>Reads the section by hand, so the package stays AOT safe.</summary>
    /// <remarks>
    /// <see cref="AzureContentSafetyOptions.CredentialFactory"/> is not read: choosing a credential is a decision made in
    /// code.
    /// </remarks>
    internal static void Bind(IConfiguration section, AzureContentSafetyOptions options)
    {
        var read = ConfigurationValueReader.For(section, options);

        read.Uri(
            nameof(AzureContentSafetyOptions.Endpoint),
            static o => o.Endpoint,
            static (o, v) => o.Endpoint = v);

        if (section[nameof(AzureContentSafetyOptions.ApiKey)] is { Length: > 0 } apiKey)
        {
            options.ApiKey = apiKey;
        }

        if (section[nameof(AzureContentSafetyOptions.ApiKeyConfigurationName)] is { Length: > 0 } apiKeyConfigurationName)
        {
            options.ApiKeyConfigurationName = apiKeyConfigurationName;
        }

        if (section[nameof(AzureContentSafetyOptions.Audience)] is { Length: > 0 } audience)
        {
            options.Audience = audience;
        }

        read.Boolean(nameof(AzureContentSafetyOptions.PromptShields), static o => o.PromptShields, static (o, v) => o.PromptShields = v);
        read.Boolean(nameof(AzureContentSafetyOptions.TextModeration), static o => o.TextModeration, static (o, v) => o.TextModeration = v);
        read.Boolean(nameof(AzureContentSafetyOptions.ImageModeration), static o => o.ImageModeration, static (o, v) => o.ImageModeration = v);
        read.Int32(nameof(AzureContentSafetyOptions.SeverityThreshold), static o => o.SeverityThreshold, static (o, v) => o.SeverityThreshold = v);
        read.Int32(nameof(AzureContentSafetyOptions.HateThreshold), static o => o.HateThreshold, static (o, v) => o.HateThreshold = v);
        read.Int32(nameof(AzureContentSafetyOptions.SelfHarmThreshold), static o => o.SelfHarmThreshold, static (o, v) => o.SelfHarmThreshold = v);
        read.Int32(nameof(AzureContentSafetyOptions.SexualThreshold), static o => o.SexualThreshold, static (o, v) => o.SexualThreshold = v);
        read.Int32(nameof(AzureContentSafetyOptions.ViolenceThreshold), static o => o.ViolenceThreshold, static (o, v) => o.ViolenceThreshold = v);
        read.TimeSpan(nameof(AzureContentSafetyOptions.RequestTimeout), static o => o.RequestTimeout, static (o, v) => o.RequestTimeout = v);
        read.Int32(nameof(AzureContentSafetyOptions.MaxRetries), static o => o.MaxRetries, static (o, v) => o.MaxRetries = v);
        read.Int32(nameof(AzureContentSafetyOptions.MaxSegmentsPerText), static o => o.MaxSegmentsPerText, static (o, v) => o.MaxSegmentsPerText = v);
        read.Int32(nameof(AzureContentSafetyOptions.VerdictCacheSize), static o => o.VerdictCacheSize, static (o, v) => o.VerdictCacheSize = v);
        read.TimeSpan(nameof(AzureContentSafetyOptions.VerdictCacheDuration), static o => o.VerdictCacheDuration, static (o, v) => o.VerdictCacheDuration = v);
    }
}
