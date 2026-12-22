using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Registry that holds the registered <see cref="IModelProvider"/>
/// implementations by name, and the single place that assembles the model-call pipeline.
/// </summary>
/// <remarks>
/// <para>
/// By default no provider is registered; the <c>Tracon.OpenAI</c> package
///  adds the first provider with <c>UseOpenAI()</c>. Trying to compile
/// while no provider is registered produces a clear error.
/// </para>
/// <para>
/// <strong>The entire pipeline is assembled here</strong>.
/// Previously the four provider packages each assembled the
/// <c>UseFunctionInvocation()</c> + <c>UseOpenTelemetry()</c> chain
/// <em>inside themselves</em>; every ring the registry wrapped stayed OUTSIDE
/// that chain, making it impossible to write a ring that sees the tool-call
/// turns. Now <see cref="IModelProvider"/> returns the <strong>raw</strong>
/// client and the pipeline is assembled in a single place; a third-party
/// provider inherits every ring for free too.
/// </para>
/// <para>
/// <c>AddTracon()</c> registers the registry as a singleton; resolve it as
/// <see cref="IModelProviderRegistry"/> with <c>GetRequiredService&lt;IModelProviderRegistry&gt;()</c>.
/// </para>
/// </remarks>
public sealed class ModelProviderRegistry : IModelProviderRegistry
{
    private readonly Dictionary<string, IModelProvider> _providers;
    private readonly ModelProviderCircuitBreaker? _circuitBreaker;
    private readonly IAttachmentStore? _attachmentStore;
    private readonly ITenantContext? _tenantContext;
    private readonly ContentGuardPipeline? _contentGuards;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ProviderConcurrencyLimiter? _concurrencyLimiter;
    private readonly ITenantProviderBindingStore? _tenantProviderBindings;
    private readonly ITenantEgressPolicyStore? _tenantEgressPolicies;
    private readonly TenantProviderCredentialResolver? _credentialResolver;
    private readonly IDistributedCache? _distributedCache;
    private readonly TraconMetrics? _metrics;
    private readonly IProviderRetryClassifier? _retryClassifier;
    private readonly IServiceProvider? _services;
    private readonly IOptions<TraconTenantProviderOptions>? _tenantProviderOptions;
    private readonly ChatTelemetryLanes _telemetryLanes;

