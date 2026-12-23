using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Writes the events of a single run into <see cref="IRunStore"/> and
/// produces the sequence number.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The sequence number is produced by a single writer, one event at a
/// time.</strong> Numbering an event, writing it to the store and handing it to
/// every <see cref="IRunEventSink"/> happen as one step, and the next event
/// waits for it. A run writes from more than one place at once (concurrent tool
/// calls, a child run writing into its parent's writer, a workflow's executors
/// next to its event pump), so without that the store and the sinks could see
/// event 6 before event 5. This keeps the event order deterministic and
/// guarantees that live streaming and replay produce the same result.
/// </para>
/// <para>
/// A store or a sink therefore must not call <see cref="AppendAsync"/> on the
/// writer whose event it is handling: that append would wait for the very event
/// it is part of. From a sink, such an append throws
/// <see cref="InvalidOperationException"/> instead of waiting, and the sink is
/// disabled for the run.
/// </para>
/// <para>
/// <strong>Streamed text is written behind the stream.</strong> A message or reasoning
/// delta is numbered and handed to the sinks under that same step, but its store write is
/// queued and made by a task of its own (<see cref="TraconRunRecordingOptions.WriteDeltasBehind"/>):
/// the stream does not wait for the store once per chunk, and the chunks that queue while a
/// group is being written go out together in one <see cref="IRunStore.AppendEventsAsync"/> call.
/// Any other event first waits until the queue is empty and is then written as before, so the store
/// holds the events in the order of their sequence numbers; the end of the run does the same, with no
/// cancellation and within <see cref="CompletionBudget"/>. What a process that dies leaves is a prefix of
/// the stream.
/// </para>
/// <para>
/// <strong>Store failures do not interrupt the run.</strong> Observability
/// must not break functionality. Every write failure is logged and
/// swallowed; once the writer hits a failure, it moves into the
/// <see cref="IsDisabled"/> state and attempts no further writes for that run,
/// except the closing write, which is tried again after a short pause so that
/// one failed event does not leave the run record <c>Running</c>.
/// </para>
/// <para>
/// <strong>The loss is counted, not only logged.</strong> Every lost write
/// increments <see cref="TraconDiagnostics.RunRecordingFailureCounterName"/>,
/// tagged with the tenant and the stage it was lost at, so that a hole in a
/// run's evidence is something a dashboard shows rather than something a
/// reader of logs eventually notices.
/// </para>
/// <para>
/// Tracon creates one writer for each run. Code that runs inside a run, such as a
/// tool, reads it from <see cref="AgentRunScope.Writer"/> of <see cref="TraconRunContext.Current"/>
/// and appends its own events with <see cref="AppendAsync"/>.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The append gate is a SemaphoreSlim whose wait handle is never created; it holds no unmanaged resource, and making the per-run writer disposable would put a Dispose obligation on every caller of a public type.")]
public sealed partial class RunEventWriter
{
    private readonly IRunStore _store;
    private readonly TraconRunRecordingOptions _options;
    private readonly ILogger _logger;
    private readonly IReadOnlyList<IRunEventSink> _sinks;
    // Claimed with Interlocked, for the same reason _disabled is: two events can
    // reach the same sink at once (concurrent tool calls, and a child run writing
    // into the root run's writer), and both would otherwise see the sink as live,
    // both fail, and both count. A plain bool[] write also carries no barrier, so a
    // second thread could keep calling a sink that is already known to be broken.
    private readonly int[] _sinkDisabled;

    // Set once when the live hook fails; the hook is per run, so it stays off for the rest of the run.
    private int _liveSignalsOff;
    private readonly TraconMetrics? _metrics;
    private readonly TimeProvider _timeProvider;

    /// <summary>How long the writer waits before it asks the store for the closing write again.</summary>
    internal static readonly TimeSpan CompletionRetryPause = TimeSpan.FromMilliseconds(250);

    // The first try and one more.
    private const int CompletionAttempts = 2;

    /// <summary>How long the closing write may take, after a failure, before the writer gives it up.</summary>
    internal static readonly TimeSpan CompletionBudget = TimeSpan.FromSeconds(5);

    // Numbering, the store write and the sink dispatch of ONE event form
    // a single step. Without it two writers took 5 and 6, the second one's store
    // write and dispatch overtook the first one's, and a sink saw 6 before 5 -
    // against IRunEventSink's documented "in sequence order". Uncontended,
    // WaitAsync completes synchronously and allocates nothing, so the hot path
    // (one writer, one event at a time) pays one interlocked operation. No
    // kernel handle is ever created (AvailableWaitHandle is not read), so the
    // semaphore needs no disposal.
    private readonly SemaphoreSlim _appendGate = new(1, 1);

