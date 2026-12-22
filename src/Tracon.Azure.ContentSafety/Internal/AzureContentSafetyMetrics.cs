using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Tracon;

/// <summary>The guard's instruments on the <c>Tracon</c> meter.</summary>
internal sealed class AzureContentSafetyMetrics : IDisposable
{
    internal const string RequestCounterName = "tracon.content_safety.requests";
    internal const string RequestDurationName = "tracon.content_safety.request.duration";
    internal const string CacheHitCounterName = "tracon.content_safety.cache.hits";
    internal const string OperationTag = "tracon.content_safety.operation";
    internal const string OutcomeTag = "tracon.content_safety.outcome";

    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Counter<long> _requests;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _cacheHits;

    public AzureContentSafetyMetrics(IMeterFactory? meterFactory)
    {
        _ownsMeter = meterFactory is null;
        _meter = meterFactory is null ? new Meter(TraconDiagnostics.MeterName) : meterFactory.Create(TraconDiagnostics.MeterName);

        _requests = _meter.CreateCounter<long>(
            RequestCounterName,
            unit: "{request}",
            description: "Requests sent to Azure AI Content Safety, one per try.");
        _duration = _meter.CreateHistogram<double>(
            RequestDurationName,
            unit: "s",
            description: "Duration of one request to Azure AI Content Safety.");
        _cacheHits = _meter.CreateCounter<long>(
            CacheHitCounterName,
            unit: "{hit}",
            description: "Inspections answered by the cache of allowed verdicts instead of a request.");
    }

    public void RecordRequest(string operation, string outcome, TimeSpan duration)
    {
        var tags = new TagList
        {
            { OperationTag, operation },
            { OutcomeTag, outcome },
        };

        _requests.Add(1, tags);
        _duration.Record(duration.TotalSeconds, tags);
    }

    public void RecordCacheHit(string operation)
        => _cacheHits.Add(1, new KeyValuePair<string, object?>(OperationTag, operation));

    public void Dispose()
    {
        // A factory owns the meters it creates.
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }
}
