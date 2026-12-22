using System.Diagnostics.Metrics;
using System.Net;
using Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>One request counter and duration per try, and a counter for what the cache answered.</summary>
public sealed class AzureContentSafetyMetricsTests
{
    [Fact]
    public async Task Each_try_and_each_cache_hit_is_counted()
    {
        using var factory = new SingleMeterFactory();
        using var metrics = new AzureContentSafetyMetrics(factory);
        var measurements = new List<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (ReferenceEquals(instrument.Meter, factory.Meter))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => measurements.Add($"{instrument.Name} {value} {Describe(tags)}"));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => measurements.Add($"{instrument.Name} {Describe(tags)}"));
        listener.Start();

        var clock = new ManualClock();
        var answers = 0;
        var options = new AzureContentSafetyOptions
        {
            Endpoint = new Uri("https://safety.example.test/"),
            ApiKey = "key",
            PromptShields = false,
            RequestTimeout = TimeSpan.FromMinutes(5),
        };
        using var client = new AzureContentSafetyClient(
            options,
            configuration: null,
            clock,
            metrics,
            logger: null,
            new ScriptedHandler(_ => ++answers == 1
                ? ScriptedHandler.Answer(HttpStatusCode.TooManyRequests)
                : ScriptedHandler.Ok(ScriptedHandler.Ratings())));
        var guard = new AzureContentSafetyTextGuard(options, client, new VerdictCache(10, TimeSpan.FromMinutes(1), clock), metrics);
        var context = new ContentGuardContext { Direction = ContentGuardDirection.Output, Text = "text" };

        var first = guard.InspectAsync(context, TestContext.Current.CancellationToken).AsTask();
        await clock.AdvanceUntilAsync(first);
        await guard.InspectAsync(context, TestContext.Current.CancellationToken);

        measurements.ShouldBe(
        [
            "tracon.content_safety.requests 1 tracon.content_safety.operation=text:analyze,tracon.content_safety.outcome=throttled",
            "tracon.content_safety.request.duration tracon.content_safety.operation=text:analyze,tracon.content_safety.outcome=throttled",
            "tracon.content_safety.requests 1 tracon.content_safety.operation=text:analyze,tracon.content_safety.outcome=ok",
            "tracon.content_safety.request.duration tracon.content_safety.operation=text:analyze,tracon.content_safety.outcome=ok",
            "tracon.content_safety.cache.hits 1 tracon.content_safety.operation=text:analyze",
        ]);
    }

    private static string Describe(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        => string.Join(',', tags.ToArray().Select(static tag => $"{tag.Key}={tag.Value}").Order(StringComparer.Ordinal));

    private sealed class SingleMeterFactory : IMeterFactory
    {
        public Meter Meter { get; } = new(TraconDiagnostics.MeterName);

        public Meter Create(MeterOptions options) => Meter;

        public void Dispose() => Meter.Dispose();
    }
}
