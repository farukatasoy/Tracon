using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenAI;

namespace Tracon;

/// <summary>
/// Builds an <see cref="OpenAIClient"/> that talks to an Azure OpenAI resource's
/// <c>/openai/v1/</c> endpoint and produces <see cref="IChatClient"/> instances
/// from model bindings.
/// </summary>
/// <remarks>
/// <para>
/// The factory returns a <strong>RAW</strong> client. The common pipeline
/// (<c>UseFunctionInvocation()</c>, <c>UseOpenTelemetry()</c>, content guard,
/// circuit breaker, extra resolution) is set up inside
/// <c>ModelProviderRegistry.CreateChatClient</c>.
/// When the loop was set up here, none of the wrapping layers could
/// see the tool-call turns.
/// </para>
/// <para>
/// <see cref="OpenAIClient"/> is built once and shared; it manages its own
/// HTTP connection pool. Building a new client on every call fragments the pool.
/// </para>
/// <para>
/// <strong>What Azure calls is a deployment name, not a model name.</strong>
/// The <see cref="ModelBinding.Model"/> field carries the deployment name for
/// this provider and goes into the <c>model</c> field of the request body:
/// <c>POST {endpoint}/openai/v1/chat/completions</c>.
/// The same model may be deployed under one name (e.g. <c>prod-gpt</c>) on one
/// resource and another (e.g. <c>gpt-mini-tr</c>) on another; the person who sets
/// up the resource chooses the name.
/// </para>
/// <para>
/// The provider supports <strong>one key</strong> inside
/// <see cref="ModelBinding.ProviderSettings"/>:
/// <see cref="AzureOpenAIProviderNames.StrictJsonSchemaSetting"/>. The Azure-only request fields
/// (data sources and the like) have no counterpart on the plain OpenAI client
/// this provider uses. When any other key arrives, the build stops with
/// an explicit error.
/// </para>
/// </remarks>
internal sealed class AzureOpenAIChatClientFactory
{
    /// <summary>The option the setup-time key is read from, as it is written in a failure.</summary>
    internal const string ApiKeyOptionName = nameof(AzureOpenAIProviderOptions) + "." + nameof(AzureOpenAIProviderOptions.ApiKey);

    private readonly OpenAIClient _client;
    private readonly Uri _endpoint;
    private readonly string? _defaultDeployment;
    private readonly ILoggerFactory? _loggerFactory;

    // One image generator for each deployment: what a tenant's factory hands out stays the same instance for the life of
    // the credential, so Core builds one telemetry ring around it.
#pragma warning disable MEAI001
    private readonly ConcurrentDictionary<string, IImageGenerator> _imageGenerators = new(StringComparer.Ordinal);
#pragma warning restore MEAI001

    /// <summary>Builds a new factory from options.</summary>
    /// <param name="options">The provider options.</param>
    /// <param name="loggerFactory">The logger factory passed to produced clients.</param>
    /// <param name="timeProvider">The clock the client's retry wait runs on; <see cref="TimeProvider.System"/> when omitted.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconException">
    /// <see cref="AzureOpenAIProviderOptions.Endpoint"/> is empty, or neither an API key
    /// nor a credential factory is given, or the API key contains a character an HTTP header cannot carry.
    /// </exception>
    /// <remarks>
    /// This is the setup-time key, so it is trimmed and checked before a header is built from it
    /// (<c>OutboundApiKey</c>). A credential factory wins over the key, and then the key is not read.
    /// </remarks>
    public AzureOpenAIChatClientFactory(AzureOpenAIProviderOptions options, ILoggerFactory? loggerFactory = null, TimeProvider? timeProvider = null)
        : this(options, SetupKey(options), loggerFactory, timeProvider)
    {
    }

    /// <summary>Builds a new factory from options and the setup-time key as it is sent.</summary>
    /// <param name="options">The provider options.</param>
    /// <param name="setupApiKey">
    /// The key, trimmed and checked; the one value the client is built with and the factory reports.
    /// <see langword="null"/> when a credential factory is given, because that credential is not a key.
    /// </param>
    /// <param name="loggerFactory">The logger factory passed to produced clients.</param>
    /// <param name="timeProvider">The clock the client's retry wait runs on.</param>
    private AzureOpenAIChatClientFactory(AzureOpenAIProviderOptions options, string? setupApiKey, ILoggerFactory? loggerFactory, TimeProvider? timeProvider)
        // The client is built first: Build has refused an empty endpoint by the time the address is read.
        : this(
            Build(options, setupApiKey, egressGuard: null, transport: null, timeProvider),
            V1Endpoint(options.Endpoint!),
            options.DefaultDeployment,
            loggerFactory)
    {
        SetupApiKey = setupApiKey;
    }

