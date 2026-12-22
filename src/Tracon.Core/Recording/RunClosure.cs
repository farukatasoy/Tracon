using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Closes a run from outside the runner that opened it: the one place every such close goes through, so that the
/// terminal event is written to the stream and handed to every registered <see cref="IRunEventSink"/>.
/// </summary>
/// <remarks>
/// <para>
/// A run's runner closes it with <see cref="RunEventWriter.CompleteAsync"/>, which numbers the closing event, stores it,
/// hands it to the sinks and writes the row. Something else closes a run when the runner cannot: a request that expired
/// while the run waited, an operator's cancel of a queued run, a job the queue refused, an answer that lost its claim.
/// Each of those used to write the row alone, so a sink saw the run start and never saw it end.
/// </para>
/// <para>
/// This type closes such a run with the runner's own writer. The event type, its text, its truncation, the sink
/// timeout, the rule that a failing sink never stops the others and the numbering are therefore the runner's, by
/// construction and not by a copy that would drift from them. The order is not: the runner writes the event first, and this
/// closes the row first (see <see cref="RunEventWriter.ClosesFromOutside"/>), so that a close the store refuses leaves no
/// event in the run's history and tells no sink about an end that did not happen. The closing write is tried once: each
/// caller answers a store that refuses in its own way.
/// </para>
/// <para>
/// <strong>The row is read, not assumed.</strong> A caller that closes a run whose row it has read passes the row, and its
/// usage and cost are written back: <see cref="IRunStore.CompleteRunAsync"/> replaces them with what the completion carries.
/// A caller that opened the row a moment ago passes none.
/// </para>
/// <para>
/// <strong>The tenant is the run's, never the ambient one.</strong> The next sequence number is read by the run id alone, and
/// the writes carry the tenant the caller names, so a background service with no tenant of its own closes another tenant's
/// run without colliding with its events.
/// </para>
/// <para>
/// <strong>The close is counted.</strong> The runner adds a run to <c>tracon.runs</c> when it ends one; a run closed here
/// never reaches that line, so a crashed or expired run was missing from the count of failed runs. Only a close this type
/// really made is counted.
/// </para>
/// <para>
/// <strong>A failed closing write is thrown</strong> and nothing else happened, so a caller keeps the handling it had for a
/// store that refuses (log and go on, try again on the next scan, answer <c>503</c>) and a try that follows starts clean.
/// </para>
/// </remarks>
internal sealed class RunClosure
{
    private readonly IReadOnlyList<IRunEventSink> _sinks;
    private readonly TraconRunRecordingOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly TraconMetrics? _metrics;

