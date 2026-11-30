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
public sealed class RunEventWriter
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
    /// Two closers of the same run at once each write the row (a store does not protect a closed row) and each numbers its
    /// closing event the same: one is stored, and the other finds the number taken and stays silent, so the sinks hear one
    /// end. The row holds whatever the last of them wrote.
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
    /// Gets the failure the closing write of <see cref="CompleteAsync"/> gave up on; <see langword="null"/> when the row
    /// was closed or the write was not tried.
    /// </summary>
    internal Exception? ClosingFailure => Volatile.Read(ref _closingFailure);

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

            await _store.StartRunAsync(info, cancellationToken).ConfigureAwait(false);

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

    /// <summary>Appends an event to the stream and assigns its sequence number.</summary>
    /// <param name="draft">The event draft.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The event with its sequence number and timestamp assigned. The event
    /// is <strong>produced</strong> even if the store fails or the writer is
    /// disabled.
    /// </returns>
    /// <remarks>
    /// Returning the event is for workflow execution: the streaming endpoint
    /// must both write the same event to the store and send it to the client,
    /// and building it a second time would split the sequence number in two.
    /// Returning a value from a disabled writer is also deliberate — closing
    /// observability must not interrupt the response streaming to the client.
    /// </remarks>
    public ValueTask<RunEvent> AppendAsync(RunEventDraft draft, CancellationToken cancellationToken = default)
        => AppendCoreAsync(draft, allowReserved: false, toStore: true, cancellationToken);

    /// <summary>
    /// Appends an event whose <see cref="RunEventDraft.CustomType"/> falls
    /// under <see cref="RunEventCustomTypes.ReservedPrefix"/> — the one check
    /// <see cref="AppendAsync"/> exists to enforce against every OTHER
    /// caller. <c>internal</c> so only Tracon's own code (today: the
    /// quota threshold notice) can reach it; a consumer only ever sees the
    /// public, reserved-rejecting <see cref="AppendAsync"/>.
    /// </summary>
    /// <param name="draft">The event draft. <see cref="RunEventDraft.CustomType"/> must still be a valid shape.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The event with its sequence number and timestamp assigned.</returns>
    internal ValueTask<RunEvent> AppendReservedAsync(RunEventDraft draft, CancellationToken cancellationToken = default)
        => AppendCoreAsync(draft, allowReserved: true, toStore: true, cancellationToken);

    private async ValueTask<RunEvent> AppendCoreAsync(RunEventDraft draft, bool allowReserved, bool toStore, CancellationToken cancellationToken)
    {
        ValidateCustomType(draft, allowReserved);

        if (ReferenceEquals(DispatchingWriter.Value, this))
        {
            throw new InvalidOperationException(
                "An IRunEventSink cannot append to the run whose event it is handling: the run's events are " +
                "written one at a time, and this append would wait for the event the sink is still handling.");
        }

        // The caller's token, so a cancelled caller stops waiting just as its store
        // write would have stopped. A closing event after a cancellation is written
        // on CancellationToken.None and still takes its turn.
        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (toStore && !IsDisabled && IsStreamedDelta(draft.Type) && _options.WriteDeltasBehind)
            {
                return await AppendBehindAsync(draft, allowReserved, cancellationToken).ConfigureAwait(false);
            }

            // 🚨 Every other event waits for the deltas queued before it, and only then goes to the store itself.
            // Written ahead of them it would put event 6 in the store before event 5, and a process that died in
            // between would leave a hole in the sequence numbers instead of the shorter stream it leaves now. The
            // gate is held, so nothing queues behind this wait: the queue can only shrink. A writer that is off writes
            // nothing to the store, so there is no order left to keep, and a drain stuck in a store that never answers
            // (the writer gave up on it at the end of the run) must not hold the events that need no store.
            if (_draining && !IsDisabled)
            {
                await WaitForQueueAsync(cancellationToken).ConfigureAwait(false);
            }

            return await AppendInOrderAsync(draft, allowReserved, toStore, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>The events a model streams token by token: the only ones whose store write is made behind the stream.</summary>
    private static bool IsStreamedDelta(RunEventType type)
        => type is RunEventType.MessageDelta or RunEventType.ReasoningDelta;

    /// <summary>Numbers a streamed delta, queues its store write and hands it to the sinks; runs under the append gate only.</summary>
    private async ValueTask<RunEvent> AppendBehindAsync(RunEventDraft draft, bool allowReserved, CancellationToken cancellationToken)
    {
        // A full queue is the stream outrunning the store. Waiting for it to empty is what every chunk did before
        // the queue existed, and it is what keeps the memory of a run, and what a dying process can lose, bounded.
        if (QueueIsFull())
        {
            await WaitForQueueAsync(cancellationToken).ConfigureAwait(false);

            // The group that was in the way failed: the writer is off, and a queue nobody writes would only grow.
            if (IsDisabled)
            {
                return await AppendInOrderAsync(draft, allowReserved, toStore: true, cancellationToken).ConfigureAwait(false);
            }
        }

        var runEvent = BuildEvent(draft, allowReserved);

        Enqueue(runEvent);

        // The sinks see the event under the same gate and in the same order as before; they now see it possibly before
        // the store does, which the contract of IRunEventSink says. The store write is already on its way.
        await DispatchToSinksAsync(runEvent, cancellationToken).ConfigureAwait(false);

        return runEvent;
    }

    /// <summary>Says whether the store holds an event of this run under the number, or a later one.</summary>
    /// <remarks>
    /// Asked after the store refused an event, to tell a number another closer took from a store that failed. A store that
    /// cannot answer within <see cref="CompletionBudget"/> cannot say who holds the number, and the answer is no: the sinks
    /// are told, as they are for any store failure.
    /// </remarks>
    private async ValueTask<bool> NumberIsTakenAsync(long sequence)
    {
        using var budget = new CancellationTokenSource(CompletionBudget, _timeProvider);

        try
        {
            var last = await _store.GetLastEventSequenceAsync(RunId, budget.Token).ConfigureAwait(false);

            return last is { } written && written >= sequence;
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, budget.Token) || budget.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Numbers, stores and dispatches one event; runs under the append gate only.</summary>
    /// <remarks>
    /// <paramref name="toStore"/> is <see langword="false"/> only for the closing event of a run whose row was never
    /// sent: the sinks still get it, the store is not asked to append to a run it does not know.
    /// </remarks>
    private async ValueTask<RunEvent> AppendInOrderAsync(RunEventDraft draft, bool allowReserved, bool toStore, CancellationToken cancellationToken)
    {
        var runEvent = BuildEvent(draft, allowReserved);

        if (toStore && !await StoreAsync(runEvent, cancellationToken).ConfigureAwait(false))
        {
            return runEvent;
        }

        // Sink dispatch is INDEPENDENT of the store: a sink failure never
        // disables the store, and a store failure never skips the sinks —
        // observability targets do not share a single point of failure.
        await DispatchToSinksAsync(runEvent, cancellationToken).ConfigureAwait(false);

        return runEvent;
    }

    /// <summary>Writes one event to the store, unless the writer is off; a store failure turns the writer off.</summary>
    /// <returns>
    /// <see langword="false"/> only when another closer of the same run holds the number: the sinks heard that end, and the
    /// event must not reach them a second time. <see langword="true"/> otherwise, whatever the store did.
    /// </returns>
    private async ValueTask<bool> StoreAsync(RunEvent runEvent, CancellationToken cancellationToken)
    {
        if (IsDisabled)
        {
            return true;
        }

        try
        {
            await _store.AppendEventAsync(runEvent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            // Another closer of the same run wrote its closing event under this number: the sinks heard that end, and a
            // second one would tell them a run ended twice. Nothing failed, so the writer stays on.
            if (ClosesFromOutside && await NumberIsTakenAsync(runEvent.Sequence).ConfigureAwait(false))
            {
                return false;
            }

            Disable(ex, RunRecordingStages.Event);
        }

        return true;
    }

    /// <summary>Whether the events that are not yet in the store - queued, and in the group being written - are at either bound.</summary>
    /// <remarks>
    /// The group the drain has taken counts until it is written: it is as much lost to a process that dies as the queue is,
    /// and as much memory. Read without the lock, which only the producer under the append gate and the drain write: the
    /// producer sees its own additions, and a count the drain has just emptied that is read late only makes the producer
    /// wait for a drain that is about to end.
    /// </remarks>
    private bool QueueIsFull()
    {
        var count = Volatile.Read(ref _queuedCount) + Volatile.Read(ref _inFlightCount);

        return count > 0
            && (count >= MaxQueuedEvents
                || Volatile.Read(ref _queuedCharacters) + Volatile.Read(ref _inFlightCharacters) >= MaxQueuedCharacters);
    }

    /// <summary>Puts a numbered delta on the queue and makes sure a drain is on its way; runs under the append gate only.</summary>
    private void Enqueue(RunEvent runEvent)
    {
        var startDrain = false;

        lock (_queueLock)
        {
            (_queued ??= new List<RunEvent>(16)).Add(runEvent);
            Volatile.Write(ref _queuedCount, _queuedCount + 1);
            Volatile.Write(ref _queuedCharacters, _queuedCharacters + (runEvent.Text?.Length ?? 0) + (runEvent.Payload?.Length ?? 0));

            if (!_draining)
            {
                _draining = true;
                startDrain = true;
            }
        }

        if (startDrain)
        {
            // Not Task.Run: that would carry the caller's execution context into the drain - the span that happens to be
            // current, the ambient tenant, a transaction a store lent to the caller - and keep it for as long as the drain
            // lives. The drain belongs to the run and to no caller. This overload also queues no delegate, and the work
            // item is created once per writer, so a delta that finds the drain already running pays nothing for it.
            ThreadPool.UnsafeQueueUserWorkItem(_drainWork ??= new DrainWorkItem(this), preferLocal: false);
        }
    }

    /// <summary>A task that completes when the queue of deltas has been written; already complete when nothing is queued.</summary>
    /// <param name="cancellationToken">Stops the waiting, not the writing.</param>
    private Task WaitForQueueAsync(CancellationToken cancellationToken)
    {
        Task idle;

        lock (_queueLock)
        {
            if (!_draining)
            {
                return Task.CompletedTask;
            }

            idle = (_idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        return idle.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Writes whatever is queued before the run closes: with no cancellation, and for no longer than
    /// <see cref="CompletionBudget"/>.
    /// </summary>
    /// <remarks>
    /// The caller's token is left out on purpose. A run that is cancelled, or a caller that walks away from the stream,
    /// still owns the text the model had produced by then, and that text is the answer: the run row carries no output
    /// of its own. A store that does not answer within the budget is given up on like any store that failed: the
    /// writer is disabled and the loss is counted, and the queue that is left is dropped by the drain.
    /// </remarks>
    private async ValueTask FlushQueuedAsync()
    {
        // A writer that is off sends nothing, so the queue it leaves is dropped and there is nothing to wait for.
        if (!_draining || IsDisabled)
        {
            return;
        }

        // The budget is a source of this method's own, disposed before it returns. A timeout handed to Task.WaitAsync
        // completes the wait first and takes its timer down a moment after, so a caller that looks at the clock the instant
        // the run is over could still find that timer armed; the closing write keeps its budget the same way.
        using var budget = new CancellationTokenSource(CompletionBudget, _timeProvider);

        try
        {
            await WaitForQueueAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (budget.IsCancellationRequested)
        {
            // The budget ran out: the store did not take the queued events in time, and the writer gives up on it.
            Disable(ex, RunRecordingStages.Event);
        }
    }

    /// <summary>Takes the queue group by group to the store until nothing is left; the one drain of this writer.</summary>
    /// <remarks>
    /// <para>
    /// Never throws: it is started with nobody waiting on its result, so everything a store can do is caught here.
    /// A group that fails is lost whole and turns the writer off (<see cref="Disable"/>), like an event that failed on
    /// the way it was written before; what is queued after that is dropped without being sent.
    /// </para>
    /// <para>
    /// No token: a cancelled run still has its text to write. The drain ends when the queue is empty, so it lives only
    /// as long as there is something to write.
    /// </para>
    /// </remarks>
    private async Task DrainAsync()
    {
        try
        {
            while (TryTakeGroup() is { } group)
            {
                if (!IsDisabled)
                {
                    try
                    {
                        await _store.AppendEventsAsync(group, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (OperationCancellation.IsFailure(ex, CancellationToken.None))
                    {
                        LogLostGroup(group);
                        Disable(ex, RunRecordingStages.Event);
                    }
                }

                group.Clear();
                Volatile.Write(ref _inFlightCount, 0);
                Volatile.Write(ref _inFlightCharacters, 0);
            }
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, CancellationToken.None))
        {
            AbandonDrain();
        }
    }

    /// <summary>
    /// Ends a drain that died of something the loop is not meant to throw (a logger that throws while the lost group is
    /// being reported) so that it cannot hold the writer for ever.
    /// </summary>
    /// <remarks>
    /// A drain that ended with its flag still set would make every later event of the run wait for a queue nobody empties.
    /// The writer is turned off, which is what a refused group does too, and whoever waits for the queue is let go.
    /// </remarks>
    private void AbandonDrain()
    {
        TaskCompletionSource? idle;

        Interlocked.Exchange(ref _disabled, 1);

        lock (_queueLock)
        {
            _queued?.Clear();
            _inFlight?.Clear();
            Volatile.Write(ref _queuedCount, 0);
            Volatile.Write(ref _queuedCharacters, 0);
            Volatile.Write(ref _inFlightCount, 0);
            Volatile.Write(ref _inFlightCharacters, 0);
            _draining = false;
            idle = _idle;
            _idle = null;
        }

        idle?.TrySetResult();
    }

    /// <summary>
    /// Takes everything that is queued as one group, or - when nothing is - ends the drain and wakes whoever waits for the
    /// queue to be empty.
    /// </summary>
    /// <returns>The group; <see langword="null"/> when the drain is over.</returns>
    private List<RunEvent>? TryTakeGroup()
    {
        TaskCompletionSource? idle;

        lock (_queueLock)
        {
            if (_queued is { Count: > 0 } queued)
            {
                // Two lists trade places: the one the producers filled is the group, and the one the last group was
                // written from (empty by now) is what they fill next.
                _queued = _inFlight ?? new List<RunEvent>(queued.Capacity);
                _inFlight = queued;
                Volatile.Write(ref _inFlightCount, _queuedCount);
                Volatile.Write(ref _inFlightCharacters, _queuedCharacters);
                Volatile.Write(ref _queuedCount, 0);
                Volatile.Write(ref _queuedCharacters, 0);

                return queued;
            }

            _draining = false;
            idle = _idle;
            _idle = null;
        }

        idle?.TrySetResult();

        return null;
    }

    private void LogLostGroup(List<RunEvent> group)
        => _logger.LogWarning(
            "Run {RunId} lost {Count} streamed events (sequence {First} to {Last}) that were queued for the store; " +
            "the stream the store holds ends before them.",
            RunId,
            group.Count,
            group[0].Sequence,
            group[^1].Sequence);

    /// <summary>The thread pool entry of the drain: one instance per writer, no allocation per start.</summary>
    private sealed class DrainWorkItem(RunEventWriter writer) : IThreadPoolWorkItem
    {
        public void Execute() => _ = writer.DrainAsync();
    }

    /// <summary>Gives a draft its sequence number and timestamp; runs under the append gate only.</summary>
    private RunEvent BuildEvent(RunEventDraft draft, bool allowReserved)
        => new()
        {
            RunId = RunId,
            Sequence = Interlocked.Increment(ref _sequence) - 1,
            Type = draft.Type,
            // Whole microseconds, the finest precision every store keeps (PostgreSQL's timestamptz stops
            // there): the event handed back here and the one the store serves later must serialize alike
            // (the loop iteration frame of the native stream is this very event). A draft that carries the
            // time its event really happened keeps it: a tool call written from the ledger when the run
            // closes is stamped with the time it ran, not with the time the run was closed.
            Timestamp = AuditChainHasher.TruncateToMicroseconds(draft.Timestamp ?? _timeProvider.GetUtcNow()),
            Text = Truncate(draft.Text),
            ToolName = draft.ToolName,
            ToolCallId = draft.ToolCallId,
            CustomType = draft.CustomType,
            // 🚨 A pending human request is a DELIBERATE exception to this
            // rule. Here the payload is not an observability detail, it is
            // the function itself: the UI reads pending requests only from
            // this event, and if the payload were suppressed the user would
            // never see the question they need to answer. The same
            // rationale holds elsewhere (a script that cannot be
            // written to the audit trail does not run). The quota threshold
            // notice is the SAME exception: NoticeId is the
            // dedup key a client reads to suppress a repeated warning, not
            // an observability detail, and it exists only inside this
            // reserved-prefix event's own payload -- suppressing it would
            // leave the client an unlabeled "custom" frame it cannot act on.
            //
            // The request payload is still CUT at MaxPayloadLength like any
            // other, so its reader must not need the whole JSON: the request
            // id is read from Text, and the prompt - written last - is the only
            // field a cut can reach (WorkflowRequestDescriptor.Parse).
            //
            // An answer's run names the run it answered only here
            // (WorkflowResponseApplied), so that link is the function too. It
            // carries two ids, never the answer itself.
            //
            // The loop iteration event is the same kind of exception. Its payload is
            // counters, flags and criterion kinds (the feedback text is never in it), and
            // the frame of the native agent stream IS this event: a client draws its
            // iteration separator, and finds the iteration that holds the answer, from
            // that payload alone.
            //
            // A reserved type is exempt only when it is named in
            // KeepsPayloadWithPayloadsOff. The two content notices carry
            // provider text and workflow data, which are observability
            // details, so they follow the option.
            Payload = _options.RecordToolPayloads ||
                      draft.Type == RunEventType.WorkflowRequest ||
                      draft.Type == RunEventType.WorkflowResponseApplied ||
                      draft.Type == RunEventType.LoopIterationCompleted ||
                      (allowReserved && draft.Type == RunEventType.Custom && KeepsPayloadWithPayloadsOff(draft.CustomType))
                ? Truncate(draft.Payload)
                : null,

            // Expected tenant stamp.
            TenantId = TenantId,
        };

    /// <summary>
    /// The reserved <c>Custom</c> types whose payload is written with
    /// <c>RecordToolPayloads</c> off: the quota threshold notice (its
    /// <c>NoticeId</c> is the dedup key a client acts on), the output
    /// truncation notice (provider, cause and limit, never the answer), the
    /// output filter notice (the provider, never the answer), the
    /// tool input decline notice (server, tool and a reason code, never a field), the client call
    /// withheld notice (the call and the tool, never the arguments) and the
    /// context notice (counts of messages by source, never a message). A new
    /// reserved type is NOT exempt until it is named here. The citation event is not: its
    /// title and snippet come from a source and can carry personal data.
    /// </summary>
    private static bool KeepsPayloadWithPayloadsOff(string? customType)
        => customType is RunEventCustomTypes.QuotaThreshold
            or RunEventCustomTypes.OutputTruncated
            or RunEventCustomTypes.OutputFiltered
            or RunEventCustomTypes.ToolInputDeclined
            or RunEventCustomTypes.ClientCallWithheld
            or RunEventCustomTypes.Context;

    /// <summary>Fans the event out to every registered, not-yet-failed sink.</summary>
    private async ValueTask DispatchToSinksAsync(RunEvent runEvent, CancellationToken cancellationToken)
    {
        // No sink registered ⇒ this is the only cost paid on the hot path.
        if (_sinks.Count == 0)
        {
            return;
        }

        // Flows into every awaited sink call below; undone when this method returns.
        DispatchingWriter.Value = this;

        for (var i = 0; i < _sinks.Count; i++)
        {
            if (Volatile.Read(ref _sinkDisabled[i]) != 0)
            {
                continue;
            }

            try
            {
                await CallSinkAsync(_sinks[i], runEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
            {
                // Disabled for THIS run only — the sink instance is shared
                // across every concurrent run, and the field lives on this
                // (per-run) writer instance.
                //
                // Counted separately from the store: a sink that drops events loses
                // the same evidence. Only the caller that claims the transition
                // counts and logs, which is what keeps it to one measurement per
                // sink per run even when several events fail into it at once.
                if (Interlocked.Exchange(ref _sinkDisabled[i], 1) != 0)
                {
                    continue;
                }

                _metrics?.RecordRunRecordingFailure(TenantId, RunRecordingStages.Sink);

                _logger.LogWarning(
                    ex,
                    "Tracon run event sink {SinkType} was disabled for run {RunId} after a failure. The run continues normally.",
                    _sinks[i].GetType().Name,
                    RunId);
            }
        }
    }

    /// <summary>Hands one event to one sink and waits for it no longer than <see cref="TraconRunRecordingOptions.SinkTimeout"/>.</summary>
    /// <remarks>
    /// The sink is called while the writer holds the append gate of the run, so a sink that never returns holds every
    /// later event of the run. A sink that is late is dropped like one that throws, and its call is left to finish on its
    /// own: the sink gets the caller's token, not one of ours, because a source of ours that is disposed while the
    /// abandoned call still reads its token is the bug of every abandoned wait. What the abandoned call ends with is
    /// looked at, so that an exception nobody awaits does not surface later as an unobserved one.
    /// </remarks>
    private async ValueTask CallSinkAsync(IRunEventSink sink, RunEvent runEvent, CancellationToken cancellationToken)
    {
        var timeout = _options.SinkTimeout;
        var call = sink.OnEventAsync(runEvent, cancellationToken);

        // No allocation on the common path: a sink that is done when it returns costs nothing but the call.
        if (call.IsCompleted || timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            await call.ConfigureAwait(false);

            return;
        }

        var pending = call.AsTask();

        try
        {
            await pending.WaitAsync(timeout, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException timedOut) when (!pending.IsCompleted)
        {
            _ = pending.ContinueWith(
                static finished => _ = finished.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            throw new TimeoutException(
                $"The run event sink {sink.GetType().Name} did not take an event within {timeout}.",
                timedOut);
        }
    }

    /// <summary>
    /// Records a completed tool invocation.
    /// </summary>
    /// <param name="invocation">The invocation summary.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// Separate from the event stream: events <em>narrate</em> the
    /// invocation, this record <em>measures</em> it. Its failure is swallowed
    /// the same way as an event write.
    /// </remarks>
    internal async ValueTask RecordToolInvocationAsync(
        ToolInvocationRecord invocation,
        CancellationToken cancellationToken = default)
    {
        if (IsDisabled)
        {
            return;
        }

        try
        {
            await _store.RecordToolInvocationAsync(invocation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            Disable(ex, RunRecordingStages.ToolInvocation);
        }
    }

    /// <summary>
    /// Records one non-token item a workflow function node reported.
    /// </summary>
    /// <param name="record">The item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// Written the moment the node reports it and not cancelled with the run: the work
    /// was done and the provider billed it, so a run that is cancelled one line later
    /// keeps the item. Its failure is swallowed the same way as an event write.
    /// </remarks>
    internal async ValueTask RecordNonTokenUsageAsync(
        NonTokenUsageRecord record,
        CancellationToken cancellationToken = default)
    {
        if (IsDisabled)
        {
            return;
        }

        try
        {
            await _store.RecordNonTokenUsageAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            Disable(ex, RunRecordingStages.NonTokenUsage);
        }
    }

    /// <summary>Logs an item a function node reported that cannot be recorded.</summary>
    /// <param name="nodeName">The reporting node, or <see langword="null"/> when unknown.</param>
    /// <param name="reason">Why the item was refused.</param>
    internal void LogNonTokenUsageRefused(string? nodeName, string reason)
        => _logger.LogWarning(
            "Run {RunId} refused a non-token usage item reported by node {Node}: {Reason} The item is not recorded and not counted.",
            RunId,
            nodeName ?? "(none)",
            reason);

    /// <summary>Logs an item a function node reported after its run's total was already read.</summary>
    /// <param name="nodeName">The reporting node, or <see langword="null"/> when unknown.</param>
    internal void LogNonTokenUsageLate(string? nodeName)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Node {Node} of run {RunId} reported a non-token usage item after the run's total was written. " +
                "The item is kept in the run's detail; the run's total, its quota entry and its budget do not include it.",
                nodeName ?? "(none)",
                RunId);
        }
    }

    /// <summary>
    /// Writes the settled outcome of a call whose timeout had already been
    /// reported onto that call's existing record.
    /// </summary>
    /// <param name="completion">The settled outcome.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when a record was updated.</returns>
    /// <remarks>
    /// This runs AFTER the run has been completed, on the continuation of a
    /// call the timeout stopped waiting for. It takes no cancellation from the
    /// run: the run's own token is already cancelled by the time a late call
    /// settles, and honouring it would throw the measurement away exactly when
    /// it matters. Its failure is swallowed like every other recording write.
    /// </remarks>
    internal async ValueTask<bool> CompleteLateToolInvocationAsync(
        LateToolCompletion completion,
        CancellationToken cancellationToken = default)
    {
        if (IsDisabled)
        {
            return false;
        }

        try
        {
            return await _store
                .CompleteLateToolInvocationAsync(completion, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            Disable(ex, RunRecordingStages.ToolInvocation);

            return false;
        }
    }

    /// <summary>Terminates the run.</summary>
    /// <param name="status">The final status.</param>
    /// <param name="usage">The token usage.</param>
    /// <param name="error">The error information.</param>
    /// <param name="cost">The computed cost. <see langword="null"/> if the model is unknown.</param>
    /// <param name="nonTokenCost">
    /// The non-token cost the run reported. <see langword="null"/> if it reported none.
    /// </param>
    /// <param name="modelId">
    /// The model that actually answered, overriding <c>runs.model_id</c> when
    /// a <see cref="ModelBinding.Fallbacks"/> link stood in for the primary
    /// binding. <see langword="null"/> leaves the value
    /// <see cref="StartAsync"/> already wrote unchanged — the overwhelmingly
    /// common case.
    /// </param>
    /// <param name="modelProvider">
    /// The provider of <paramref name="modelId"/>, overriding
    /// <c>runs.model_provider</c> the same way <paramref name="modelId"/>
    /// overrides <c>runs.model_id</c>. <see langword="null"/> leaves the
    /// stored value unchanged.
    /// </param>
    /// <param name="closingEventPayload">
    /// The <c>Payload</c> written on the closing event when <paramref name="status"/> is
    /// <see cref="RunStatus.AwaitingInput"/> or <see cref="RunStatus.AwaitingApproval"/>.
    /// Ignored for every other status. See <see cref="RunEventType.RunAwaitingInput"/>.
    /// </param>
    /// <param name="beforeClosingSinkDispatch">
    /// Runs after the closing event and the closing state of the row are in the store and before the sinks hear the end:
    /// the records that belong to the end (the inbox rows of a waiting workflow) are written here, so a sink that reads
    /// them finds them. Its failure is logged and the sinks are still told. Ignored for a writer that closes from outside.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The closing event as it was numbered, cut and stamped for the store and the sinks, so a caller that hands the end to
    /// its own reader (a stream) hands over the same event; <see langword="null"/> when a writer that closes from outside
    /// found its row refused and wrote no event.
    /// </returns>
    /// <remarks>
    /// The runner's order is event, row, then sinks: a reader that reads the status before the events still finds the
    /// closing event once the row says the run ended, and a sink that reads the run back from the store finds the state it
    /// was told about. The sinks are told whatever the store did.
    /// </remarks>
    internal async ValueTask<RunEvent?> CompleteAsync(
        RunStatus status,
        RunUsage? usage = null,
        RunError? error = null,
        RunCost? cost = null,
        RunNonTokenCost? nonTokenCost = null,
        string? modelId = null,
        string? modelProvider = null,
        string? closingEventPayload = null,
        Func<ValueTask>? beforeClosingSinkDispatch = null,
        CancellationToken cancellationToken = default)
    {
        // 🚨 NOT gated on IsDisabled here (unlike every other method on this
        // type): IsDisabled tracks the STORE only, and AppendAsync below still
        // dispatches the closing event to every registered sink even when the
        // store already failed earlier in this run — a sink must never miss
        // the terminal event just because the store did.
        // The text of the reply goes first, whatever the token says: see FlushQueuedAsync.
        await FlushQueuedAsync().ConfigureAwait(false);

        var closingEvent = status switch
        {
            RunStatus.Completed => new RunEventDraft(RunEventType.RunCompleted),
            RunStatus.Failed => new RunEventDraft(RunEventType.RunFailed) { Text = error?.Message },

            // A run awaiting human input or approval is neither finished nor
            // failed; writing RunFailed would show a red error in the UI.
            // AwaitingApproval was previously missing from this pattern and
            // fell to the default branch below, which announced every
            // approval-required run as canceled.
            RunStatus.AwaitingInput or RunStatus.AwaitingApproval
                => new RunEventDraft(RunEventType.RunAwaitingInput) { Payload = closingEventPayload },

            // A stop nobody asked for names itself (the run's deadline, the job's time limit, the host stopping); a stop
            // the caller asked for carries no error and keeps the fixed sentence.
            _ => new RunEventDraft(RunEventType.RunFailed) { Text = error?.Message ?? CanceledText },
        };

        // 🚨 A run whose row was never sent has no row to close. The closing event still goes to the sinks, which must
        // not miss the terminal event, but it does not go to the store and the closing write is not made: the store
        // would answer "no such run" to both, the writer would disable itself on that answer and count a lost record
        // that never existed, and the closing write would wait a pause before it asked a second time. A row that WAS
        // sent keeps both writes, whatever happened to the call: see _rowSent.
        var rowSent = _rowSent;

        if (ClosesFromOutside)
        {
            return await CloseFromOutsideAsync(closingEvent, status, usage, error, cost, nonTokenCost, modelId, modelProvider, cancellationToken)
                .ConfigureAwait(false);
        }

        return await CloseInOrderAsync(
                closingEvent,
                rowSent,
                () => new RunCompletion
                {
                    RunId = RunId,
                    Status = status,
                    CompletedAt = _timeProvider.GetUtcNow(),
                    EventCount = EventCount,
                    Usage = usage,
                    Error = error,
                    Cost = cost,
                    NonTokenCost = nonTokenCost,
                    ModelId = modelId,
                    ModelProvider = modelProvider,

                    // Expected tenant stamp.
                    TenantId = TenantId,
                },
                beforeClosingSinkDispatch,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The text of the closing event of a run that was canceled and carries no error of its own.</summary>
    internal const string CanceledText = "The run was canceled.";

    /// <summary>
    /// Closes a run from its runner, under the append gate: the closing event goes to the store, then the closing state of
    /// the row, then <paramref name="beforeSinks"/>, and only then the sinks.
    /// </summary>
    /// <remarks>
    /// The gate is held from the number to the sinks, so an event a late writer of the same run appends after the end
    /// still reaches the sinks after it, as every other event does. The sinks are told in a <see langword="finally"/>: a
    /// store that fails or a token that is cancelled must not cost them the end.
    /// </remarks>
    private async ValueTask<RunEvent> CloseInOrderAsync(
        RunEventDraft closingEvent,
        bool rowSent,
        Func<RunCompletion> completion,
        Func<ValueTask>? beforeSinks,
        CancellationToken cancellationToken)
    {
        if (ReferenceEquals(DispatchingWriter.Value, this))
        {
            throw new InvalidOperationException(
                "An IRunEventSink cannot close the run whose event it is handling: the run's events are " +
                "written one at a time, and this close would wait for the event the sink is still handling.");
        }

        await _appendGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_draining && !IsDisabled)
            {
                await WaitForQueueAsync(cancellationToken).ConfigureAwait(false);
            }

            var runEvent = BuildEvent(closingEvent, allowReserved: false);

            try
            {
                if (rowSent)
                {
                    // A runner's writer never closes from outside, so no other closer can hold the number.
                    await StoreAsync(runEvent, cancellationToken).ConfigureAwait(false);

                    // 🚨 NOT gated on IsDisabled either, and tried twice. Every other write gives up on the first
                    // failure, so one dropped connection costs the rest of a run's events; if the closing write went
                    // with them, the record would stay Running after the run ended while the caller got its answer,
                    // and only reconciliation (off by default, and five minutes late when on) would ever close it.
                    // The closing write is the one that must not be lost to an unrelated blip, so it asks again.
                    await WriteClosingAsync(completion(), cancellationToken).ConfigureAwait(false);
                }

                if (beforeSinks is not null)
                {
                    try
                    {
                        await beforeSinks().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (OperationCancellation.IsFailure(ex, CancellationToken.None))
                    {
                        _logger.LogWarning(
                            ex,
                            "What run {RunId} records at its end could not be written; its sinks are told the end anyway.",
                            RunId);
                    }
                }
            }
            finally
            {
                // The run is over: the sinks are owed the end even when the caller that closes it is stopping.
                await DispatchToSinksAsync(runEvent, CancellationToken.None).ConfigureAwait(false);
            }

            return runEvent;
        }
        finally
        {
            _appendGate.Release();
        }
    }

    /// <summary>
    /// Closes a run from outside its runner: the row first, then the closing event, then the sinks (see
    /// <see cref="ClosesFromOutside"/>).
    /// </summary>
    /// <remarks>
    /// A row the store refused to close is left as it was and nothing is appended or announced: the failure is in
    /// <see cref="ClosingFailure"/>. Once the row is closed the event is written on <see cref="CancellationToken.None"/>: the
    /// run is over, and the sinks are still owed the end even when the caller that closed it is stopping.
    /// </remarks>
    private async ValueTask<RunEvent?> CloseFromOutsideAsync(
        RunEventDraft closingEvent,
        RunStatus status,
        RunUsage? usage,
        RunError? error,
        RunCost? cost,
        RunNonTokenCost? nonTokenCost,
        string? modelId,
        string? modelProvider,
        CancellationToken cancellationToken)
    {
        var completion = new RunCompletion
        {
            RunId = RunId,
            Status = status,
            CompletedAt = _timeProvider.GetUtcNow(),

            // The closing event is the next one, and it is counted: it is appended after the row is written.
            EventCount = EventCount + 1,
            Usage = usage,
            Error = error,
            Cost = cost,
            NonTokenCost = nonTokenCost,
            ModelId = modelId,
            ModelProvider = modelProvider,
            TenantId = TenantId,
        };

        await WriteClosingAsync(completion, cancellationToken).ConfigureAwait(false);

        if (ClosingFailure is not null)
        {
            return null;
        }

        return await AppendCoreAsync(closingEvent, allowReserved: false, toStore: true, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the closing state of the run: once, and once more after a short pause when the store refused it. Whatever
    /// the store does, the caller is held for a bounded time beyond its own first try (<see cref="CompletionBudget"/>).
    /// </summary>
    /// <remarks>
    /// A store that has already failed in this run, or has just failed the closing write, may be unreachable rather than
    /// refusing: a database that drops packets answers after its connect and command timeouts, and a run that waited for
    /// two of those at its very end would hold its caller for a minute to record a state the caller does not read. The
    /// first try of a writer that is still healthy is as unbounded as every store call of the run; everything after a
    /// failure shares one budget.
    /// </remarks>
    private async ValueTask WriteClosingAsync(RunCompletion completion, CancellationToken cancellationToken)
    {
        var bounded = IsDisabled && !ClosesFromOutside;
        var budget = bounded ? new CancellationTokenSource(CompletionBudget, _timeProvider) : null;
        CancellationTokenSource? linked = null;

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var token = cancellationToken;

                if (budget is not null)
                {
                    linked ??= CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
                    token = linked.Token;
                }

                try
                {
                    // An earlier loss in this run is usually the blip that is still going on, and so is a refused first
                    // try: give the store a moment before asking.
                    if (attempt > 1 || bounded)
                    {
                        await Task.Delay(CompletionRetryPause, _timeProvider, token).ConfigureAwait(false);
                    }

                    // Writing the same closing state twice is harmless: a first try that was committed but reported
                    // as failed (a timeout after the commit) is overwritten with the same values.
                    await _store.CompleteRunAsync(completion, token).ConfigureAwait(false);

                    if (attempt > 1 && _logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.LogInformation(
                            "Tracon run recording closed run {RunId} on its second try; the first closing write was refused.",
                            RunId);
                    }

                    return;
                }
                catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
                {
                    // A TraconException is the store's own verdict (no such run, another tenant's run): asking
                    // again gets the same answer. The budget running out is a failure like any other.
                    if (attempt == CompletionAttempts || ex is TraconException || ClosesFromOutside)
                    {
                        Volatile.Write(ref _closingFailure, ex);
                        Disable(ex, RunRecordingStages.Completion);

                        return;
                    }

                    budget ??= new CancellationTokenSource(CompletionBudget, _timeProvider);
                }
            }
        }
        finally
        {
            linked?.Dispose();
            budget?.Dispose();
        }
    }

    /// <summary>
    /// Enforces the two-way rule between <see cref="RunEventDraft.Type"/> and
    /// <see cref="RunEventDraft.CustomType"/>: required and valid when
    /// <see cref="RunEventType.Custom"/>, <see langword="null"/> otherwise.
    /// </summary>
    /// <exception cref="ArgumentException">The rule is violated.</exception>
    /// <remarks>
    /// A one-way check would let a caller write <c>CustomType</c> on a
    /// non-<see cref="RunEventType.Custom"/> event and believe it was
    /// carried — every store silently drops it, since only <see
    /// cref="RunEventType.Custom"/> gives it any meaning.
    /// </remarks>
    private static void ValidateCustomType(RunEventDraft draft, bool allowReserved)
    {
        if (draft.Type != RunEventType.Custom)
        {
            if (draft.CustomType is not null)
            {
                throw new ArgumentException(
                    "RunEventDraft.CustomType must be null unless Type is RunEventType.Custom.",
                    nameof(draft));
            }

            return;
        }

        if (!RunEventCustomTypes.IsValidType(draft.CustomType))
        {
            throw new ArgumentException(
                "RunEventDraft.CustomType is required when Type is RunEventType.Custom, and must be " +
                "1-128 characters of lowercase ASCII letters, digits, '.', '_', or '-'.",
                nameof(draft));
        }

        if (!allowReserved && RunEventCustomTypes.IsReserved(draft.CustomType))
        {
            throw new ArgumentException(
                $"RunEventDraft.CustomType cannot start with the reserved prefix " +
                $"'{RunEventCustomTypes.ReservedPrefix}'.",
                nameof(draft));
        }
    }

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

    private string? Truncate(string? value)
    {
        if (value is null || _options.MaxPayloadLength <= 0 || value.Length <= _options.MaxPayloadLength)
        {
            return value;
        }

        // Never between the halves of a surrogate pair. A lone high surrogate in a
        // stored event is not text; the store refuses it and the writer would give up on the
        // run's recording from that event on.
        return string.Concat(
            value.AsSpan(0, SurrogateSafeText.PrefixLength(value, _options.MaxPayloadLength)),
            TruncationMarker);
    }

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
    public string? Text { get; init; }

    /// <summary>Gets the tool name.</summary>
    public string? ToolName { get; init; }

    /// <summary>Gets the tool call identity.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>Gets the free-form JSON payload.</summary>
    public string? Payload { get; init; }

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