    /// <summary>The most streamed events that are numbered and not yet in the store - queued, or in the group being written - before the stream waits for the store.</summary>
    internal const int MaxQueuedEvents = 1024;

    /// <summary>The most characters of text those events hold; an event that arrives while none is waiting is accepted whatever its size.</summary>
    internal const int MaxQueuedCharacters = 256 * 1024;

    // The queue of deltas that are numbered but not yet in the store. Every member below is guarded by
    // _queueLock, which is held for a few instructions and never across an await. Events enter under
    // _appendGate (so they enter in sequence order) and leave through the one drain, which takes the whole
    // queue by swapping two lists: nothing is allocated per group once the lists have grown.
    private readonly Lock _queueLock = new();
    private List<RunEvent>? _queued;
    private List<RunEvent>? _inFlight;
    private int _queuedCount;
    private int _queuedCharacters;
    private int _inFlightCount;
    private int _inFlightCharacters;
    private TaskCompletionSource? _idle;
    private DrainWorkItem? _drainWork;

    // True from the moment the first event is queued until the drain has found the queue empty. Written under
    // _queueLock; read without it, only as a hint (a stale false is impossible for a reader that holds
    // _appendGate: the flag is set under that gate, and only the drain clears it).
    private volatile bool _draining;

    // The writer whose sinks are being called on this flow. A sink that appends to
    // the run it is handling - directly, or by running an agent inline that writes
    // into the ambient run - would wait for itself on _appendGate and hang the run
    // for good; the append throws instead, and the sink is disabled like any
    // failing sink. Written only around a sink call (no cost without sinks); it
    // flows into the awaited sink and never back to the caller.
    private static readonly AsyncLocal<RunEventWriter?> DispatchingWriter = new();

    private long _sequence;

    // Whether the run id was minted for this writer; see the constructor. Only the start reads it.
    private readonly bool _runIdIsNew;

    // Whether the call that opens this run's row was made. Set just BEFORE StartRunAsync is called, never after it
    // answers: a call that was sent and ended without an answer (a timeout, a stop that arrived after the store took
    // the row) may have written the row, and the writer cannot tell, so it counts as sent. Only a call that was never
    // made counts as not sent, and only then can the closing write be left out: there is no row to close.
    private volatile bool _rowSent;

    // The failure the closing write ended with, kept so that a caller that must tell a closed row from an open one
    // (a run closed from outside the runner) can read it: the writer swallows the failure like every other store error.
    private Exception? _closingFailure;

    // Set when the run's row turned out to be closed by another party before this run began: the start found it cancelled,
    // or the move out of the queue found it closed. The run does not begin, and its end is that party's: the closing write,
    // the closing event and the sinks are all left out (see CompleteAsync).
    private volatile bool _closedElsewhere;

    // Set when the closing write found the row closed already: the store left it as it was.
    private volatile bool _closingRefused;

    // Whether the store answered the call that opened this run's row, or the row was adopted open. A row that was sent and
    // got no answer (a stop that arrived during the call, a store that failed) may be a row the store refused to open
    // because another party had closed it: such a run is closed row first, and announced only when its close wrote the row.
    private volatile bool _startAnswered;

    // Backs IsDisabled. An int rather than a bool so that the transition can be
    // claimed exactly once: two writes racing into the same failure must log
    // twice (they are two different diagnostics) but count once, because the
    // counter measures runs that lost their record, not exceptions observed.
    private int _disabled;

