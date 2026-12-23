using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>Calls the three Content Safety operations over REST.</summary>
/// <remarks>
/// <para>
/// A request that was throttled (<c>429</c>), timed out, failed on the server (<c>408</c>, <c>5xx</c>) or got no
/// connection is sent again, up to <see cref="AzureContentSafetyOptions.MaxRetries"/> times. When the last try fails, or
/// an answer cannot be read, the call throws: an inspection with no answer never counts as an allow.
/// </para>
/// <para>
/// No error carries the inspected content, the key or the endpoint address: only the operation, the HTTP status, the
/// service's error code and the number of tries.
/// </para>
/// <para>
/// The client is not an <c>IHttpClientFactory</c> client, so the package adds no dependency. Redirects are not followed:
/// a redirect would send the content and the key to another host.
/// </para>
/// </remarks>
internal sealed class AzureContentSafetyClient : IDisposable
{
    internal const string ApiVersion = "2024-09-01";
    internal const string DefaultTokenScope = "https://cognitiveservices.azure.com/.default";
    internal const string ShieldPromptOperation = "text:shieldPrompt";
    internal const string AnalyzeTextOperation = "text:analyze";
    internal const string AnalyzeImageOperation = "image:analyze";
    internal const string ApiKeyHeader = "Ocp-Apim-Subscription-Key";

    /// <summary>The wait before the first repeat when the service asked for none.</summary>
    internal static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(500);

    /// <summary>How long before its expiry a token is replaced.</summary>
    internal static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly AzureContentSafetyOptions _options;
    private readonly IConfiguration? _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly AzureContentSafetyMetrics _metrics;
    private readonly ILogger? _logger;
    private readonly TokenCredential? _credential;
    private readonly string _baseAddress;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private Token? _token;

    public AzureContentSafetyClient(
        AzureContentSafetyOptions options,
        IConfiguration? configuration,
        TimeProvider timeProvider,
        AzureContentSafetyMetrics metrics,
        ILogger? logger,
        HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(metrics);

        _options = options;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _metrics = metrics;
        _logger = logger;
        _credential = options.CredentialFactory?.Invoke();
        _baseAddress = options.Endpoint!.AbsoluteUri.TrimEnd('/') + "/contentsafety/";

        // Each try has its own limit (RequestTimeout on the host's clock), so the client's own is off.
        _http = new HttpClient(handler ?? CreateHandler(), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1024 * 1024,
        };
    }

    /// <summary>Asks Prompt Shields about a user prompt, or about one document.</summary>
    public async Task<bool> DetectAttackAsync(string text, bool isDocument, CancellationToken cancellationToken)
    {
        var request = isDocument
            ? new ShieldPromptRequest(UserPrompt: string.Empty, Documents: [text])
            : new ShieldPromptRequest(text, Documents: []);

        var response = await SendAsync(
                ShieldPromptOperation,
                request,
                AzureContentSafetyJsonContext.Default.ShieldPromptRequest,
                AzureContentSafetyJsonContext.Default.ShieldPromptResponse,
                refusalAsNull: false,
                cancellationToken)
            .ConfigureAwait(false);

        // The answer must speak about what was sent: a missing analysis is not an answer.
        var analysis = isDocument
            ? response!.DocumentsAnalysis is [{ } document] ? document : null
            : response!.UserPromptAnalysis;

        return analysis?.AttackDetected
            ?? throw Failure(ShieldPromptOperation, "an answer without a result for the input it was sent");
    }

    public async Task<AnalyzeResponse> AnalyzeTextAsync(string text, CancellationToken cancellationToken)
        => (await SendAsync(
                AnalyzeTextOperation,
                new AnalyzeTextRequest(text, ContentCategories.All, ContentCategories.OutputType),
                AzureContentSafetyJsonContext.Default.AnalyzeTextRequest,
                AzureContentSafetyJsonContext.Default.AnalyzeResponse,
                refusalAsNull: false,
                cancellationToken)
            .ConfigureAwait(false))!;

