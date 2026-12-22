using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Extensions that add the Azure OpenAI provider to the Tracon chain.</summary>
public static class AzureOpenAIProviderExtensions
{
    /// <summary>Adds the Azure OpenAI provider by giving an endpoint and API key.</summary>
    /// <param name="builder">The Tracon chain.</param>
    /// <param name="endpoint">The Azure OpenAI resource's address.</param>
    /// <param name="apiKey">The resource's API key.</param>
    /// <param name="configure">An extra option modifier.</param>
    /// <returns>The continuation of the chain.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="builder"/>
    /// or
    /// <paramref name="endpoint"/>
    /// is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="apiKey"/> is empty.</exception>
    /// <remarks>
    /// To use a managed credential, use
    /// <see cref="UseAzureOpenAI(ITraconBuilder, Action{AzureOpenAIProviderOptions})"/>
    /// instead of this overload, and give <see cref="AzureOpenAIProviderOptions.CredentialFactory"/>.
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .UseAzureOpenAI(
    ///            new Uri(builder.Configuration["Tracon:Providers:AzureOpenAI:Endpoint"]!),
    ///            builder.Configuration["Tracon:Providers:AzureOpenAI:ApiKey"]!);
    /// </code>
    /// </example>
    /// </remarks>
    public static ITraconBuilder UseAzureOpenAI(
        this ITraconBuilder builder,
        Uri endpoint,
        string apiKey,
        Action<AzureOpenAIProviderOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        return builder.UseAzureOpenAI(options =>
        {
            options.Endpoint = endpoint;
            options.ApiKey = apiKey;
            configure?.Invoke(options);
        });
    }

    /// <summary>
    /// Adds the Azure OpenAI provider by reading options from the
    /// <c>Tracon:Providers:AzureOpenAI</c> section.
    /// </summary>
    /// <param name="builder">The Tracon chain.</param>
    /// <param name="configurationSection">
    /// The section to read options from. Typically
    /// <c>configuration.GetSection(AzureOpenAIProviderOptions.SectionName)</c>.
    /// </param>
    /// <returns>The continuation of the chain.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="builder"/>
    /// or
    /// <paramref name="configurationSection"/>
    /// is <see langword="null"/>.
    /// </exception>
    /// <remarks>
    /// <see cref="AzureOpenAIProviderOptions.CredentialFactory"/> cannot be read from
    /// configuration; call the <see cref="UseAzureOpenAI(ITraconBuilder, Action{AzureOpenAIProviderOptions})"/>
    /// overload afterward to set it in code.
    /// </remarks>
    public static ITraconBuilder UseAzureOpenAI(
        this ITraconBuilder builder,
        IConfiguration configurationSection)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configurationSection);