    /// <summary>Creates a new writer.</summary>
    /// <param name="store">The store the events are written to.</param>
    /// <param name="options">The recording detail settings.</param>
    /// <param name="logger">The logger write failures are reported to.</param>
    /// <param name="runId">The run identity.</param>
    /// <param name="metrics">
    /// The metric set the lost writes are counted on.
    /// <see langword="null"/> disables counting and changes nothing else.
    /// </param>
    /// <param name="sinks">
    /// The observers to fan every event out to, in addition to <paramref name="store"/>.
    /// <see langword="null"/> or empty runs the identical hot path as before this
    /// extension point existed — no allocation, no branching difference.
    /// </param>
    /// <param name="timeProvider">
    /// The clock the events and the run's end are stamped with: the one its start came from, so a
    /// run's times are on one clock (a continuation's spent time subtracts the start from the last
    /// event). <see langword="null"/> is the system clock.
    /// </param>
    /// <param name="runIdIsNew">
    /// Whether <paramref name="runId"/> was made for this writer a moment ago, so that no attempt before this one can
    /// have written an event under it. The start then does not ask the store where an earlier attempt stopped.
    /// <see langword="false"/> keeps the question: an id somebody else chose (a job worker hands the same one to every
    /// attempt) may be a retry, and only the store knows.
    /// </param>
    /// <exception cref="ArgumentNullException">One of the required dependencies is <see langword="null"/>.</exception>
    internal RunEventWriter(
        IRunStore store,
        TraconRunRecordingOptions options,
        ILogger logger,
        Guid runId,
        TraconMetrics? metrics,
        IReadOnlyList<IRunEventSink>? sinks = null,
        TimeProvider? timeProvider = null,
        bool runIdIsNew = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _options = options;
        _logger = logger;
        RunId = runId;
        _runIdIsNew = runIdIsNew;
        _metrics = metrics;
        _sinks = sinks is { Count: > 0 } ? sinks : [];
        _sinkDisabled = new int[_sinks.Count];
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Gets the identity of the run this writer writes to.</summary>
    public Guid RunId { get; }

    /// <summary>
    /// The stream of the root run this writer records, for the events it shows while the run goes on
    /// (<see cref="RunLiveSignals"/>); <see langword="null"/> when no stream asked.
    /// </summary>
    internal Func<RunEvent, CancellationToken, ValueTask>? LiveSignals { get; set; }

    /// <summary>
    /// Gets the tenant of the run this writer writes to. Stamped onto every sub-write
    /// as defense in depth.
    /// </summary>
    /// <remarks>
    /// The value is the run's own tenant, which Tracon stamps when it starts the
    /// run (<see cref="RunStartInfo.TenantId"/>) — NOT the <em>ambient</em> tenant.
    /// It can deliberately override the ambient tenant (this is how workflows and
    /// job queues work). A writer whose run was never started stays
    /// <see langword="null"/> and no tenant check is performed.
    /// </remarks>
    public string? TenantId { get; private set; }

    /// <summary>
    /// Gets whether the writer was disabled because it hit a store failure.
    /// A disabled writer silently does nothing, except that the closing write is
    /// still attempted.
    /// </summary>
    public bool IsDisabled => Volatile.Read(ref _disabled) != 0;

    /// <summary>Gets whether <c>RecordToolPayloads</c> is on, so event payloads are written.</summary>
    internal bool RecordsToolPayloads => _options.RecordToolPayloads;

    /// <summary>Gets the number of events written.</summary>
    public long EventCount => Interlocked.Read(ref _sequence);

    /// <summary>
    /// Gets whether the writer closes a run that something other than its runner ends, which changes the order of the three
    /// things a close does and drops the writer's second try.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The runner writes the closing event first and the row last: a reader that follows the run reads its status before its
    /// events, so a row that closes before its event is appended can be read as over by a reader that then misses the event.
    /// A run closed from outside is closed <strong>row first</strong>: the event is appended and handed to the sinks only
    /// once the row is closed. A close the store refuses then leaves nothing behind, no event in the run's history and no
    /// word to the sinks about an end that did not happen, and a caller that tries again (the next scan of an expiry service)
    /// does not leave a second closing event for each try. The price is three things the order cannot take back:
    /// </para>
    /// <list type="number">
    /// <item>
    /// A reader that polls the status can finish, in the window of a store call between the row and the event, without the
    /// closing event.
    /// </item>
    /// <item>
    /// A process that dies between the two leaves a closed row with no closing event in the run's history, and the sinks were
    /// never told. Nothing repairs it: reconciliation collects runs that are still <see cref="RunStatus.Running"/>, and this
    /// one is not.
    /// </item>
    /// <item>
    /// An event the store refuses after the row was closed (the store went away, or the number was taken by another closer of
    /// the same run) leaves <see cref="RunRecord.EventCount"/> one above the events the run holds, and the close itself
    /// reports success: the row is the answer, and the event is written best effort.
    /// </item>
    /// </list>
    /// <para>
    /// Two closers of the same run, at once or one after the other, are told apart by the store: it closes the row for one of
    /// them and leaves a closed row as it is for the other (<see cref="IRunStore.CompleteRunAsync"/> returns
    /// <see langword="false"/>), which then appends nothing and tells no sink, so the sinks hear one end and the row holds
    /// what the first of them wrote.
    /// </para>
    /// <para>
    /// The writer's own second try after a pause is dropped as well: each caller already answers a store that refuses (a
    /// scan that tries again on the next pass, a call that answers 503, a log line), and a pause on the writer's clock would
    /// only delay that answer.
    /// </para>
    /// </remarks>
    internal bool ClosesFromOutside { get; init; }

    /// <summary>Gets whether the row of the run was sent to the store, so the closing write has a row to close.</summary>
    internal bool RowSent => _rowSent;

    /// <summary>
    /// Gets whether the store answered the call that opened this run's row, or the row was adopted open: the row is in the
    /// store. <see langword="false"/> when the start was never sent, was refused or failed.
    /// </summary>
    internal bool StartAnswered => _startAnswered;

    /// <summary>
    /// Gets the failure the closing write of <see cref="CompleteAsync"/> gave up on; <see langword="null"/> when the row
    /// was closed or the write was not tried.
    /// </summary>
    internal Exception? ClosingFailure => Volatile.Read(ref _closingFailure);

    /// <summary>
    /// Gets whether the start found the run's row cancelled by another party, so the run must not begin
    /// (<see cref="IRunStore.StartRunAsync"/> leaves such a row as it is).
    /// </summary>
    /// <remarks>
    /// The writer wrote nothing: no start event, nothing to the sinks. <see cref="CompleteAsync"/> leaves the row, the stream
    /// and the sinks alone too: the run's end is the one the party that cancelled it wrote and announced.
    /// </remarks>
    internal bool StartRefused { get; private set; }

    /// <summary>
    /// Gets whether the closing write of <see cref="CompleteAsync"/> found the row closed already, so the store left it as it
    /// was (<see cref="IRunStore.CompleteRunAsync"/> returned <see langword="false"/>).
    /// </summary>
    internal bool ClosingRefused => _closingRefused;

    /// <summary>Opens the run record and writes the first event.</summary>
    /// <param name="info">The start information.</param>
    /// <param name="query">
    /// The text of the first user message that triggered this run. It is the
    /// only source for production-to-eval case promotion:
    /// outside <c>run_events</c> the input text is not persisted anywhere,
    /// and the session is recorded only at the end of a SUCCESSFUL run (see
    /// <c>AgentEndpoints.AgentRunStream</c>) — so the query of a failed run
    /// can ONLY be read from here.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The start event as the store and the sinks have it; <see langword="null"/> when the writer wrote none.</returns>
    internal async ValueTask<RunEvent?> StartAsync(RunStartInfo info, string? query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);

        // The run's own tenant. Every subsequent sub-write carries this.
        TenantId = info.TenantId;

        if (IsDisabled)
        {
            return null;
        }

        // A stop that is already in force sends nothing: the writer knows it did not ask the store, so the closing
        // write has no row to close. Without this line a store that ignores the token would write the row, and one that
        // honours it would refuse the call, and the writer could not tell the two apart.
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            _rowSent = true;

            var row = await _store.StartRunAsync(info, cancellationToken).ConfigureAwait(false);

            // 🚨 A cancelled row is not opened again: the store left it as it was and returned it. The run was cancelled
            // after its job was taken and before this start (the cancel came from an instance that does not hold the run),
            // and its end is the canceller's: nothing is written, no sink is told, and the run must not begin.
            if (row is { Status: RunStatus.Canceled } && info.Status != RunStatus.Canceled)
            {
                StartRefused = true;
                _closedElsewhere = true;

                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Run {RunId} was cancelled before it started; it does not start.", RunId);
                }

                return null;
            }