    /// <summary>Rates an image; <see langword="null"/> when the service refuses the image itself (HTTP 400).</summary>
    public Task<AnalyzeResponse?> AnalyzeImageAsync(ReadOnlyMemory<byte> image, CancellationToken cancellationToken)
        => SendAsync(
            AnalyzeImageOperation,
            new AnalyzeImageRequest(new ImagePayload(image), ContentCategories.All, ContentCategories.OutputType),
            AzureContentSafetyJsonContext.Default.AnalyzeImageRequest,
            AzureContentSafetyJsonContext.Default.AnalyzeResponse,
            refusalAsNull: true,
            cancellationToken);

    /// <summary>A failure of an inspection, with nothing of the content, the key or the address.</summary>
    internal static TraconException Failure(string operation, string what)
        => new(
            $"The '{AzureContentSafetyTextGuard.GuardName}' content guard could not inspect the content: " +
            $"{operation} returned {what}. The content is not let through.");

    // The token gate is not disposed: it is a binary gate that holds nothing to release, and an inspection still in flight
    // when the host stops must be able to leave it.
    public void Dispose() => _http.Dispose();

    private async Task<TResponse?> SendAsync<TRequest, TResponse>(
        string operation,
        TRequest body,
        JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType,
        bool refusalAsNull,
        CancellationToken cancellationToken)
        where TResponse : class
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(body, requestType);
        var tries = _options.MaxRetries + 1;

        for (var attempt = 1; ; attempt++)
        {
            var started = _timeProvider.GetTimestamp();
            var canRepeat = attempt < tries;
            string failure;
            TimeSpan wait;

            using var timeout = new CancellationTokenSource(_options.RequestTimeout, _timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            try
            {
                using var request = await BuildRequestAsync(operation, payload, linked.Token).ConfigureAwait(false);
                using var response = await _http.SendAsync(request, linked.Token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var bytes = await response.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
                    var result = JsonSerializer.Deserialize(bytes, responseType);

                    Record(operation, result is null ? "error" : "ok", started);

                    return result ?? throw Failure(operation, "an empty answer");
                }

                if (refusalAsNull && response.StatusCode == HttpStatusCode.BadRequest)
                {
                    Record(operation, "refused", started);

                    return null;
                }

                failure = $"HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}{ErrorCode(response)}";

                Record(operation, response.StatusCode == HttpStatusCode.TooManyRequests ? "throttled" : "error", started);

                if (!canRepeat || !IsRetriable(response.StatusCode))
                {
                    throw Fail(operation, failure, attempt);
                }

                wait = RetryAfter(response.Headers, _timeProvider.GetUtcNow()) ?? Backoff(attempt);
            }
            catch (JsonException)
            {
                Record(operation, "error", started);

                throw Failure(operation, "an answer that is not the documented JSON");
            }
            catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
            {
                Record(operation, "error", started);
                failure = $"a connection error ({exception.HttpRequestError})";

                if (!canRepeat)
                {
                    throw Fail(operation, failure, attempt);
                }

                wait = Backoff(attempt);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                Record(operation, "timeout", started);
                failure = "no answer within the request timeout";

                if (!canRepeat)
                {
                    throw Fail(operation, failure, attempt);
                }

                wait = Backoff(attempt);
            }

            if (_logger is not null && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Azure AI Content Safety {Operation} failed with {Failure}; trying again in {Delay}.",
                    operation,
                    failure,
                    wait);
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<HttpRequestMessage> BuildRequestAsync(string operation, byte[] payload, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{_baseAddress}{operation}?api-version={ApiVersion}"))
        {
            Content = new ByteArrayContent(payload),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        if (_credential is null)
        {
            request.Headers.Add(ApiKeyHeader, ApiKey());
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", await TokenAsync(cancellationToken).ConfigureAwait(false));
        }

        return request;
    }

    private string ApiKey()
    {
        var named = string.IsNullOrWhiteSpace(_options.ApiKeyConfigurationName)
            ? null
            : _configuration?[_options.ApiKeyConfigurationName];

        return OutboundApiKey.Normalize(
                $"{nameof(AzureContentSafetyOptions)}.{nameof(AzureContentSafetyOptions.ApiKey)}",
                string.IsNullOrWhiteSpace(named) ? _options.ApiKey : named)
            ?? throw Failure("the request", "no API key: the configuration key that holds it has no value");
    }

    private async ValueTask<string> TokenAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _token) is { } current && current.RefreshAt > _timeProvider.GetUtcNow())
        {
            return current.Value;
        }

        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_token is { } refreshed && refreshed.RefreshAt > _timeProvider.GetUtcNow())
            {
                return refreshed.Value;
            }