    /// <summary>Creates a new registry from the registered providers.</summary>
    /// <param name="providers">The model providers.</param>
    /// <param name="circuitBreaker">
    /// The circuit breaker that wraps the produced clients. If <see langword="null"/>,
    /// no wrapping is done (for example, in directly constructed tests).
    /// </param>
    /// <param name="attachmentStore">
    /// The store used to resolve attachment references. If not given together
    /// with <paramref name="tenantContext"/>, no attachment-resolving wrapper is added.
    /// </param>
    /// <param name="tenantContext">The tenant context used for attachment resolution.</param>
    /// <param name="contentGuards">
    /// The content inspection pipeline. If <see langword="null"/>, or no
    /// <see cref="IContentGuard"/> and no <see cref="IMediaContentGuard"/> is
    /// registered, the inspection wrapper is <strong>never added</strong>.
    /// </param>
    /// <param name="loggerFactory">
    /// The logger factory for <c>UseFunctionInvocation()</c> and
    /// <c>UseOpenTelemetry()</c>. If <see langword="null"/>, MAF uses its own default.
    /// </param>
    /// <param name="concurrencyLimiter">
    /// The per-provider outgoing concurrency limiter. If
    /// <see langword="null"/>, no limiting wrapper is added.
    /// </param>
    /// <param name="tenantProviderBindings">
    /// The per-tenant provider binding store (BYOK). If
    /// <see langword="null"/>, or if <paramref name="tenantContext"/> is
    /// <see langword="null"/>, <see cref="CreateChatClientAsync"/> behaves
    /// exactly like <see cref="CreateChatClient"/>.
    /// </param>
    /// <param name="tenantEgressPolicies">
    /// The per-tenant egress policy store. If
    /// <see langword="null"/>, no tenant is restricted.
    /// </param>
    /// <param name="credentialResolver">
    /// Resolves a <see cref="TenantProviderBinding"/> into a
    /// <see cref="ModelProviderCredential"/>. Required together with
    /// <paramref name="tenantProviderBindings"/> for BYOK to take effect.
    /// </param>
    /// <param name="distributedCache">
    /// The backing store for <see cref="ModelBinding.ResponseCache"/>. If
    /// <see langword="null"/>, a binding that enables response caching fails
    /// to compile instead of silently running uncached.
    /// </param>
    /// <param name="metrics">
    /// Records a response-cache hit/miss counter. If <see langword="null"/>,
    /// no cache metric is emitted.
    /// </param>
    /// <param name="retryClassifier">
    /// A consumer-supplied provider retry decision, consulted by
    /// <c>FallbackChatClient</c> before Tracon's built-in rules. If
    /// <see langword="null"/>, the built-in rules alone decide.
    /// </param>
    /// <param name="services">
    /// Resolves <see cref="IRunPricingResolver"/> for <see cref="RunBudgetChatClient"/>
    /// LAZILY, at pipeline-build time rather than here in the constructor.
    /// </param>
    /// <param name="tenantProviderOptions">
    /// The tenant provider options; <see cref="TraconTenantProviderOptions.RequireEgressPolicy"/>
    /// decides whether a tenant with no egress policy may call a provider. If <see langword="null"/>,
    /// no policy is required.
    /// </param>
    /// <param name="telemetryLanes">
    /// The telemetry clients the pipelines share, one for each provider and endpoint. The host disposes it when it stops.
    /// If <see langword="null"/>, the registry makes one of its own and never disposes it.
    /// </param>
    /// <remarks>
    /// <para>
    /// <paramref name="services"/> is deliberately not a direct
    /// <c>IRunPricingResolver?</c> parameter. The default cost resolver itself
    /// depends on <see cref="IModelProviderRegistry"/> (it scans the catalog
    /// for a model's price); resolving it here, while this registry is still
    /// being constructed, is a circular dependency the container cannot
    /// satisfy. The pipeline builder resolves it lazily instead, long after
    /// this constructor returns and the registry singleton is cached, which
    /// breaks the cycle.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="providers"/> is <see langword="null"/>.</exception>
    /// <exception cref="TraconException">The same provider name has been registered more than once.</exception>
    internal ModelProviderRegistry(
        IEnumerable<IModelProvider> providers,
        ModelProviderCircuitBreaker? circuitBreaker = null,
        IAttachmentStore? attachmentStore = null,
        ITenantContext? tenantContext = null,
        ContentGuardPipeline? contentGuards = null,
        ILoggerFactory? loggerFactory = null,
        ProviderConcurrencyLimiter? concurrencyLimiter = null,
        ITenantProviderBindingStore? tenantProviderBindings = null,
        ITenantEgressPolicyStore? tenantEgressPolicies = null,
        TenantProviderCredentialResolver? credentialResolver = null,
        IDistributedCache? distributedCache = null,
        TraconMetrics? metrics = null,
        IProviderRetryClassifier? retryClassifier = null,
        IServiceProvider? services = null,
        IOptions<TraconTenantProviderOptions>? tenantProviderOptions = null,
        ChatTelemetryLanes? telemetryLanes = null)
    {
        ArgumentNullException.ThrowIfNull(providers);

        _providers = new Dictionary<string, IModelProvider>(StringComparer.OrdinalIgnoreCase);
        _circuitBreaker = circuitBreaker;
        _attachmentStore = attachmentStore;
        _tenantContext = tenantContext;
        _contentGuards = contentGuards;
        _loggerFactory = loggerFactory;
        _concurrencyLimiter = concurrencyLimiter;
        _tenantProviderBindings = tenantProviderBindings;
        _tenantEgressPolicies = tenantEgressPolicies;
        _credentialResolver = credentialResolver;
        _distributedCache = distributedCache;
        _metrics = metrics;
        _retryClassifier = retryClassifier;
        _services = services;
        _tenantProviderOptions = tenantProviderOptions;
        _telemetryLanes = telemetryLanes ?? new ChatTelemetryLanes(TraconDiagnostics.ActivitySourceName, loggerFactory);

        foreach (var provider in providers)
        {
            if (!_providers.TryAdd(provider.Name, provider))
            {
                throw new TraconException(
                    $"More than one model provider named '{provider.Name}' has been registered.");
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ModelProviderDescriptor> List()
    {
        var descriptors = new List<ModelProviderDescriptor>(_providers.Count);

        foreach (var provider in _providers.Values)
        {
            descriptors.Add(new ModelProviderDescriptor
            {
                Name = provider.Name,
                Models = provider.Models,
                // A provider that states nothing is read as sending the two fields every adapter sent
                // before they were named; any other field it must state (ISamplingSupport).
                SupportedSamplingFields = provider is ISamplingSupport sampling
                    ? sampling.SupportedSamplingFields
                    : SamplingFields.Temperature | SamplingFields.TopP,
                // A provider is third-party code. A null answer is read as "no limit" instead of failing the
                // compile and validation paths that read this descriptor with a NullReferenceException.
                SamplingLimits = provider is ISamplingSupport limits
                    ? limits.SamplingLimits ?? SamplingLimits.None
                    : SamplingLimits.None,
                SupportedHostedTools = provider is IHostedToolSupport hostedTools
                    ? hostedTools.SupportedHostedTools
                    : HostedToolKinds.None,
                ResponseSchemaSupport = provider as IResponseSchemaSupport,
            });
        }

        descriptors.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return descriptors;
    }

    /// <inheritdoc />
    public IChatClient CreateChatClient(ModelBinding binding)
        => PrepareChatClient(binding).Build(ChatClientRings.Empty);

    /// <inheritdoc />
    public async ValueTask<IChatClient> CreateChatClientAsync(ModelBinding binding, CancellationToken cancellationToken = default)
        => (await PrepareChatClientAsync(binding, cancellationToken).ConfigureAwait(false)).Build(ChatClientRings.Empty);

    /// <summary>
    /// Resolves the provider of an agent's own model, and builds its pipeline once the agent's
    /// extensions have added their rings. Resolves no tenant state, as <see cref="CreateChatClient"/>.
    /// </summary>
    /// <param name="binding">The agent's model binding.</param>
    /// <returns>The client, waiting for the rings.</returns>
    /// <exception cref="TraconException">No provider with the binding's name is registered.</exception>
    internal PendingChatClient PrepareChatClient(ModelBinding binding)
    {
        var provider = ResolveProvider(binding);

        return PendingChatClient.Deferred(rings => BuildPipeline(
            binding,
            provider,
            credential: null,
            rings,
            resolveFallback: (fallback, _) => new(PrepareChatClient(fallback).Build(rings))));
    }

    /// <summary>
    /// Resolves the provider of an agent's own model, the tenant's egress policy and the
    /// tenant's own credential, as <see cref="CreateChatClientAsync"/>, and builds the pipeline
    /// once the agent's extensions have added their rings.
    /// </summary>
    /// <param name="binding">The agent's model binding.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The client, waiting for the rings.</returns>
    /// <exception cref="TraconException">No provider with the binding's name is registered.</exception>
    /// <exception cref="TraconTenantProviderRefusedException">
    /// The tenant's egress policy forbids a provider of the binding, or the tenant's binding has no value.
    /// </exception>
    /// <remarks>
    /// A fallback link is built when the link is first used, through this same method and with
    /// the same rings: a ring that must see every call of the agent sees the calls a fallback
    /// model answers too.
    /// </remarks>
    internal async ValueTask<PendingChatClient> PrepareChatClientAsync(ModelBinding binding, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding);

        var provider = ResolveProvider(binding);
        var credential = await ResolveTenantCredentialAsync(binding, cancellationToken).ConfigureAwait(false);

        return PendingChatClient.Deferred(rings => BuildPipeline(
            binding,
            provider,
            credential,
            rings,
            resolveFallback: async (fallback, token) =>
                (await PrepareChatClientAsync(fallback, token).ConfigureAwait(false)).Build(rings)));
    }

    /// <inheritdoc />
    public async ValueTask<IChatClient> CreateSetupChatClientAsync(
        ModelBinding binding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);

        var provider = ResolveProvider(binding);
        var credential = await ResolveSetupCredentialAsync(binding, cancellationToken).ConfigureAwait(false);

        // 🚨 The resolver a fallback link uses to build ITS OWN client matters
        // (independent audit): a fallback binding carries its own
        // Provider and must go through the SAME tenant credential/egress
        // resolution as the primary, not the sync/global-only path — otherwise
        // a fallback would silently use the global credential and bypass the
        // tenant's egress policy. CreateChatClientAsync is passed here, so a
        // triggered fallback recurses back into this exact method.
        return BuildPipeline(
            binding,
            provider,
            credential,
            ChatClientRings.Empty,
            resolveFallback: CreateSetupChatClientAsync);
    }

    /// <inheritdoc />
    public async ValueTask<bool> HasTenantProviderOverrideAsync(ModelBinding binding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);

        if (_tenantContext is null || _tenantProviderBindings is null)
        {
            return false;
        }

        var tenantId = _tenantContext.TenantId;

        // A name outside the provider alphabet cannot have been bound, and the store refuses to look it up.
        if (TenantProviderBinding.TryNormalizeProviderName(binding.Provider, out _)
            && await _tenantProviderBindings.GetAsync(tenantId, binding.Provider, cancellationToken).ConfigureAwait(false) is not null)
        {
            return true;
        }

        foreach (var fallback in binding.Fallbacks)
        {
            if (TenantProviderBinding.TryNormalizeProviderName(fallback.Provider, out _)
                && await _tenantProviderBindings.GetAsync(tenantId, fallback.Provider, cancellationToken).ConfigureAwait(false) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private IModelProvider ResolveProvider(ModelBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        if (!_providers.TryGetValue(binding.Provider, out var provider))
        {
            var known = _providers.Count == 0
                ? "no provider is registered"
                : string.Join(", ", _providers.Keys);

            throw new TraconException(
                $"No model provider named '{binding.Provider}' is registered. Registered providers: {known}. " +
                "For OpenAI, call `builder.AddTracon().UseOpenAI(apiKey)`.");
        }

        return provider;
    }

    /// <summary>
    /// Resolution order: (0) the tenant's egress policy must
    /// allow the provider, checked BEFORE any credential lookup — looking up
    /// a key for a forbidden provider is a path that should not run at all;
    /// (1) the tenant's own provider binding; (2) <see langword="null"/>
    /// (the setup-time global credential is used).
    /// </summary>
    private async ValueTask<ModelProviderCredential?> ResolveTenantCredentialAsync(
        ModelBinding binding,
        CancellationToken cancellationToken)
    {
        if (_tenantContext is null)
        {
            return null;
        }

        var tenantId = _tenantContext.TenantId;

        await EnsureEgressAllowedAsync(binding, tenantId, cancellationToken).ConfigureAwait(false);

        // No binding for this tenant/provider: the global setup-time credential is
        // used (zero surprise when BYOK is not configured). A binding whose key
        // has no value does NOT fall back to the global key — that would bill the
        // wrong tenant.
        return await TenantProviderAccess
            .ResolveCredentialAsync(_tenantProviderBindings, _credentialResolver, tenantId, binding.Provider, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<ModelProviderCredential?> ResolveSetupCredentialAsync(
        ModelBinding binding,
        CancellationToken cancellationToken)
    {
        if (_tenantContext is null)
        {
            return null;
        }

        await EnsureEgressAllowedAsync(binding, _tenantContext.TenantId, cancellationToken).ConfigureAwait(false);

        return null;
    }

    /// <summary>Checks the binding and every fallback against the tenant's egress policy.</summary>
    /// <remarks>
    /// Every link of the fallback chain is checked, not only the primary: a fallback
    /// is a first-class <see cref="ModelBinding.Provider"/> in its own right, and
    /// leaving it unchecked would let an agent definition name a forbidden provider
    /// as a fallback and never be rejected at compile time — only lazily, the first
    /// time the primary actually failed over to it.
    /// </remarks>
    private async ValueTask EnsureEgressAllowedAsync(ModelBinding binding, string tenantId, CancellationToken cancellationToken)
    {
        // 🚨 Fallback links found by an independent audit.
        var requirePolicy = TenantProviderAccess.PolicyRequired(_tenantProviderOptions);

        // No store and no required policy: nothing to apply. With a policy required, a missing
        // store is a tenant with no policy, which is refused.
        if (_tenantEgressPolicies is null && !requirePolicy)
        {
            return;
        }

        var policy = _tenantEgressPolicies is null
            ? null
            : await _tenantEgressPolicies.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);

        TenantProviderAccess.EnsureAllowed(policy, tenantId, binding.Provider, requirePolicy);

        foreach (var fallback in binding.Fallbacks)
        {
            TenantProviderAccess.EnsureAllowed(
                policy, tenantId, fallback.Provider, requirePolicy, fallbackFor: binding.Provider);
        }
    }

    /// <summary>
    /// Reads the binding's loop settings and refuses a value the loop would reject with an
    /// exception that is not a <see cref="TraconException"/>.
    /// </summary>
    private static ToolLoopSettings ValidToolLoop(ModelBinding binding)
    {
        var toolLoop = binding.ToolLoop;

        if (toolLoop.MaximumConsecutiveErrors is < 0)
        {
            throw new TraconException(
                $"Model '{binding.Provider}/{binding.Model}' sets {nameof(ModelBinding)}.{nameof(ModelBinding.ToolLoop)}." +
                $"{nameof(ToolLoopSettings.MaximumConsecutiveErrors)} to {toolLoop.MaximumConsecutiveErrors}; " +
                "it must be 0 or greater.");
        }

        return toolLoop;
    }

    /// <summary>
    /// Tells whether a failed provider call carries the provider's words
    /// (<see cref="TraconObservabilityOptions.RecordProviderErrorText"/>), read now.
    /// </summary>
    /// <returns><see langword="true"/> when the setting is on.</returns>
    /// <remarks>
    /// Asked when a call fails and not captured when a pipeline is built: a pipeline is built lazily, for each binding, and a
    /// value held from that moment would depend on when the first run happened. The setting is an option of the host and is
    /// read at start; a change to it needs a restart. A host with no options registered leaves the setting off.
    /// </remarks>
    internal bool RecordsProviderErrorText()
    {
        try
        {
            return _services?.GetService<IOptionsMonitor<TraconOptions>>()?.CurrentValue.Observability.RecordProviderErrorText == true;
        }
        catch (Exception)
        {
            // Options that fail to bind leave the text out: the failure that is being written is the one that matters.
            return false;
        }
    }

    /// <summary>
    /// Builds the mask of the keys the named provider was set up with, for a client that does not go through
    /// <see cref="BuildPipeline"/>: an image generator.
    /// </summary>
    /// <param name="providerName">The provider's name, as the configuration names it.</param>
    /// <param name="canonicalName">The name the provider registered under.</param>
    /// <param name="mask">The mask; empty when the provider reports no key or fails to report.</param>
    /// <returns><see langword="true"/> when a provider of that name is registered.</returns>
    /// <remarks>The registry is the one place that reads the keys (<c>SetupApiKeysReaderTests</c>).</remarks>
    internal bool TrySetupKeyMask(string providerName, out string canonicalName, out ProviderSecretMask mask)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);

        if (_providers.TryGetValue(providerName, out var provider))
        {
            canonicalName = provider.Name;
            mask = SetupKeyMask(provider, providerName);

            return true;
        }

        canonicalName = providerName;
        mask = ProviderSecretMask.Empty;

        return false;
    }

    /// <summary>Builds the mask of the keys a provider was set up with.</summary>
    /// <param name="provider">The provider the client is built for.</param>
    /// <param name="providerName">The provider name of the call; it is written when the provider fails to report.</param>
    /// <returns>The mask; empty when the provider reports no key or fails to report.</returns>
    /// <remarks>
    /// The provider is consumer code and the mask is built while a client is built, outside any handler of a provider
    /// failure: a getter that throws must not break the build. The call goes on without a replacement, and the warning
    /// names the provider and the exception TYPE, never the exception's text, which the provider wrote and may hold the
    /// very value it failed to report.
    /// </remarks>
    private ProviderSecretMask SetupKeyMask(IModelProvider provider, string providerName)
    {
        // A provider whose key changes while the host runs is asked again when a failure is written: the key a call
        // sent is the one that was current when it started, and the pipeline is built long before.
        if (provider is ILiveSetupModelProvider { SetupKeysChange: true })
        {
            return ProviderSecretMask.Live(() => provider.SetupApiKeys);
        }

        try
        {
            return ProviderSecretMask.ForValues(provider.SetupApiKeys);
        }
        catch (Exception exception)
        {
            _loggerFactory?
                .CreateLogger("Tracon.ModelProvider")
                .LogWarning(
                    "Model provider {Provider} failed to report the keys it was set up with ({ExceptionType}); " +
                    "the text of its failures is not searched for them.",
                    providerName,
                    exception.GetType().FullName);

            return ProviderSecretMask.Empty;
        }
    }

    private ProviderFailureNormalizingChatClient BuildPipeline(
        ModelBinding binding,
        IModelProvider provider,
        ModelProviderCredential? credential,
        ChatClientRings rings,
        Func<ModelBinding, CancellationToken, ValueTask<IChatClient>> resolveFallback)
    {
        // The secret values THIS client sends, replaced wherever a provider failure quotes them back. A call made with a
        // tenant credential is masked from that credential, and the pipeline of another tenant has its own; a call made
        // with the key set up at start is masked from the values its provider reports (IModelProvider.SetupApiKeys).
        // The two never mix: a tenant call does not send the setup key, so a setup value is not looked for in its text.
        var secretMask = credential is null
            ? SetupKeyMask(provider, binding.Provider)
            : ProviderSecretMask.For(credential);

        // The provider returns the RAW client; the entire pipeline is assembled here.
        IChatClient chatClient;

        try
        {
            chatClient = credential switch
            {
                null => provider.CreateChatClient(binding),
                _ when provider is ITenantCredentialModelProvider tenantCredentialProvider
                    => tenantCredentialProvider.CreateChatClient(binding, credential),
                _ => throw new TraconTenantProviderRefusedException(
                    $"{ProviderFailureNormalizer.CredentialUnsupportedMessage} Provider: '{binding.Provider}'."),
            };
        }
        catch (Exception exception) when (ProviderFailureNormalizer.ShouldNormalize(exception))
        {
            ProviderFailureNormalizer.Log(_loggerFactory, binding, exception, "construction", secretMask);
            throw ProviderInvocationException.UpstreamFailure(exception, binding.Provider, secretMask, RecordsProviderErrorText());
        }

        // Mark only exceptions that originate in the raw SDK client. The
        // outer normalizer can then mask provider failures without hiding a
        // bug thrown by a Tracon guard, cache, or attachment wrapper. The tag also
        // carries the mask: the chat telemetry ring right above copies the
        // exception's message to the span and logs the exception, and this is the
        // exception it sees.
        chatClient = new ProviderFailureTaggingChatClient(chatClient, secretMask);

        // A large attachment of this pipeline can be named by the provider's copy (the resolution ring far above). If
        // the provider refuses such a call for good, this ring, right above the wire and under the tool-call loop, sends
        // that one call again with the bytes, so no tool runs twice.
        // Resolved late, like the pricing resolver: the host registers it, a hand-built registry has none.
        // Not with a content guard: the guard inspects the request right above the wire, below the ring that uploads, so
        // an upload would send the bytes out before the guard decided and hand it an identifier instead of them.
        var providerFiles = _attachmentStore is not null && _tenantContext is not null && _contentGuards is not { HasGuards: true }
            ? _services?.GetService<ProviderFileReferences>()?.For(provider, credential)
            : null;

        if (providerFiles is not null)
        {
            chatClient = new ProviderFileRetryChatClient(
                chatClient,
                _retryClassifier,
                _loggerFactory?.CreateLogger<ProviderFileRetryChatClient>());
        }

        // A token count below zero is not a measurement. Dropped here, right above the wire, so the limiter, the guard,
        // the cache and every usage tracker above see the same counts and none of them prices a negative one.
        chatClient = new UsageSanitizingChatClient(chatClient);

        // 🚨 Every response the provider billed is added to the running run's observed usage, right above the sanitizer
        // and below every ring that can reject, replace or repeat a response: a response the finish-reason detector
        // turns into an error, a turn of the tool-call loop, a fallback link's answer. The run recorder reads a run's
        // usage from its answer, and a run that ends in an exception or a cancellation has none; this is the count
        // that run keeps (ObservedUsageChatClient). The compaction summarizer and the loop judge go through this
        // ring too and are left alone by it: their tokens are counted under the model that answered them.
        chatClient = new ObservedUsageChatClient(chatClient);

        // The concurrency limiter sits closest to the wire: it must see every
        // REAL network call, including every turn of the tool-call loop, not
        // just one call per agent turn — the same "does it need every call?"
        // question asked of the content guard. When no limit is
        // configured, ProviderConcurrencyLimiter.AcquireAsync returns null and
        // this line does nothing.
        if (_concurrencyLimiter is not null)
        {
            chatClient = new ProviderConcurrencyLimitingChatClient(binding.Provider, chatClient, _concurrencyLimiter);
        }

        // 🚨 The content guard sits right above the real client, INSIDE the
        // tool-call loop. This way a blocked request never reaches the network
        // and — more importantly — every turn of the loop is inspected: a tool
        // result enters the model on the second call, and that is the most
        // common path for prompt injection. If no guard is registered this line
        // does nothing: no wrapper is added and not even a single 'if' runs on
        // the model path.
        if (_contentGuards is { HasGuards: true })
        {
            chatClient = new ContentGuardingChatClient(_contentGuards, binding.Model, chatClient);
        }

        // The rings below run once per real model call, and the tool-call loop
        // above them drives those calls. The loop and telemetry used to live
        // inside the provider packages; they were moved out so a
        // ring could be placed INSIDE the loop. Telemetry is the innermost of
        // these rings, so every real model call gets its own 'chat' span.
        //
        // 🚨 The budget ring sits in the SAME slot as the response cache ring
        // below: INSIDE the tool-call loop, OUTSIDE the cache and telemetry
        // A turn the budget blocks never reaches the cache
        // lookup or the real provider, so it produces no 'chat' span - the
        // same as a cache hit today. Unconditional (unlike the cache ring):
        // every pipeline this method builds, including the one context
        // compaction's summarization call uses (ResolveSummarizationChatClient
        // calls this same method), must see it - that is what lets this ring
        // own 100% of the tree's usage accounting instead of splitting it with
        // RunRecordingAgent.CompleteAsync.
        var toolLoop = ValidToolLoop(binding);

        var pipelineBuilder = chatClient.AsBuilder().Use(ringInner => new RunBudgetChatClient(
            ringInner,
            binding.Provider,
            binding.Model,
            _services?.GetService<IRunPricingResolver>()));

        // 🚨 The cache ring sits INSIDE the tool-call loop but OUTSIDE
        // telemetry and the content guard: a cache hit still
        // lets the loop run any FunctionCallContent the cached response
        // carries, but it never reaches UseOpenTelemetry (no 'chat' span, no
        // token/cost record - a hit spends nothing) or the content guard (a
        // hit is not re-inspected; ResponseCacheSettings.Lifetime bounds that
        // window). Enabling caching with no IDistributedCache registered is
        // not silently ignored - the binding fails to compile, naming the
        // missing registration, the same way an unknown ReasoningEffort does.
        if (binding.ResponseCache is { Enabled: true } cacheSettings)
        {
            if (_distributedCache is null)
            {
                throw new TraconException(
                    $"Model '{binding.Provider}/{binding.Model}' enables response caching " +
                    "(ResponseCache.Enabled = true), but no IDistributedCache is registered. Register one, " +
                    "for example `builder.Services.AddDistributedMemoryCache()`, before compiling an agent " +
                    "with response caching turned on.");
            }

            pipelineBuilder = pipelineBuilder.Use(inner => new TraconResponseCachingChatClient(
                inner,
                _distributedCache,
                binding.Provider,
                _tenantContext?.TenantId,
                cacheSettings,
                _metrics,
                _loggerFactory?.CreateLogger<TraconResponseCachingChatClient>()));
        }

        // 🚨 The hosted tool ring sits INSIDE the response cache, right above telemetry: it
        // reads the calls of a response the provider really answered. Above the cache, a hit that
        // replays a response with a web search in it would bill the search a second time.
        pipelineBuilder = pipelineBuilder.Use(ringInner => new HostedToolUsageChatClient(
            ringInner,
            binding.Provider,
            _services?.GetService<IOptionsMonitor<TraconOptions>>(),
            _loggerFactory?.CreateLogger<HostedToolUsageChatClient>()));

        // 🚨 The telemetry ring is NOT built here. The framework's telemetry client makes a Meter and an ActivitySource
        // when it is constructed and frees them only when it is disposed; this pipeline is built for every compile, every
        // validation and every judge client and nothing disposes it, so a client of its own is a leak that no bound on
        // the compiled-agent cache closes. The ring is one client for each provider and endpoint, and the part of the
        // pipeline below it travels with each call (see ChatTelemetryLanes).
        //
        // 🚨 It is the LAST ring added to the builder, and the builder puts the last one innermost: budget, cache and hosted
        // tool ring above it, the content guard below it. A call the budget refuses or the cache answers never reaches
        // it, so it opens no 'chat' span. Wrapping the finished builder instead would put the ring above all three, and
        // a cache hit would open a span and a refused turn would write an error span.
        chatClient = pipelineBuilder
            .Use(telemetryInner => _telemetryLanes.Wrap(telemetryInner))
            .Build();

        // 🚨 An extension's ModelCall ring sits right under the loop and
        // ABOVE the budget, the cache and telemetry: it sees every model call, the
        // budget counts the request it sends, the cache key is built from that
        // request, and the content guard further down inspects it. A ring that
        // answers by itself and never calls inward spends nothing and leaves no
        // 'chat' span.
        chatClient = rings.Wrap(ChatClientSlot.ModelCall, chatClient);

        // 🚨 The message source ring sits right under the loop and ABOVE the extension's ModelCall
        // ring: it counts the request as the agent built it, with what a context provider
        // added, even when an extension ring answers by itself and never calls inward. It writes
        // once for the run, on the agent's own first call (MessageSourceRecordingChatClient).
        chatClient = new MessageSourceRecordingChatClient(
            chatClient,
            _loggerFactory?.CreateLogger<MessageSourceRecordingChatClient>());

        // The reference material an agent reads on every call (its MCP resources) joins the request here: under the loop
        // and under every compaction above this pipeline, so neither the history nor a compaction index keeps it, and
        // above the source recorder, the extension rings, the cache and the content guard, which all see it.
        chatClient = rings.WrapRequestContext(chatClient);

        // Message injection sits directly below the tool-call loop and above the message source
        // recorder and extension ModelCall rings: claimed messages enter the request so source
        // counting, extension rings, budget, cache, telemetry and content guards all see them,
        // and the echoed user messages ride back through the loop into chat history. When the
        // run scope carries no injection tracker (the default), the ring passes straight through.
        chatClient = new RunInjectionChatClient(
            chatClient,
            _services,
            _loggerFactory?.CreateLogger<RunInjectionChatClient>());

        // 🚨 The mixed-call ring sits directly under the loop: the loop stops at the first declaration-only (client)
        // call and hands back EVERY call of that iteration, so a server call that shared the response would never run
        // and the next request would carry it without a result. The ring withholds the client calls of such a
        // response; the loop runs the server calls and the model asks for the client call again. The rings below
        // it (budget, usage, hosted tools, telemetry) still see the whole answer the provider gave. It belongs here,
        // not on the agent: every agent over this pipeline (a plain one, a harness agent, a factory agent) goes
        // through this method.
        chatClient = new MixedCallWithholdingChatClient(
            chatClient,
            _loggerFactory?.CreateLogger<MixedCallWithholdingChatClient>());

        // binding.ToolLoop configures THIS SAME FunctionInvokingChatClient
        // instance - the one that actually drives the tool-call loop.
        // AllowConcurrentToolCalls is false by default: the loop runs one
        // call at a time exactly as it does today. A member
        // left null keeps the loop's own default.
        //
        // IterationLimit is a harness agent's MaximumIterationsPerRequest
        // MAF puts its own loop ABOVE this pipeline, but this
        // loop is the one that sees and runs the tool calls, so the limit is
        // only real here.
        chatClient = chatClient
            .AsBuilder()
            .UseFunctionInvocation(
                _loggerFactory,
                fic =>
                {
                    fic.AllowConcurrentInvocation = toolLoop.AllowConcurrentToolCalls;

                    if (toolLoop.MaximumConsecutiveErrors is { } errors)
                    {
                        fic.MaximumConsecutiveErrorsPerRequest = errors;
                    }

                    if (toolLoop.TerminateOnUnknownCalls is { } terminate)
                    {
                        fic.TerminateOnUnknownCalls = terminate;
                    }

                    if (toolLoop.IterationLimit is { } limit)
                    {
                        fic.MaximumIterationsPerRequest = limit;
                    }

                    // A tool added to the request while the loop runs never passed the governance ring above the loop.
                    if (rings.ToolGovernance is { } toolRules)
                    {
                        fic.FunctionInvoker = toolRules.InvokeAsync;
                    }
                })
            .Build();

        // The tools the model is offered are written to the run here, above the loop: the loop is what turns a call to an
        // approval-required tool into an approval request, and the check that runs before the request is opened finds the
        // tool in this list (ToolApprovalPreCheck). It changes neither the request nor the answer.
        chatClient = new ToolOfferChatClient(chatClient);

        // The tools an agent extension brought (a context provider, a Turn ring, a wrapper's run options) go into the tool
        // chain here, above the offer list, so the approval pre-check and the loop both see the governed tools. An agent
        // without extensions has no such ring.
        if (rings.ToolGovernance is { } governance)
        {
            chatClient = new ToolGovernanceChatClient(chatClient, governance);
        }

        // An extension's Turn ring sits right above the loop: one call per agent
        // turn, with the loop inside it. Attachment resolution, the circuit, the
        // fallback chain and normalization stay above it, so the ring receives
        // resolved attachments and the circuit and fallback see a provider
        // failure that passes up through it.
        chatClient = rings.Wrap(ChatClientSlot.Turn, chatClient);

        // The attachment-resolving wrapper sits OUTSIDE the loop: attachments
        // are only found on the turn's first user message, and re-resolving on
        // every tool turn would mean reading the same bytes from the store over and over.
        if (_attachmentStore is not null && _tenantContext is not null)
        {
            chatClient = new AttachmentResolvingChatClient(chatClient, _attachmentStore, _tenantContext, providerFiles);
        }

        if (_circuitBreaker is not null)
        {
            // 🚨 The circuit's blast radius follows the CREDENTIAL, not the
            // provider. A non-null credential is tenant-supplied (BYOK), so its
            // failures may only ever trip that tenant; the setup-time global
            // credential keeps a shared circuit, because every tenant really
            // does share its fate. Keyed by provider alone, one tenant's invalid
            // key stopped the whole installation.
            var credentialScope = credential is null ? null : _tenantContext?.TenantId;

            chatClient = _circuitBreaker.Wrap(binding.Provider, chatClient, credentialScope);
        }

        // 🚨 The fallback chain sits OUTSIDE the circuit breaker:
        // trying a fallback link requires first seeing that the
        // primary's circuit is open, which only the ring outside it can see.
        // It sits INSIDE content-filter detection: a provider-filtered
        // response is not an exception at this layer, only a ChatResponse
        // with ChatFinishReason.ContentFilter, so it passes straight through.
        // The outer detector decides for an answer the primary gave; a link's
        // pipeline has a detector of its own and the chain marks its answers so
        // the outer one leaves them alone — see AnsweredByFallbackLink.
        // Empty by default: with no configured fallback this line does
        // nothing, and today's "an open circuit throws" behavior is unchanged.
        if (binding.Fallbacks.Count > 0)
        {
            chatClient = new FallbackChatClient(
                binding,
                chatClient,
                resolveFallback,
                _retryClassifier,
                _loggerFactory,
                ringsAddTools: rings.ToolGovernance is not null);
        }

        // Finish-reason detection (content filter, output truncation) sits
        // OUTERMOST — outside the circuit breaker and the fallback chain. A
        // safety filter or an output limit means the provider is healthy; if it
        // were inside, the exception it throws would increase the
        // consecutive-failure counter and a handful of such requests in a row
        // would close the circuit on the provider. Outside the tool-call loop,
        // it judges only the turn that ends the loop.
        chatClient = new FinishReasonDetectingChatClient(binding.Provider, binding.Model, chatClient);

        // The turn documents (a front end's context and state) are not input messages of the agent, so nothing keeps
        // them: they join a turn of the agent here, above the tool-call loop and the fallback chain, and every ring below
        // sees them. A call another component of the run makes goes through a client of its own.
        chatClient = new TurnDocumentChatClient(chatClient);

        // The normalization boundary is the outermost model-call ring. Retry,
        // fallback, circuit, guard, and content-filter decisions must see the
        // original exception graph before a public-safe error replaces it.
        return new ProviderFailureNormalizingChatClient(binding, chatClient, _loggerFactory, secretMask, RecordsProviderErrorText);
    }
}