    /// <summary>Creates the closer.</summary>
    /// <param name="store">The store the event and the row are written to.</param>
    /// <param name="sinks">The observers the closing event goes to.</param>
    /// <param name="options">The recording settings: the payload limit and the sink timeout.</param>
    /// <param name="clock">The clock; the system clock when <see langword="null"/>.</param>
    /// <param name="logger">The logger a failing sink or store is reported to.</param>
    /// <param name="metrics">The metric set the lost writes are counted on; <see langword="null"/> counts nothing.</param>
    internal RunClosure(
        IRunStore store,
        IReadOnlyList<IRunEventSink> sinks,
        TraconRunRecordingOptions options,
        TimeProvider? clock,
        ILogger logger,
        TraconMetrics? metrics)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sinks);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        Store = store;
        _sinks = sinks;
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _metrics = metrics;
    }

    /// <summary>Builds the closer from the container, with every registered sink.</summary>
    /// <param name="provider">The container.</param>
    /// <returns>The closer.</returns>
    public static RunClosure Create(IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        return new RunClosure(
            provider.GetRequiredService<IRunStore>(),
            provider.GetServices<IRunEventSink>().ToArray(),
            provider.GetRequiredService<IOptions<TraconOptions>>().Value.RunRecording,
            provider.GetService<TimeProvider>(),
            provider.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory),
            provider.GetRequiredService<TraconMetrics>());
    }

    /// <summary>
    /// Builds a closer that writes to <paramref name="store"/> and reaches no sink: the stand-in for a host that builds
    /// a service by hand. The container always supplies the real one.
    /// </summary>
    /// <param name="store">The run store.</param>
    /// <param name="clock">The clock; the system clock when <see langword="null"/>.</param>
    /// <param name="logger">The logger; none when <see langword="null"/>.</param>
    /// <returns>The closer.</returns>
    public static RunClosure For(IRunStore store, TimeProvider? clock = null, ILogger? logger = null)
        => new(
            store,
            [],
            new TraconRunRecordingOptions(),
            clock,
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            metrics: null);

    private const string LoggerCategory = "Tracon.RunClosure";

    /// <summary>Tells whether an event is the one a closed run ends with, as the closer and the runner write it.</summary>
    /// <param name="type">The event type.</param>
    /// <returns><see langword="true"/> for <see cref="RunEventType.RunCompleted"/> and <see cref="RunEventType.RunFailed"/>.</returns>
    public static bool IsClosingEvent(RunEventType type) => type is RunEventType.RunCompleted or RunEventType.RunFailed;

    /// <summary>Gets the store the closer writes to.</summary>
    public IRunStore Store { get; }

    /// <summary>
    /// Closes the run: appends the terminal event, hands it to the sinks and writes the row.
    /// </summary>
    /// <param name="request">The run and how it ends.</param>
    /// <param name="cancellationToken">The cancellation token of the caller's writes.</param>
    /// <returns>
    /// <see langword="true"/> when this call closed the row, and the closing event was appended and handed to the sinks;
    /// <see langword="false"/> when the row was closed already (another party closed the run between the caller's read and
    /// this close), so nothing was written, appended or announced.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">The status is not one a run ends with.</exception>
    /// <exception cref="Exception">The store refused the closing write; nothing was appended and no sink was told.</exception>
    /// <remarks>
    /// The caller reads the row and decides whether a run should be closed at all, because each caller closes a different
    /// state (a queued row, a waiting run, an orphan). Another party can close the run between that read and this close: the
    /// store does not write over a closed row (<see cref="IRunStore.CompleteRunAsync"/>), and the answer says so, so a caller
    /// that records what it did (an audit entry, a result) records it only on <see langword="true"/>.
    /// </remarks>
    public async ValueTask<bool> CloseAsync(RunClosureRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Status is not (RunStatus.Completed or RunStatus.Failed or RunStatus.Canceled))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.Status,
                "A run is closed as Completed, Failed or Canceled.");
        }

        var writer = new RunEventWriter(Store, _options, _logger, request.RunId, _metrics, _sinks, _clock) { ClosesFromOutside = true };

        await writer.AdoptAsync(request.TenantId, cancellationToken).ConfigureAwait(false);

        await writer
            .CompleteAsync(
                request.Status,
                usage: request.Row?.Usage,
                error: request.Error,
                cost: request.Row?.Cost,
                nonTokenCost: request.Row?.NonTokenCost,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (writer.ClosingFailure is { } failure)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (writer.ClosingRefused)
        {
            return false;
        }

        await CountAsync(request, cancellationToken).ConfigureAwait(false);

        return true;
    }

    // The row is closed: a name that cannot be read must not undo that, and the count is worth more than its agent tag.
    private async ValueTask CountAsync(RunClosureRequest request, CancellationToken cancellationToken)
    {
        if (_metrics is null)
        {
            return;
        }

        var agentName = request.Row?.AgentName;

        if (agentName is null)
        {
            try
            {
                // 🚨 The tenant of the run, opened in this method's own body: the read answers for the ambient tenant, and a
                // background closer has none of its own.
                using var scope = request.TenantId is { } tenant ? AmbientTenantScope.Begin(tenant) : null;

                agentName = (await Store.GetRunAsync(request.RunId, cancellationToken).ConfigureAwait(false))?.AgentName;
            }
            catch (Exception exception)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(exception, "The agent name of closed run {RunId} could not be read for the run metric.", request.RunId);
                }
            }
        }

        _metrics.RecordRunClosedFromOutside(agentName ?? "unknown", request.Status, request.TenantId ?? "unknown");
    }

    /// <summary>
    /// Counts a run the store closed itself and hands the sinks its closing event
    /// (<see cref="IRunStore.ClaimOrphanedRunsAsync"/>).
    /// </summary>
    /// <param name="closed">The run the store returned, already closed as <see cref="RunStatus.Failed"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task. A sink's failure is logged and does not throw.</returns>
    /// <remarks>
    /// The store wrote the event in the statement that closed the row, so it has a number and a place in the stream already:
    /// the sequence is the last one the store holds, and the text is the one the run's error carries.
    /// </remarks>
    public async ValueTask AnnounceClosedAsync(RunRecord closed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(closed);

        _metrics?.RecordRunClosedFromOutside(closed.AgentName, RunStatus.Failed, closed.TenantId ?? "unknown");

        if (_sinks.Count == 0)
        {
            return;
        }

        var writer = new RunEventWriter(Store, _options, _logger, closed.Id, _metrics, _sinks, _clock);

        var last = await Store.GetLastEventSequenceAsync(closed.Id, cancellationToken).ConfigureAwait(false);

        await writer
            .AnnounceAsync(
                new RunEvent
                {
                    RunId = closed.Id,
                    Sequence = last ?? 0,
                    Type = RunEventType.RunFailed,
                    Timestamp = closed.CompletedAt ?? _clock.GetUtcNow(),
                    Text = closed.Error?.Message,
                    TenantId = closed.TenantId,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>A run to close from outside its runner, and how it ends.</summary>
internal sealed record RunClosureRequest
{
    /// <summary>Gets the run to close.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the tenant of the run: the one the store checks the write against.</summary>
    public required string? TenantId { get; init; }

    /// <summary>Gets how the run ends: <see cref="RunStatus.Completed"/>, <see cref="RunStatus.Failed"/> or <see cref="RunStatus.Canceled"/>.</summary>
    public required RunStatus Status { get; init; }

    /// <summary>Gets the error the row carries; its message is the text of a <see cref="RunStatus.Failed"/> event.</summary>
    public RunError? Error { get; init; }

    /// <summary>
    /// Gets the row the caller read before it decided to close it. Its usage and cost are written back, because the closing
    /// write replaces them; <see langword="null"/> for a row that never ran.
    /// </summary>
    public RunRecord? Row { get; init; }
}