    /// <summary>Builds a new factory from a ready-made client.</summary>
    /// <param name="client">The client, already pointed at the resource's v1 endpoint.</param>
    /// <param name="v1Endpoint">The v1 address the client was built with; images post to it.</param>
    /// <param name="defaultDeployment">The name to use when no deployment name is given.</param>
    /// <param name="loggerFactory">The logger factory passed to produced clients.</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <see cref="FromClient"/> calls this constructor.
    /// </remarks>
    private AzureOpenAIChatClientFactory(
        OpenAIClient client,
        Uri v1Endpoint,
        string? defaultDeployment,
        ILoggerFactory? loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(client);

        _client = client;
        _endpoint = v1Endpoint;
        _defaultDeployment = Trim(defaultDeployment);
        _loggerFactory = loggerFactory;
    }

    /// <summary>Builds a new factory from a ready-made client.</summary>
    /// <param name="client">The client, already pointed at the resource's v1 endpoint.</param>
    /// <param name="resourceEndpoint">The resource address the client was built with, with or without the v1 suffix.</param>
    /// <param name="defaultDeployment">The name to use when no deployment name is given.</param>
    /// <param name="loggerFactory">The logger factory passed to produced clients.</param>
    /// <returns>The new factory.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="client"/> or <paramref name="resourceEndpoint"/> is <see langword="null"/>.
    /// </exception>
    /// <remarks>
    /// The model provider builds a tenant's own-credential factory this way: it
    /// creates the client for that credential, then wraps it here.
    /// </remarks>
    public static AzureOpenAIChatClientFactory FromClient(
        OpenAIClient client,
        Uri resourceEndpoint,
        string? defaultDeployment = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(resourceEndpoint);

        return new(client, V1Endpoint(resourceEndpoint), defaultDeployment, loggerFactory);
    }

    /// <summary>Produces a chat client for the given binding.</summary>
    /// <param name="binding">The model binding. <see cref="ModelBinding.Model"/> is the deployment name.</param>
    /// <returns>A chat client passed through the pipeline.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="binding"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconException">
    /// The deployment name cannot be resolved, or <see cref="ModelBinding.ProviderSettings"/>
    /// contains a key that is not in <see cref="AzureOpenAIProviderNames.SupportedSettings"/>, or a
    /// supported key with a value of the wrong type.
    /// </exception>
    public IChatClient CreateChatClient(ModelBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        var deployment = Trim(binding.Model) ?? _defaultDeployment
            ?? throw new ProviderSettingsValidationException(
                "The deployment name is empty and no default deployment is defined. In Azure OpenAI, " +
                $"the {nameof(ModelBinding)}.{nameof(ModelBinding.Model)} field is not a MODEL name — " +
                "it expects a DEPLOYMENT name defined in your Azure resource. Fill in the field or " +
                $"set the '{AzureOpenAIProviderOptions.SectionName}:{nameof(AzureOpenAIProviderOptions.DefaultDeployment)}' " +
                "option.");

        // Every key that is not in the supported list is rejected here and the
        // error is wrapped by AgentDefinitionCompiler into
        // TraconCompilationException. Silently ignoring it would leave the
        // user without the behavior they expected.
        ModelProviderSettings.Validate(
            binding,
            AzureOpenAIProviderNames.SettingsPrefix,
            AzureOpenAIProviderNames.SupportedSettings);

        var client = new AttachmentChatClient(
            _client.GetChatClient(deployment).AsIChatClient(),
            OpenAIAttachments.Map(binding.Provider, responsesApi: false));

        return ModelProviderSettings.ReadBoolean(binding, AzureOpenAIProviderNames.StrictJsonSchemaSetting) is true
            ? new OpenAIStrictResponseSchemaChatClient(client)
            : client;
    }

    /// <summary>Gets the key the setup-time client sends, as it is sent.</summary>
    /// <remarks>
    /// The trimmed value, read once: a service that refuses a key quotes what it received, so a second read of the
    /// option could name a different value. <see langword="null"/> for a factory built from a client and for one set
    /// up with a credential factory: the token of a managed credential is fetched while the client runs and is not a
    /// static secret. The model provider reports this as <see cref="IModelProvider.SetupApiKeys"/>.
    /// </remarks>
    internal string? SetupApiKey { get; }

