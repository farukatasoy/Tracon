// MEAI001: Microsoft.Extensions.AI marks its speech clients "experimental" (11.1.0).
// Only this file and TenantSpeechClientFactories.cs name them in Tracon.Core, and no public member does
// (a release criterion): when MEAI changes the surface, the change lands here.
#pragma warning disable MEAI001

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Serves a Tracon speech synthesizer from a <c>Microsoft.Extensions.AI</c> text-to-speech client.
/// </summary>
/// <remarks>
/// <para>
/// The adapter takes a tenant credential only when the package that bound the client also registered a
/// <see cref="TenantTextToSpeechClientFactory"/> under the binding's key (<c>UseOpenAISpeech</c> does). Without one,
/// <see cref="SupportsTenantCredentials"/> is <see langword="false"/>, the resolver refuses a tenant that has its own
/// key before this class is reached, and a request a caller hands a credential to directly throws
/// <see cref="NotSupportedException"/>.
/// </para>
/// <para>
/// <see cref="SpeechRequest.Credential"/> only picks the client. It is never copied into the options:
/// <c>LoggingTextToSpeechClient</c> writes the options to the log at Trace level, so a value placed there can leave the
/// process.
/// </para>
/// <para>
/// The adapter does not implement <see cref="ISpeechDialogueSynthesizer"/>, so a dialogue request
/// for a bridged name is refused by the resolver.
/// </para>
/// </remarks>
internal sealed class TextToSpeechClientSynthesizer : ISpeechSynthesizer
{
    private readonly ITextToSpeechClient _client;
    private readonly TenantSpeechClients<ITextToSpeechClient>? _tenantClients;
    private readonly IReadOnlyList<VoiceDescriptor> _voices;
    private readonly string? _defaultModelId;

    private TextToSpeechClientSynthesizer(
        ITextToSpeechClient client,
        TenantSpeechClients<ITextToSpeechClient>? tenantClients,
        string providerName,
        int maxCharactersPerRequest,
        IReadOnlyList<VoiceDescriptor> voices,
        string? defaultModelId)
    {
        _client = client;
        _tenantClients = tenantClients;
        ProviderName = providerName;
        MaxCharactersPerRequest = maxCharactersPerRequest;
        _voices = voices;
        _defaultModelId = defaultModelId;
    }

    /// <inheritdoc />
    public string ProviderName { get; }

    /// <inheritdoc />
    public bool SupportsTenantCredentials => _tenantClients is not null;

    /// <inheritdoc />
    public int MaxCharactersPerRequest { get; }

    /// <summary>Takes the client from the container and checks what the binding must say.</summary>
    /// <param name="services">The container that holds the client.</param>
    /// <param name="registrationName">The name the synthesizer is registered under.</param>
    /// <param name="binding">The binding.</param>
    /// <returns>The adapter.</returns>
    /// <exception cref="TraconException">The client is not registered, or no provider name is known.</exception>
    public static TextToSpeechClientSynthesizer Create(
        IServiceProvider services,
        string registrationName,
        TextToSpeechClientBinding binding)
    {
        var client = (binding.ServiceKey is null
                ? services.GetService<ITextToSpeechClient>()
                : services.GetKeyedService<ITextToSpeechClient>(binding.ServiceKey))
            ?? throw new TraconException(
                $"The speech synthesizer '{registrationName}' is bound to a text-to-speech client that is not " +
                $"registered ({SpeechClientNames.DescribeKey(binding.ServiceKey)}). Register the client with " +
                "AddTextToSpeechClient or AddKeyedTextToSpeechClient, or with the extension of its package.");

        var metadata = client.GetService<TextToSpeechClientMetadata>();
        var providerName = SpeechClientNames.ResolveProviderName(
            "synthesizer",
            registrationName,
            binding.ProviderName,
            metadata?.ProviderName);

        // The call is a span of the run that made it. The adapter is a singleton per registered name, so
        // the ring is built once; it is not disposed with the adapter because that would dispose the consumer's
        // client. EnableSensitiveData stays the library's default (the consumer's switch): the trace store filter
        // decides what is kept.
        var loggerFactory = services.GetService<ILoggerFactory>();
        ITextToSpeechClient Ring(ITextToSpeechClient inner) => new TextToSpeechClientBuilder(inner)
            .UseOpenTelemetry(loggerFactory, TraconDiagnostics.ActivitySourceName)
            .Build();

        var tenantFactory = binding.ServiceKey is null
            ? null
            : services.GetKeyedService<TenantTextToSpeechClientFactory>(binding.ServiceKey);

        return new TextToSpeechClientSynthesizer(
            Ring(client),
            tenantFactory is null
                ? null
                : new TenantSpeechClients<ITextToSpeechClient>(credential => tenantFactory(credential), Ring),
            providerName,
            binding.MaxCharactersPerRequest,
            [.. binding.Voices],
            metadata?.DefaultModelId);
    }

