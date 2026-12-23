using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Builds a Google GenAI <see cref="Client"/> from settings and produces
/// <see cref="IChatClient"/> instances from model bindings.
/// </summary>
/// <remarks>
/// <para>
/// The factory returns a <strong>RAW</strong> client. The shared pipeline
/// (<c>UseFunctionInvocation()</c>, <c>UseOpenTelemetry()</c>, the content guard,
/// the circuit breaker, cost resolution) is built inside
/// <c>ModelProviderRegistry.CreateChatClient</c>.
/// When the loop was built here, no ring wrapped by the ledger could
/// see the tool call rounds.
/// </para>
/// <para>
/// The <see cref="Client"/> is built once and shared; it manages its own HTTP
/// connection pool. The factory implements <see cref="IDisposable"/>, so the
/// client closes when the container shuts down.
/// </para>
/// </remarks>
internal sealed class GoogleChatClientFactory : IDisposable
{
    /// <summary>The option the setup-time key is read from, as it is written in a failure.</summary>
    internal const string ApiKeyOptionName = nameof(GoogleProviderOptions) + "." + nameof(GoogleProviderOptions.ApiKey);

    private readonly bool _ownsClient;
    private readonly string? _defaultModel;
    private readonly ILoggerFactory? _loggerFactory;

    // One image generator per factory: what a tenant's factory hands out stays the same instance for the life of the
    // credential, so Core builds one telemetry ring around it.
#pragma warning disable MEAI001
    private IImageGenerator? _imageGenerator;
#pragma warning restore MEAI001

    /// <summary>Builds a new factory from settings.</summary>
    /// <param name="options">Provider settings.</param>
    /// <param name="loggerFactory">Logger factory passed to produced clients.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconException">
    /// <see cref="GoogleProviderOptions.ApiKey"/> is empty, or contains a character an HTTP header cannot carry.
    /// </exception>
    /// <remarks>
    /// This is the setup-time key, so it is trimmed and checked before a header is built from it
    /// (<c>OutboundApiKey</c>).
    /// </remarks>
    public GoogleChatClientFactory(GoogleProviderOptions options, ILoggerFactory? loggerFactory = null)
        : this(options, SetupKey(options), loggerFactory)
    {
    }

    /// <summary>Builds a new factory from settings and the setup-time key as it is sent.</summary>
    /// <param name="options">Provider settings.</param>
    /// <param name="setupApiKey">The key, trimmed and checked; the one value the client is built with and the factory reports.</param>
    /// <param name="loggerFactory">Logger factory passed to produced clients.</param>
    private GoogleChatClientFactory(GoogleProviderOptions options, string? setupApiKey, ILoggerFactory? loggerFactory)
        : this(Build(options, setupApiKey, egressGuard: null), options.DefaultModel, loggerFactory, ownsClient: true)
    {
        SetupApiKey = setupApiKey;
    }

    /// <summary>Builds a new factory from a ready-made client.</summary>
    /// <param name="client">Google GenAI client to use.</param>
    /// <param name="defaultModel">Model to use when no model name is given.</param>
    /// <param name="loggerFactory">Logger factory passed to produced clients.</param>
    /// <returns>The new factory.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The model provider builds a tenant's own-credential factory this way: it
    /// creates the client for that credential, then wraps it here. The lifetime
    /// of a client passed this way belongs to the <em>caller</em>; the factory
    /// does not close it.
    /// </remarks>
    public static GoogleChatClientFactory FromClient(Client client, string? defaultModel = null, ILoggerFactory? loggerFactory = null)
        => new(client, defaultModel, loggerFactory, ownsClient: false);

    private GoogleChatClientFactory(Client client, string? defaultModel, ILoggerFactory? loggerFactory, bool ownsClient)
    {
        ArgumentNullException.ThrowIfNull(client);

        Client = client;
        _ownsClient = ownsClient;
        _defaultModel = Trim(defaultModel);
        _loggerFactory = loggerFactory;
    }

    /// <summary>Gets the Google GenAI client this factory shares with every capability built from it.</summary>
    /// <remarks>
    /// The speech synthesizer calls the client's <c>Models</c> directly: Google.GenAI has no
    /// Microsoft.Extensions.AI text-to-speech adapter, and the client is built once with the
    /// key, the endpoint and the timeout the factory was given.
    /// </remarks>
    internal Client Client { get; }