            AccessToken token;
            var scope = string.IsNullOrWhiteSpace(_options.Audience) ? DefaultTokenScope : _options.Audience;

            try
            {
                token = await _credential!
                    .GetTokenAsync(new TokenRequestContext([scope]), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(exception, "The Azure AI Content Safety credential gave no token.");

                throw Failure("the request", $"no Microsoft Entra token ({exception.GetType().Name})");
            }

            Volatile.Write(ref _token, new Token(token.Token, token.RefreshOn ?? token.ExpiresOn - TokenRefreshMargin));

            return token.Token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private void Record(string operation, string outcome, long started)
        => _metrics.RecordRequest(operation, outcome, _timeProvider.GetElapsedTime(started));

    private TraconException Fail(string operation, string failure, int attempts)
    {
        _logger?.LogWarning(
            "Azure AI Content Safety {Operation} failed with {Failure} after {Attempts} attempts.",
            operation,
            failure,
            attempts);

        return Failure(operation, $"{failure} after {attempts.ToString(CultureInfo.InvariantCulture)} attempt(s)");
    }

    private static bool IsRetriable(HttpStatusCode status)
        => status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)status >= 500;

    internal static TimeSpan Backoff(int attempt)
    {
        var wait = TimeSpan.FromTicks(InitialBackoff.Ticks * (1L << Math.Clamp(attempt - 1, 0, 16)));

        return wait < ProviderRetryAfter.MaximumHonoredDelay ? wait : ProviderRetryAfter.MaximumHonoredDelay;
    }

    /// <summary>The delay the service asked for, when it is at most <see cref="ProviderRetryAfter.MaximumHonoredDelay"/>.</summary>
    internal static TimeSpan? RetryAfter(HttpResponseHeaders headers, DateTimeOffset now)
    {
        TimeSpan? asked = null;

        foreach (var header in (ReadOnlySpan<string>)["retry-after-ms", "x-ms-retry-after-ms"])
        {
            if (headers.TryGetValues(header, out var values) &&
                long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds))
            {
                asked = TimeSpan.FromMilliseconds(Math.Min(milliseconds, int.MaxValue));

                break;
            }
        }

        asked ??= headers.RetryAfter?.Delta ?? (headers.RetryAfter?.Date is { } date ? date - now : null);

        return asked is not { } delay ? null
            : delay < TimeSpan.Zero ? TimeSpan.Zero
            : delay <= ProviderRetryAfter.MaximumHonoredDelay ? delay
            : null;
    }

    /// <summary>The service's error code, when it is a plain token: it names the failure and carries no content.</summary>
    private static string ErrorCode(HttpResponseMessage response)
        => response.Headers.TryGetValues("x-ms-error-code", out var values) &&
           values.FirstOrDefault() is { Length: > 0 and <= 64 } code &&
           code.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.')
            ? $" ({code})"
            : string.Empty;

    private static SocketsHttpHandler CreateHandler()
        => new()
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };

    private sealed record Token(string Value, DateTimeOffset RefreshAt);
}