    /// <inheritdoc />
    public async ValueTask<SpeechAudio> SynthesizeAsync(SpeechRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        RefuseAlignment(request);
        var client = ClientFor(request.Credential);

        TextToSpeechResponse response;

        try
        {
            response = await client
                .GetAudioAsync(request.Text, ToOptions(request), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (SpeechClientFailure.IsProviderFailure(exception, cancellationToken))
        {
            throw SpeechClientFailure.Wrap(ProviderName, exception);
        }

        var (data, mediaType) = Join(response.Contents);

        return new SpeechAudio
        {
            Data = data,
            MediaType = mediaType,
            // MEAI reports no billed quantity. The text length is the quantity a
            // per-character price is quoted in, and it is labelled as an estimate.
            CharactersBilled = request.Text.Length,
            UsageSource = SpeechUsageSource.Estimated,
            ModelId = FirstText(response.ModelId, request.ModelId, _defaultModelId),
            ProviderRequestId = FirstText(response.ResponseId),
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeStreamingAsync(
        SpeechRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        RefuseAlignment(request);
        var client = ClientFor(request.Credential);

        IAsyncEnumerator<TextToSpeechResponseUpdate> updates;

        try
        {
            updates = client
                .GetStreamingAudioAsync(request.Text, ToOptions(request), cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception exception) when (SpeechClientFailure.IsProviderFailure(exception, cancellationToken))
        {
            // A client that is not an async iterator can throw before the first step.
            throw SpeechClientFailure.Wrap(ProviderName, exception);
        }

        await using (updates.ConfigureAwait(false))
        {
            while (true)
            {
                // A yield cannot sit inside a try block that has a catch clause: the
                // provider's failure is classified around the step, not the whole loop.
                try
                {
                    if (!await updates.MoveNextAsync().ConfigureAwait(false))
                    {
                        yield break;
                    }
                }
                catch (Exception exception) when (SpeechClientFailure.IsProviderFailure(exception, cancellationToken))
                {
                    throw SpeechClientFailure.Wrap(ProviderName, exception);
                }

                foreach (var content in updates.Current.Contents)
                {
                    if (content is DataContent { Data.IsEmpty: false } audio)
                    {
                        yield return audio.Data;
                    }
                }
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<VoiceDescriptor>> ListVoicesAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_voices);

    /// <inheritdoc />
    /// <remarks>
    /// The voices are the binding's declaration and no service is asked, so the tenant's credential changes nothing.
    /// </remarks>
    public ValueTask<IReadOnlyList<VoiceDescriptor>> ListVoicesWithCredentialAsync(
        ModelProviderCredential? credential,
        CancellationToken cancellationToken = default)
        => credential is null || _tenantClients is not null
            ? ValueTask.FromResult(_voices)
            : throw new NotSupportedException(
                $"The speech synthesizer '{ProviderName}' cannot list voices with a tenant credential.");

    // A tenant credential picks the tenant's client and never falls back to the client of the host's key. Without tenant
    // clients the resolver refuses such a tenant before this class is reached; a credential a direct caller hands in is
    // refused here.
    private ITextToSpeechClient ClientFor(ModelProviderCredential? credential)
        => credential is null
            ? _client
            : _tenantClients?.For(credential) ?? throw new NotSupportedException(
                $"The speech synthesizer '{ProviderName}' cannot use a tenant credential. The call is not made on the " +
                "bound client, which holds the host's own key.");

    private static void RefuseAlignment(SpeechRequest request)
    {
        // A timing request is refused, never answered without timing. MEAI has
        // no channel for alignment on either path.
        if (request.IncludeTimestamps)
        {
            throw new TraconException(
                $"{nameof(SpeechRequest.IncludeTimestamps)} is not supported by a speech synthesizer bound to a " +
                "Microsoft.Extensions.AI client: the client returns audio only and has no channel for alignment data.");
        }
    }

    private static TextToSpeechOptions ToOptions(SpeechRequest request)
    {
        var options = new TextToSpeechOptions
        {
            VoiceId = FirstText(request.VoiceId),
            ModelId = FirstText(request.ModelId),
            AudioFormat = FirstText(request.OutputFormat),
            Language = FirstText(request.LanguageCode),
        };

        if (request.ProviderSettings.Count > 0)
        {
            // The settings reach the client unchanged. Tracon cannot tell which keys the
            // client reads, so it cannot refuse an unknown one the way a provider that
            // owns its settings does.
            options.AdditionalProperties = [];

            foreach (var (key, value) in request.ProviderSettings)
            {
                options.AdditionalProperties[key] = value;
            }
        }

        return options;
    }

    private (ReadOnlyMemory<byte> Data, string MediaType) Join(IList<AIContent> contents)
    {
        ReadOnlyMemory<byte> first = default;
        ArrayBufferWriter<byte>? joined = null;
        string? mediaType = null;

        foreach (var content in contents)
        {
            if (content is not DataContent { Data.IsEmpty: false } audio)
            {
                continue;
            }

            if (mediaType is null)
            {
                mediaType = audio.MediaType;
                first = audio.Data;

                continue;
            }

            if (joined is null)
            {
                joined = new ArrayBufferWriter<byte>(first.Length + audio.Data.Length);
                joined.Write(first.Span);
            }

            joined.Write(audio.Data.Span);
        }

        return mediaType is null
            ? throw new TraconException($"The speech provider '{ProviderName}' returned no audio.")
            : (joined is null ? first : joined.WrittenMemory, mediaType);
    }

    private static string? FirstText(params ReadOnlySpan<string?> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

/// <summary>
/// Serves a Tracon speech transcriber from a <c>Microsoft.Extensions.AI</c> speech-to-text client.
/// </summary>
/// <remarks>
/// <para>
/// The client's contract takes a stream and no media type, so <c>mediaType</c> is not passed on.
/// What the client does with the stream is its own rule.
/// </para>
/// <para>
/// A tenant credential is taken under the same rule as <see cref="TextToSpeechClientSynthesizer"/>: only with a
/// <see cref="TenantSpeechToTextClientFactory"/> under the binding's key, and only to pick the client. Without one, a
/// request that carries a credential throws <see cref="NotSupportedException"/>.
/// </para>
/// </remarks>
internal sealed class SpeechToTextClientTranscriber : ISpeechTranscriber
{
    private readonly ISpeechToTextClient _client;
    private readonly TenantSpeechClients<ISpeechToTextClient>? _tenantClients;
    private readonly string? _defaultModelId;

    private SpeechToTextClientTranscriber(
        ISpeechToTextClient client,
        TenantSpeechClients<ISpeechToTextClient>? tenantClients,
        string providerName,
        string? defaultModelId)
    {
        _client = client;
        _tenantClients = tenantClients;
        ProviderName = providerName;
        _defaultModelId = defaultModelId;
    }

    /// <inheritdoc />
    public string ProviderName { get; }

    /// <inheritdoc />
    public bool SupportsTenantCredentials => _tenantClients is not null;

    /// <summary>Takes the client from the container and checks what the binding must say.</summary>
    /// <param name="services">The container that holds the client.</param>
    /// <param name="registrationName">The name the transcriber is registered under.</param>
    /// <param name="binding">The binding.</param>
    /// <returns>The adapter.</returns>
    /// <exception cref="TraconException">The client is not registered, or no provider name is known.</exception>
    public static SpeechToTextClientTranscriber Create(
        IServiceProvider services,
        string registrationName,
        SpeechToTextClientBinding binding)
    {
        var client = (binding.ServiceKey is null
                ? services.GetService<ISpeechToTextClient>()
                : services.GetKeyedService<ISpeechToTextClient>(binding.ServiceKey))
            ?? throw new TraconException(
                $"The speech transcriber '{registrationName}' is bound to a speech-to-text client that is not " +
                $"registered ({SpeechClientNames.DescribeKey(binding.ServiceKey)}). Register the client with " +
                "AddSpeechToTextClient or AddKeyedSpeechToTextClient, or with the extension of its package.");

        var metadata = client.GetService<SpeechToTextClientMetadata>();
        var providerName = SpeechClientNames.ResolveProviderName(
            "transcriber",
            registrationName,
            binding.ProviderName,
            metadata?.ProviderName);

        // See TextToSpeechClientSynthesizer.Create.
        var loggerFactory = services.GetService<ILoggerFactory>();
        ISpeechToTextClient Ring(ISpeechToTextClient inner) => new SpeechToTextClientBuilder(inner)
            .UseOpenTelemetry(loggerFactory, TraconDiagnostics.ActivitySourceName)
            .Build();

        var tenantFactory = binding.ServiceKey is null
            ? null
            : services.GetKeyedService<TenantSpeechToTextClientFactory>(binding.ServiceKey);

        return new SpeechToTextClientTranscriber(
            Ring(client),
            tenantFactory is null
                ? null
                : new TenantSpeechClients<ISpeechToTextClient>(credential => tenantFactory(credential), Ring),
            providerName,
            metadata?.DefaultModelId);
    }

    /// <inheritdoc />
    public async ValueTask<SpeechTranscript> TranscribeAsync(
        Stream audio,
        string mediaType,
        SpeechTranscriptionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audio);

        // See TextToSpeechClientSynthesizer.ClientFor.
        var client = options?.Credential is not { } credential
            ? _client
            : _tenantClients?.For(credential) ?? throw new NotSupportedException(
                $"The speech transcriber '{ProviderName}' cannot use a tenant credential. The call is not made on the " +
                "bound client, which holds the host's own key.");

        var clientOptions = new SpeechToTextOptions
        {
            ModelId = NullIfBlank(options?.ModelId),
            SpeechLanguage = NullIfBlank(options?.LanguageCode),
        };

        SpeechToTextResponse response;

        try
        {
            response = await client.GetTextAsync(audio, clientOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (SpeechClientFailure.IsProviderFailure(exception, cancellationToken))
        {
            throw SpeechClientFailure.Wrap(ProviderName, exception);
        }

        return new SpeechTranscript
        {
            Text = response.Text,

            // The cost of a transcription comes from this. A client that reports one end
            // of the span only, or an end before the start, has not measured a duration.
            AudioDuration = response is { StartTime: { } start, EndTime: { } end } && end > start ? end - start : null,
            ModelId = NullIfBlank(response.ModelId) ?? clientOptions.ModelId ?? NullIfBlank(_defaultModelId),
        };
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>The clients of tenants' own credentials for one bridged registration, each inside its own telemetry ring.</summary>
/// <typeparam name="TClient">The Microsoft.Extensions.AI client type.</typeparam>
/// <remarks>
/// The ring is kept by the client instance the factory hands out, so N calls of one tenant build one ring. The table
/// holds its keys weakly: a client that a rotated key replaced, and its ring, are collected with it. Neither is disposed
/// here, because the factory owns the client.
/// </remarks>
internal sealed class TenantSpeechClients<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TClient>(
    Func<ModelProviderCredential, TClient> factory,
    Func<TClient, TClient> wrap)
    where TClient : class
{
    private readonly ConditionalWeakTable<TClient, TClient> _rings = new();

    /// <summary>Returns the client of a tenant's credential.</summary>
    /// <param name="credential">The tenant's resolved credential.</param>
    /// <returns>The same ringed client for the same credential.</returns>
    public TClient For(ModelProviderCredential credential)
        => _rings.GetValue(factory(credential), inner => wrap(inner));
}

/// <summary>The rules for the provider name of a bridged client.</summary>
internal static class SpeechClientNames
{
    /// <summary>Picks the provider name: the binding's, else the client metadata's.</summary>
    /// <param name="noun">The <c>synthesizer</c> or <c>transcriber</c>, for the message.</param>
    /// <param name="registrationName">The registration name, for the message.</param>
    /// <param name="declared">The name on the binding.</param>
    /// <param name="fromMetadata">The name the client reports.</param>
    /// <returns>The provider name.</returns>
    /// <exception cref="TraconException">Neither source has a name.</exception>
    public static string ResolveProviderName(string noun, string registrationName, string? declared, string? fromMetadata)
    {
        if (!string.IsNullOrWhiteSpace(declared))
        {
            return declared.Trim();
        }

        if (!string.IsNullOrWhiteSpace(fromMetadata))
        {
            return fromMetadata.Trim();
        }

        // The tenant's egress policy is applied to this name. A provider
        // without one would pass every policy, so the host does not start.
        throw new TraconException(
            $"The speech {noun} '{registrationName}' has no provider name. The client reports none, so set " +
            "ProviderName on the binding. A tenant's egress policy and provider bindings are checked against " +
            "the provider name, and a provider with no name cannot be checked.");
    }

    /// <summary>Describes a service key for a message.</summary>
    /// <param name="serviceKey">The key, or <see langword="null"/> for the unkeyed registration.</param>
    /// <returns>The text.</returns>
    public static string DescribeKey(object? serviceKey)
        => serviceKey is null ? "no service key" : $"service key '{serviceKey}'";
}

/// <summary>Classifies what a bridged client throws.</summary>
internal static class SpeechClientFailure
{
    /// <summary>Says whether an exception is a failure of the provider rather than a stop the caller asked for.</summary>
    /// <param name="exception">The exception.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns><see langword="true"/> when the call failed.</returns>
    public static bool IsProviderFailure(Exception exception, CancellationToken cancellationToken)
        => exception is not TraconException && OperationCancellation.IsFailure(exception, cancellationToken);

    /// <summary>Wraps a failure in the exception type the voice endpoints answer <c>502</c> for.</summary>
    /// <param name="providerName">The provider name.</param>
    /// <param name="exception">What the client threw.</param>
    /// <returns>The exception to throw.</returns>
    /// <remarks>
    /// The text carries the type and, for HTTP, the status code. The client's own message can
    /// echo the request or a fragment of the response, so it stays in the inner exception and
    /// never reaches an endpoint response.
    /// </remarks>
    public static TraconException Wrap(string providerName, Exception exception)
    {
        var status = exception is HttpRequestException { StatusCode: { } code } ? $", HTTP {(int)code}" : string.Empty;

        return new TraconException(
            $"The speech provider '{providerName}' could not complete the request ({exception.GetType().Name}{status}).",
            exception);
    }
}