    /// <summary>Produces a chat client for the given binding.</summary>
    /// <param name="binding">Model binding.</param>
    /// <returns>A chat client that has gone through the pipeline.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="binding"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconException">
    /// The model name cannot be resolved, or <see cref="ModelBinding.ProviderSettings"/>
    /// carries an unknown key or threshold value.
    /// </exception>
    public IChatClient CreateChatClient(ModelBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        var model = Trim(binding.Model) ?? _defaultModel
            ?? throw new ProviderSettingsValidationException(
                $"Model name is empty and no default model is defined. Fill in the " +
                $"{nameof(ModelBinding)}.{nameof(ModelBinding.Model)} field in the agent definition, or set " +
                $"'{GoogleProviderOptions.SectionName}:{nameof(GoogleProviderOptions.DefaultModel)}'.");

        // An unknown key is rejected here; the error is wrapped in
        // TraconCompilationException by AgentDefinitionCompiler and stops compilation.
        ModelProviderSettings.Validate(
            binding,
            GoogleProviderNames.SettingsPrefix,
            GoogleProviderNames.SupportedSettings);

        var safetySettings = GoogleSafetySettings.Read(binding);

        var thinkingBudget = ModelProviderSettings.ReadInt32(
            binding,
            GoogleProviderNames.ThinkingBudgetTokensSetting);

        var thinkingLevel = ReadThinkingLevel(binding);

        var includeThoughts = ModelProviderSettings.ReadBoolean(
            binding,
            GoogleProviderNames.ThinkingIncludeThoughtsSetting);

        // Gemini requires the budget in the [-1, 65535] range; -1 means "leave it to
        // the model", 0 means "off". An out-of-range value would be rejected at run
        // time by the request, so it is caught at compile time instead.
        if (thinkingBudget is { } budget && budget is < -1 or > 65535)
        {
            throw new ProviderSettingsValidationException(
                $"'{GoogleProviderNames.ThinkingBudgetTokensSetting}' must be in the [-1, 65535] range " +
                "(-1 leaves it to the model, 0 turns thinking off).");
        }

        // The level and the budget are two controls for the depth of thinking, and a request carries one.
        if (thinkingLevel is not null && thinkingBudget is not null)
        {
            throw new ProviderSettingsValidationException(
                $"'{GoogleProviderNames.ThinkingLevelSetting}' and '{GoogleProviderNames.ThinkingBudgetTokensSetting}' " +
                "both set how deeply the model thinks and cannot be used together. Set the level (Gemini 3 models) " +
                "or the budget (earlier models), not both.");
        }

        // From the adapter outward: a file the adapter would leave out is refused or noted; the usage counts the thinking inside the output (the tool loop and the cost read
        // the count above this ring, so it is corrected once per call of the model); a turn that Gemini ended on a
        // function call it could not use is a failure, not a finished answer; an HTTP error answer carries its status.
        IChatClient inner = new GoogleStatusChatClient(
            new GoogleFunctionCallChatClient(
                new GoogleUsageChatClient(
                    new AttachmentChatClient(Client.AsIChatClient(model), GoogleAttachments.Map(binding.Provider)))));

        // The decorator is skipped entirely when there is no setting: the plain path
        // must not produce a ChatOptions copy and a settings object on every request.
        if (GoogleProviderSettingsChatClient.HasSettings(safetySettings, thinkingBudget, thinkingLevel, includeThoughts))
        {
            inner = new GoogleProviderSettingsChatClient(inner, safetySettings, thinkingBudget, thinkingLevel, includeThoughts);
        }

        return inner;
    }

    /// <summary>The levels the setting accepts: the SDK's own, without the one that means "not given".</summary>
    private static readonly string[] ThinkingLevels =
    [
        .. ThinkingLevel.AllValues
            .Where(static level => level != ThinkingLevel.ThinkingLevelUnspecified)
            .Select(static level => level.Value),
    ];

    /// <summary>Reads <see cref="GoogleProviderNames.ThinkingLevelSetting"/>.</summary>
    /// <param name="binding">Model binding.</param>
    /// <returns>The level, or <see langword="null"/> when the setting is not given.</returns>
    /// <exception cref="TraconException">The value is not text, or is not one of the levels.</exception>
    private static ThinkingLevel? ReadThinkingLevel(ModelBinding binding)
    {
        var level = ModelProviderSettings.ReadChoice(binding, GoogleProviderNames.ThinkingLevelSetting, ThinkingLevels);

        if (level is null)
        {
            return null;
        }

        return ThinkingLevel.FromString(level);
    }