            _startAnswered = true;

            // 🚨 A retried run keeps its identity: StartRunAsync UPSERTS the row
            // rather than opening a second one. The event stream has no such
            // upsert - it is append-only and (run_id, seq) is unique - so a second
            // attempt that restarted its numbering at zero collided with the first
            // attempt's events. The collision disabled this writer for the rest of
            // the run, and CompleteAsync then skipped CompleteRunAsync silently:
            // the work finished, the job said Completed, and the run stayed in
            // Running forever with no usage and no cost. That is not
            // an edge case - it was the deterministic outcome of EVERY lease
            // takeover, which is the entire point of the feature.
            //
            // The question is a round-trip, and it is asked for the retry only. An id minted for this writer has no
            // earlier attempt, so the answer is known to be "none" and a run that streams over a network store does not
            // wait for it before its first event.
            if (!_runIdIsNew)
            {
                var lastSequence = await _store
                    .GetLastEventSequenceAsync(info.RunId, cancellationToken)
                    .ConfigureAwait(false);

                if (lastSequence is { } written)
                {
                    _sequence = written + 1;
                }
            }
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            Disable(ex, RunRecordingStages.Start);
            return null;
        }

        return await AppendAsync(new RunEventDraft(RunEventType.RunStarted) { Text = query }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes over the numbering of a run whose row some other party opened, so that the writer can close it with
    /// <see cref="CompleteAsync"/> like the runner does.
    /// </summary>
    /// <param name="tenantId">The tenant of the run.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// The row was sent, so the closing write is made. The next sequence number is read from the store by the run id alone:
    /// the question names no tenant, so a background service that has no ambient tenant reads another tenant's run right.
    /// A store that cannot answer fails the call, and the run is left as it was.
    /// </remarks>
    internal async ValueTask AdoptAsync(string? tenantId, CancellationToken cancellationToken = default)
    {
        TenantId = tenantId;
        _rowSent = true;
        _startAnswered = true;

        var last = await _store.GetLastEventSequenceAsync(RunId, cancellationToken).ConfigureAwait(false);

        _sequence = last is { } written ? written + 1 : 0;
    }

    /// <summary>
    /// Hands an event the store wrote itself to the sinks.
    /// </summary>
    /// <param name="runEvent">The event, as the store holds it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// For the closing event of an orphaned run: the store writes it in the statement that closes the row, and no writer
    /// numbered it. Taken under the same gate as every other event of the run, so the sinks see it in order.
    /// </remarks>
    internal async ValueTask AnnounceAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runEvent);

        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await DispatchToSinksAsync(runEvent, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>
    /// Moves a run that <see cref="StartAsync"/> opened <see cref="RunStatus.Queued"/> to the status in
    /// <paramref name="running"/>, once the process has what the run waited for.
    /// </summary>
    /// <param name="running">
    /// The start information the run was opened with, with <see cref="RunStartInfo.Status"/> changed.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="false"/> when the row was closed while the run waited, so the run must not start;
    /// <see langword="true"/> otherwise, including when the store could not be asked.
    /// </returns>
    /// <remarks>
    /// Writes the row again (<see cref="IRunStore.PromoteQueuedRunAsync"/>) and appends no event: the
    /// stream already says the run started. A row that is no longer <see cref="RunStatus.Queued"/> is left as it is: the
    /// job of a run that waited for a slot can be cancelled on another instance, which closes the row because it does not
    /// hold the run, and writing <see cref="RunStatus.Running"/> over that would reopen a closed row. A row that reads
    /// <see cref="RunStatus.Running"/> already is not a reason to stop. A store failure is logged and ignored, and the writer
    /// stays usable: the row only shows <see cref="RunStatus.Queued"/> for a run that is already going, and the
    /// closing write at the end of the run still lands. Disabling the writer here would cost a finished run its
    /// closing write and leave its row to be closed as an orphan.
    /// </remarks>
    internal async ValueTask<bool> PromoteAsync(RunStartInfo running, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(running);

        if (IsDisabled)
        {
            return true;
        }

        try
        {
            if (await _store.PromoteQueuedRunAsync(running, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            // The row left the queue before this write. Closed means the run is over; anything else (another writer moved it
            // already) leaves the run its slot.
            var row = await _store.GetRunAsync(running.RunId, cancellationToken).ConfigureAwait(false);

            if (row is { Status: RunStatus.Completed or RunStatus.Failed or RunStatus.Canceled })
            {
                // The row's end is the party's that closed it: the close of this run writes and announces nothing.
                _closedElsewhere = true;

                _logger.LogWarning(
                    "Run {RunId} has its concurrency slot but its record was closed as {Status} while it waited; the run does not start.",
                    RunId,
                    row.Status);

                return false;
            }

            return true;
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            _logger.LogWarning(
                ex,
                "Run {RunId} has its concurrency slot but its record could not be moved from Queued to Running; the run continues and its record is closed at the end.",
                RunId);

            return true;
        }
    }

    /// <summary>
    /// Writes this run's "still here" mark now, instead of at the next heartbeat cycle.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// For a run opened <see cref="RunStatus.Queued"/> in the process that will run it: the reconciliation
    /// scan closes a <c>Queued</c> row only when it has a heartbeat, so a process that stops before its first
    /// cycle would otherwise leave the row queued for good. A failure is logged and ignored; the cycle
    /// that follows writes the mark again, and the writer stays usable.
    /// </remarks>
    internal async ValueTask TouchHeartbeatAsync(CancellationToken cancellationToken = default)
    {
        if (IsDisabled)
        {
            return;
        }

        try
        {
            await _store.TouchHeartbeatAsync([RunId], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "The first heartbeat of run {RunId} could not be written; the next cycle writes it.", RunId);
        }
    }

    /// <summary>The text of the closing event of a run that was canceled and carries no error of its own.</summary>
    internal const string CanceledText = "The run was canceled.";

    /// <summary>
    /// What an event text or payload cut at
    /// <see cref="TraconRunRecordingOptions.MaxPayloadLength"/> ends with.
    /// </summary>
    /// <remarks>
    /// A reader that takes an event text as content checks for it rather than
    /// using a cut text as if it were whole: promotion reads the query from the
    /// <c>RunStarted</c> text when no input was recorded.
    /// </remarks>
    internal const string TruncationMarker = "…[truncated]";

    /// <summary>Gives up on the store for this run and records that the evidence was lost.</summary>
    /// <param name="exception">The failure that ended recording.</param>
    /// <param name="stage">The <see cref="RunRecordingStages"/> value the write was lost at.</param>
    /// <remarks>
    /// Nothing in here may throw. This runs inside the catch block whose entire
    /// purpose is that a recording failure does not interrupt the run, so counting
    /// and logging are the only work done.
    /// </remarks>
    private void Disable(Exception exception, string stage)
    {
        // Only the first caller counts; see the _disabled field.
        if (Interlocked.Exchange(ref _disabled, 1) == 0)
        {
            _metrics?.RecordRunRecordingFailure(TenantId, stage);
        }

        _logger.LogWarning(
            exception,
            "Tracon run recording was disabled ({Reason}). Run {RunId} continues normally.",
            RunRecordingStages.Describe(stage),
            RunId);
    }
}

/// <summary>
/// Represents the information an event carries before its sequence number and
/// timestamp are assigned.
/// </summary>
/// <param name="Type">The event type.</param>
public readonly record struct RunEventDraft(RunEventType Type)
{
    /// <summary>Gets the text content.</summary>
    /// <remarks>
    /// <see cref="RunEventWriter.AppendAsync"/> cuts it, and <see cref="Payload"/>, at
    /// <see cref="TraconRunRecordingOptions.MaxPayloadLength"/> characters (8192 by default; zero or less keeps it whole)
    /// and ends a cut one with <c>…[truncated]</c>. A store writes what it is given. A longer document belongs in a store of
    /// your own, with its key in the event.
    /// </remarks>
    public string? Text { get; init; }

    /// <summary>Gets the tool name.</summary>
    public string? ToolName { get; init; }

    /// <summary>Gets the tool call identity.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>Gets the free-form JSON payload.</summary>
    public string? Payload { get; init; }

    /// <summary>
    /// Gets whether <see cref="Payload"/> holds identifiers only, never content, so it is written with
    /// <c>RecordToolPayloads</c> off. <see langword="false"/> by default.
    /// </summary>
    /// <remarks>
    /// <c>internal</c>: only the run recorder knows what a payload holds. A consumer appending its own event cannot mark
    /// it.
    /// </remarks>
    internal bool PayloadHoldsIdsOnly { get; init; }

    /// <summary>
    /// Gets the time to stamp on the event instead of the time it is appended. <see langword="null"/>, the default,
    /// stamps the writer's clock.
    /// </summary>
    /// <remarks>
    /// <c>internal</c>: only the run recorder sets it, for a tool call it writes from the tool-call ledger when the
    /// run closes. A consumer appending its own event always gets the time of the append.
    /// </remarks>
    internal DateTimeOffset? Timestamp { get; init; }

    /// <summary>
    /// Gets the namespaced type that qualifies a <see cref="RunEventType.Custom"/>
    /// event.
    /// </summary>
    /// <remarks>
    /// Required when <see cref="Type"/> is <see cref="RunEventType.Custom"/>;
    /// must be <see langword="null"/> otherwise. 1-128 characters: lowercase
    /// ASCII letters, digits, <c>.</c>, <c>_</c>, or <c>-</c>, starting with a
    /// letter or digit — the same shape as a job handler key. The
    /// <c>"tracon."</c> prefix is reserved; pick your own namespace
    /// (e.g. <c>"contoso.preview-ready"</c>). <see cref="RunEventWriter.AppendAsync"/>
    /// throws <see cref="ArgumentException"/> for a draft that violates either rule.
    /// </remarks>
    public string? CustomType { get; init; }
}
