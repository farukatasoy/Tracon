using Microsoft.Extensions.Configuration;

namespace Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

/// <summary>The guards as the container builds them, over a scripted transport and a manual clock.</summary>
internal sealed class GuardHarness : IDisposable
{
    internal const string Key = "very-secret-content-safety-key-TEST-7b1c";

    private readonly AzureContentSafetyMetrics _metrics = new(meterFactory: null);

    public GuardHarness(
        HttpMessageHandler handler,
        Action<AzureContentSafetyOptions>? configure = null,
        IConfiguration? configuration = null,
        ManualClock? clock = null)
    {
        Options = new AzureContentSafetyOptions
        {
            Endpoint = new Uri("https://safety.example.test/"),
            ApiKey = Key,
        };
        configure?.Invoke(Options);

        Clock = clock ?? new ManualClock();
        Client = new AzureContentSafetyClient(Options, configuration, Clock, _metrics, logger: null, handler);
        Cache = new VerdictCache(Options.VerdictCacheSize, Options.VerdictCacheDuration, Clock);
        Text = new AzureContentSafetyTextGuard(Options, Client, Cache, _metrics);
        Image = new AzureContentSafetyImageGuard(Options, Client, Cache, _metrics);
    }

    public AzureContentSafetyOptions Options { get; }

    public ManualClock Clock { get; }

    public AzureContentSafetyClient Client { get; }

    public VerdictCache Cache { get; }

    public AzureContentSafetyTextGuard Text { get; }

    public AzureContentSafetyImageGuard Image { get; }

    public ValueTask<ContentGuardResult> InspectAsync(
        string text,
        ContentGuardSource source = ContentGuardSource.UserMessage,
        ContentGuardDirection direction = ContentGuardDirection.Input,
        string? tenant = "acme",
        CancellationToken cancellationToken = default)
        => Text.InspectAsync(
            new ContentGuardContext { Direction = direction, Text = text, Source = source, TenantId = tenant },
            cancellationToken.CanBeCanceled ? cancellationToken : TestContext.Current.CancellationToken);

    public ValueTask<ContentGuardResult> InspectImageAsync(
        ReadOnlyMemory<byte> data,
        string mediaType = "image/png",
        string? tenant = "acme")
        => Image.InspectAsync(
            new MediaGuardContext
            {
                Direction = ContentGuardDirection.Input,
                Data = data,
                MediaType = mediaType,
                TenantId = tenant,
            },
            TestContext.Current.CancellationToken);

    /// <summary>A PNG file's first bytes followed by a payload.</summary>
    public static byte[] Png(int length = 64)
    {
        var data = new byte[length];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(data, 0);

        return data;
    }

    public void Dispose()
    {
        Client.Dispose();
        _metrics.Dispose();
    }
}