    /// <summary>Creates an image generator that shares this factory's Google client.</summary>
    /// <returns>The native Microsoft.Extensions.AI image generator.</returns>
#pragma warning disable MEAI001
    internal IImageGenerator CreateImageGenerator() => new GoogleImageGenerator(Client);

    /// <summary>Returns the image generator this factory keeps, creating it the first time.</summary>
    /// <returns>The same generator for the life of the factory.</returns>
    internal IImageGenerator SharedImageGenerator()
        => LazyInitializer.EnsureInitialized(ref _imageGenerator, CreateImageGenerator);
#pragma warning restore MEAI001

    /// <summary>Gets the key the setup-time client sends, as it is sent; <see langword="null"/> for a factory built from a client.</summary>
    /// <remarks>
    /// The trimmed value, read once: a service that refuses a key quotes what it received, so a second read of the
    /// option could name a different value. The model provider reports it as <see cref="IModelProvider.SetupApiKeys"/>.
    /// </remarks>
    internal string? SetupApiKey { get; }

    /// <summary>Reads the key set up at start, trimmed and checked.</summary>
    /// <param name="options">Provider settings.</param>
    /// <returns>The key to send, or <see langword="null"/> when nothing is left of it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconException"><see cref="GoogleProviderOptions.ApiKey"/> contains a character an HTTP header cannot carry.</exception>
    private static string? SetupKey(GoogleProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return OutboundApiKey.Normalize(ApiKeyOptionName, options.ApiKey);
    }

    /// <summary>Builds a Google GenAI client from the key of a tenant's own credential.</summary>
    /// <param name="options">Provider settings.</param>
    /// <param name="egressGuard">
    /// When given, every connection this client opens passes through the
    /// outbound network guard. Supplied only for a tenant-supplied endpoint
    /// override; a setup-time endpoint is the operator's own decision and is
    /// written in code.
    /// </param>
    /// <returns>The built client.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconException"><see cref="GoogleProviderOptions.ApiKey"/> is empty.</exception>
    /// <remarks>
    /// The base address is passed via <see cref="HttpOptions"/>. The SDK's static
    /// <c>Client.setDefaultBaseUrl</c> method is deliberately not used: it mutates
    /// process-wide state, which would make it impossible to use two different
    /// Gemini endpoints in the same application. The key is used as it was stored: a tenant's key is masked
    /// wherever the text of its failure is shown, and the setup-time key goes through the constructor instead.
    /// </remarks>
    public static Client CreateClient(GoogleProviderOptions options, EgressSocketGuard? egressGuard = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        return Build(options, options.ApiKey, egressGuard);
    }

    private static Client Build(GoogleProviderOptions options, string? apiKey, EgressSocketGuard? egressGuard)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new TraconException(
                $"{nameof(GoogleProviderOptions)}.{nameof(GoogleProviderOptions.ApiKey)} is empty. " +
                "Pass the key in the `UseGoogle(apiKey)` call, or " +
                $"set '{GoogleProviderOptions.SectionName}:{nameof(GoogleProviderOptions.ApiKey)}'.");
        }

        HttpOptions? httpOptions = null;

        if (options.Endpoint is not null || options.ApiVersion is not null || options.Timeout is not null)
        {
            httpOptions = new HttpOptions
            {
                BaseUrl = options.Endpoint?.ToString(),
                ApiVersion = options.ApiVersion,
                Timeout = options.Timeout is { } timeout ? (int)timeout.TotalMilliseconds : null,
            };
        }

        // 🚨 Measured, not guessed: the Google SDK's hook is a factory
        // (Google.GenAI.Types.ClientOptions.HttpClientFactory), not a client
        // instance. The SDK calls it when it needs a client.
        var clientOptions = egressGuard is null
            ? null
            : new Google.GenAI.Types.ClientOptions
            {
                // Infinite on purpose: the request bound is HttpOptions.Timeout.
                HttpClientFactory = () => egressGuard.CreateHttpClient(Timeout.InfiniteTimeSpan),
            };

        return new Client(apiKey: apiKey, httpOptions: httpOptions, clientOptions: clientOptions);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsClient)
        {
            Client.Dispose();
        }
    }

    private static string? Trim(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