    /// <summary>Reads the key set up at start, trimmed and checked.</summary>
    /// <param name="options">The provider options.</param>
    /// <returns>The key to send; <see langword="null"/> when nothing is left of it or a credential factory is given.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconException">The API key contains a character an HTTP header cannot carry.</exception>
    private static string? SetupKey(AzureOpenAIProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // A credential factory wins over the key, so a key that is never sent is neither judged nor reported.
        return options.CredentialFactory is null
            ? OutboundApiKey.Normalize(ApiKeyOptionName, options.ApiKey)
            : null;
    }

    /// <summary>Builds a client for an Azure OpenAI resource's v1 endpoint from options.</summary>
    /// <param name="options">The provider options.</param>
    /// <param name="egressGuard">
    /// When given, every connection this client opens passes through the
    /// outbound network guard. Supplied only for a tenant-supplied endpoint
    /// override; a setup-time endpoint is the operator's own decision and is
    /// written in code.
    /// </param>
    /// <param name="transport">
    /// Replaces the HTTP transport. Tests only: the Entra path refuses a
    /// non-HTTPS address, so a loopback server cannot carry it. Wins over
    /// <paramref name="egressGuard"/>.
    /// </param>
    /// <param name="timeProvider">The clock the client's retry wait runs on; <see cref="TimeProvider.System"/> when omitted.</param>
    /// <returns>The built client.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconException">
    /// <see cref="AzureOpenAIProviderOptions.Endpoint"/> is empty, or neither an API key
    /// nor a credential factory is given.
    /// </exception>
    /// <remarks>
    /// Azure's v1 API is the OpenAI wire protocol under
    /// <c>{endpoint}/openai/v1/</c>, so the plain <see cref="OpenAIClient"/> is
    /// enough: no <c>api-version</c> query string, and the deployment name is
    /// the request's <c>model</c> field. An API key travels as
    /// <c>Authorization: Bearer</c>; an Entra credential is wrapped in a
    /// <see cref="BearerTokenPolicy"/> for the <see cref="AzureOpenAIProviderOptions.Audience"/> scope.
    /// The key is used as it was stored: a tenant's key is masked wherever the text of its failure is shown,
    /// and the setup-time key goes through the constructor instead.
    /// </remarks>
    public static OpenAIClient CreateClient(
        AzureOpenAIProviderOptions options,
        EgressSocketGuard? egressGuard = null,
        PipelineTransport? transport = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        return Build(options, options.ApiKey, egressGuard, transport, timeProvider);
    }

    private static OpenAIClient Build(
        AzureOpenAIProviderOptions options,
        string? apiKey,
        EgressSocketGuard? egressGuard,
        PipelineTransport? transport,
        TimeProvider? timeProvider)
    {
        if (options.Endpoint is null)
        {
            throw new TraconException(
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.Endpoint)} is empty. " +
                "Azure OpenAI has no single global address; give your resource's address " +
                "in the `UseAzureOpenAI(endpoint, ...)` call or in the " +
                $"'{AzureOpenAIProviderOptions.SectionName}:{nameof(AzureOpenAIProviderOptions.Endpoint)}' " +
                "option.");
        }

        // Same retry policy as the OpenAI package: a Retry-After above a minute is ignored, not obeyed.
        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = V1Endpoint(options.Endpoint),
            RetryPolicy = new OpenAIBoundedRetryPolicy(timeProvider, options.MaxRetries),
        };

        // A failure inside a 200 answer (an error event of a stream) is a failure of the call. Outside the retry loop.
        clientOptions.AddPolicy(OpenAIAnswerErrorPolicy.Instance, PipelinePosition.PerCall);

        // 🚨 Same family as OpenAIClientOptions: the hook is
        // ClientPipelineOptions.Transport, not an HttpClient property.
        if (egressGuard is not null)
        {
            // Infinite on purpose: these SDKs apply their own per-request
            // network timeout (NetworkTimeout / ClientOptions.Timeout), and a
            // second bound here would race with it.
            clientOptions.Transport = new HttpClientPipelineTransport(egressGuard.CreateHttpClient(Timeout.InfiniteTimeSpan));
        }

        if (transport is not null)
        {
            clientOptions.Transport = transport;
        }

        if (options.Timeout is { } timeout)
        {
            clientOptions.NetworkTimeout = timeout;
        }

        // The credential factory OVERRIDES the key: when both are given, the
        // managed credential is the safer choice, and silently falling back to
        // the key would be wrong.
        if (options.CredentialFactory is { } credentialFactory)
        {
            var credential = credentialFactory()
                ?? throw new TraconException(
                    $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.CredentialFactory)} " +
                    "returned null. The factory must always produce a credential.");

            var scope = string.IsNullOrWhiteSpace(options.Audience)
                ? AzureOpenAIProviderHealthCheck.DefaultAudience
                : options.Audience;

            // 🚨 OPENAI001: the OpenAI library marks this constructor experimental.
            // It is the only way to give an OpenAI client an Entra credential, and
            // Microsoft's own Azure OpenAI v1 guidance uses it. The suppression is
            // confined to this one call (the key path below uses the stable
            // constructor). If an OpenAI upgrade renames or removes it, the build
            // breaks right here; a consumer who floats OpenAI above the tested
            // version still sees the failure only at run time, on this path.