        return builder.UseAzureOpenAI(options => Bind(configurationSection, options));
    }

    /// <summary>Adds the Azure OpenAI provider by giving options in code.</summary>
    /// <param name="builder">The Tracon chain.</param>
    /// <param name="configure">The option modifier.</param>
    /// <returns>The continuation of the chain.</returns>
    /// <exception cref="ArgumentNullException">One of the parameters is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// This call registers exactly one provider: <see cref="AzureOpenAIProviderNames.AzureOpenAI"/>.
    /// </para>
    /// <para>
    /// Registration happens through <c>AddModelProvider(...)</c>; no existing
    /// service is <em>replaced</em>. When called more than
    /// once, the options are merged; the provider is registered only once.
    /// </para>
    /// </remarks>
    public static ITraconBuilder UseAzureOpenAI(
        this ITraconBuilder builder,
        Action<AzureOpenAIProviderOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var services = builder.Services;

        ProviderRegistrationCore.AddValidatedOptions<AzureOpenAIProviderOptions, AzureOpenAIProviderOptionsValidator>(services, configure);

        var alreadyRegistered = ProviderRegistrationCore.IsRegistered<AzureOpenAIChatClientFactory>(services);

        // One client, one HTTP connection pool. The setup builds it from the options, and from the key and the address a
        // configuration key names when the options name one.
        services.TryAddSingleton(static provider => AzureOpenAISetup.Create(
            provider.GetRequiredService<IOptions<AzureOpenAIProviderOptions>>().Value,
            provider.GetService<ILoggerFactory>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<IConfiguration>()));
        services.TryAddSingleton(static provider => provider.GetRequiredService<AzureOpenAISetup>().Initial);

        if (alreadyRegistered)
        {
            return builder;
        }

        // The provider is a service of its own: the image registration builds a tenant's generator from the factory its
        // chat calls use. The registry still sees the one instance.
        services.AddSingleton(static provider =>
        {
            var options = provider.GetRequiredService<IOptions<AzureOpenAIProviderOptions>>().Value;

            return new AzureOpenAIModelProvider(
                AzureOpenAIProviderNames.AzureOpenAI,
                provider.GetRequiredService<AzureOpenAIChatClientFactory>(),
                AzureOpenAIModelCatalog.Build(options),
                provider.GetService<ILogger<AzureOpenAIModelProvider>>(),
                healthCheckOptions: options,
                egressGuard: provider.GetService<EgressSocketGuard>(),
                timeProvider: provider.GetService<TimeProvider>(),
                liveSetup: provider.GetRequiredService<AzureOpenAISetup>().Live);
        });
        builder.AddModelProvider(static provider => provider.GetRequiredService<AzureOpenAIModelProvider>());

        return builder;
    }

    /// <summary>Manually binds a configuration section onto the options object.</summary>
    /// <remarks>
    /// <para>
    /// <c>Bind()</c> relies on reflection and produces <c>IL2026</c> + <c>IL3050</c>.
    /// When a new option is added, it must also be added to this method and to
    /// <see cref="AzureOpenAIProviderOptionsValidator"/>.
    /// </para>
    /// <para>
    /// <see cref="AzureOpenAIProviderOptions.CredentialFactory"/> is deliberately
    /// not bound: a delegate cannot be read from configuration, and choosing a
    /// credential is a decision made in code.
    /// </para>
    /// </remarks>
    internal static void Bind(IConfiguration section, AzureOpenAIProviderOptions options)
    {
        var read = ConfigurationValueReader.For(section, options);

        if (ProviderRegistrationCore.ReadEndpoint(section, nameof(AzureOpenAIProviderOptions.Endpoint)) is { } endpoint)
        {
            options.Endpoint = endpoint;
        }

        if (section[nameof(AzureOpenAIProviderOptions.ApiKey)] is { Length: > 0 } apiKey)
        {
            options.ApiKey = apiKey;
        }

        if (section[nameof(AzureOpenAIProviderOptions.ApiKeyConfigurationName)] is { Length: > 0 } apiKeyConfigurationName)
        {
            options.ApiKeyConfigurationName = apiKeyConfigurationName;
        }

        if (section[nameof(AzureOpenAIProviderOptions.EndpointConfigurationName)] is { Length: > 0 } endpointConfigurationName)
        {
            options.EndpointConfigurationName = endpointConfigurationName;
        }

        if (section[nameof(AzureOpenAIProviderOptions.DefaultDeployment)] is { Length: > 0 } defaultDeployment)
        {
            options.DefaultDeployment = defaultDeployment;
        }

        if (section[nameof(AzureOpenAIProviderOptions.Audience)] is { Length: > 0 } audience)
        {
            options.Audience = audience;
        }

        read.TimeSpan(
            nameof(AzureOpenAIProviderOptions.Timeout),
            static o => o.Timeout,
            static (o, v) => o.Timeout = v);

        read.Int32(
            nameof(AzureOpenAIProviderOptions.MaxRetries),
            static o => o.MaxRetries,
            static (o, v) => o.MaxRetries = v);

        read.Boolean(
            nameof(AzureOpenAIProviderOptions.StrictJsonSchema),
            static o => o.StrictJsonSchema,
            static (o, v) => o.StrictJsonSchema = v);

        ProviderRegistrationCore.BindModels(section.GetSection(nameof(AzureOpenAIProviderOptions.Models)), options.Models, options);
    }
}