#pragma warning disable OPENAI001
            return new OpenAIClient(new BearerTokenPolicy(credential, scope), clientOptions);
#pragma warning restore OPENAI001
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new TraconException(
                $"{nameof(AzureOpenAIProviderOptions)}.{nameof(AzureOpenAIProviderOptions.ApiKey)} is empty and " +
                $"{nameof(AzureOpenAIProviderOptions.CredentialFactory)} is not defined. " +
                "Give the key in the `UseAzureOpenAI(endpoint, apiKey)` call, " +
                $"define the '{AzureOpenAIProviderOptions.SectionName}:{nameof(AzureOpenAIProviderOptions.ApiKey)}' " +
                "option, or give a " +
                $"{nameof(AzureOpenAIProviderOptions.CredentialFactory)} for a managed credential.");
        }

        return new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
    }

    /// <summary>Points a resource address at its v1 data-plane endpoint.</summary>
    /// <param name="resourceEndpoint">The resource address, with or without the <c>openai/v1</c> suffix.</param>
    /// <returns>The address ending in <c>/openai/v1/</c>; the suffix is never added twice.</returns>
    /// <remarks>
    /// <c>internal</c>: unit tests verify the combination without a network call.
    /// A path prefix in front of the resource (a gateway) is kept.
    /// </remarks>
    internal static Uri V1Endpoint(Uri resourceEndpoint)
    {
        const string V1Suffix = "openai/v1/";

        // The path only: a query string or fragment on the address must not end up
        // in front of the suffix.
        var text = resourceEndpoint.GetLeftPart(UriPartial.Path);

        if (!text.EndsWith('/'))
        {
            text += "/";
        }

        return text.EndsWith("/" + V1Suffix, StringComparison.OrdinalIgnoreCase)
            ? new Uri(text, UriKind.Absolute)
            : new Uri(text + V1Suffix, UriKind.Absolute);
    }

    /// <summary>Creates an image generator that shares this factory's Azure OpenAI client.</summary>
    /// <param name="deploymentName">The Azure image deployment name.</param>
    /// <returns>The native Microsoft.Extensions.AI image generator.</returns>
#pragma warning disable MEAI001
    internal IImageGenerator CreateImageGenerator(string deploymentName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deploymentName);

        // Not GetImageClient(deploymentName).AsIImageGenerator(): a host that constructs an
        // ImageClient cannot be published with Native AOT (see OpenAIPipelineImageGenerator).
        return new OpenAIPipelineImageGenerator(_client, _endpoint, deploymentName, AzureOpenAIProviderNames.AzureOpenAI);
    }

    /// <summary>Returns the image generator this factory keeps for a deployment, creating it the first time.</summary>
    /// <param name="deploymentName">The Azure image deployment name.</param>
    /// <returns>The same generator for the same deployment.</returns>
    internal IImageGenerator SharedImageGenerator(string deploymentName)
        => _imageGenerators.GetOrAdd(deploymentName, static (name, factory) => factory.CreateImageGenerator(name), this);
#pragma warning restore MEAI001

    /// <summary>Gets the pipeline and the address image generation posts to.</summary>
    /// <returns>The pair of this factory's client.</returns>
    internal OpenAIPipelineTarget ImageTarget() => OpenAIPipelineTarget.Of(_client, _endpoint);

    private static string? Trim(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
