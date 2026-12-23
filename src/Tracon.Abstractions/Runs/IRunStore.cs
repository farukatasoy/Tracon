namespace Tracon;

/// <summary>
/// Store for run records and the event stream.
/// </summary>
/// <remarks>
/// <para>
/// Events are <em>append-only</em>. An implementation must never update or delete
/// an event; it only adds them through <see cref="AppendEventAsync"/>.
/// </para>
/// <para>
/// <strong>Important:</strong> a failure in this store never interrupts the run.
/// Observability must not break functionality. The caller
/// (<c>RunEventWriter</c>) catches and logs the failure.
/// </para>
/// <para>
/// <strong>Tenant behavior</strong> is not uniform across this interface's
/// methods; each falls into one of three modes:
/// </para>
/// <list type="table">
/// <listheader><term>Mode</term><description>Methods and rule</description></listheader>
/// <item>
/// <term>Expected tenant</term>
/// <description>
/// <see cref="AppendEventAsync"/>, <see cref="CompleteRunAsync"/>,
/// <see cref="UpdateRunCostAsync"/>,
/// <see cref="CompleteLateToolInvocationAsync"/>, <see cref="RequestCancellationAsync"/>.
/// The tenant carried by the call is
/// compared against the record's own tenant; a mismatch fails the write (or,
/// for <see cref="UpdateRunCostAsync"/> and
/// <see cref="CompleteLateToolInvocationAsync"/>, silently affects no row). The
/// ambient tenant is <strong>not</strong> consulted — a workflow or job
/// queue writes on behalf of a run whose tenant may differ from whatever is
/// ambient on the calling thread. A <see langword="null"/> tenant on the
/// call performs no check.
/// </description>
/// </item>
/// <item>
/// <term>Ambient tenant</term>
/// <description>
/// <see cref="GetRunAsync"/>, <see cref="QueryRunsAsync"/>, <see cref="ListLatestByLabelAsync"/>,
/// <see cref="ReadEventsAsync"/>, <see cref="GetStatisticsAsync"/>,
/// <see cref="GetToolUsageAsync"/>, <see cref="GetExperimentResultsAsync"/>,
/// <see cref="GetTimeSeriesAsync"/>, <see cref="ListToolInvocationsAsync"/>,
/// <see cref="RecordToolInvocationAsync"/>. Filtered by the current
/// <c>ITenantContext</c> unless the query object itself carries an explicit
/// tenant override.
/// </description>
/// </item>
/// <item>
/// <term>Tenant-independent</term>
/// <description>
/// <see cref="TouchHeartbeatAsync"/>, <see cref="ClaimOrphanedRunsAsync"/>.
/// Maintenance work that scans every tenant's rows; see each method's own
/// remarks.
/// </description>
/// </item>
/// </list>
/// <para>
/// <strong>Thread safety.</strong> An implementation is registered as a
/// <em>singleton</em> and must be safe under concurrent calls from
/// unrelated runs. It must not capture or depend on a scoped service — the
/// same instance answers every run's calls for the lifetime of the process.
/// </para>
/// <para>
/// <strong>Null / not-found semantics</strong> differ by method and are
/// documented individually; as a summary:
/// </para>
/// <list type="table">
/// <listheader><term>Method</term><description>An id that does not exist</description></listheader>
/// <item><term><see cref="GetRunAsync"/></term><description><see langword="null"/></description></item>
/// <item><term><see cref="ReadEventsAsync"/></term><description>An empty sequence — never throws; a run of another tenant reads the same</description></item>
/// <item><term><see cref="AppendEventAsync"/></term><description>Throws <see cref="TraconException"/></description></item>
/// <item><term><see cref="CompleteRunAsync"/></term><description>Throws <see cref="TraconException"/></description></item>
/// </list>
/// <para>
/// <strong>Closed rows.</strong> A row that reads <see cref="RunStatus.Completed"/>, <see cref="RunStatus.Failed"/> or
/// <see cref="RunStatus.Canceled"/> is closed, and a close that comes second does not write over it:
/// <see cref="CompleteRunAsync"/> leaves it as it is and returns <see langword="false"/>. Several parties may close the same
/// run (the runner, a cancel, an expiry, the orphan sweep) and each reads the row before it closes it; the check and the write
/// are one step in the store, so exactly one of them closes it and the others are told. A
/// <see cref="RunStatus.Canceled"/> row is not opened again either: <see cref="StartRunAsync"/> leaves it as it is and
/// returns it, so a cancelled run stays cancelled whoever starts it afterwards. A row closed <see cref="RunStatus.Completed"/>
/// or <see cref="RunStatus.Failed"/> is opened again by a start, because a job that has attempts left runs the same run again
/// under its id.
/// </para>
/// <para>
/// One kind of <see cref="RunStatus.Canceled"/> row is not closed for good: a row whose <see cref="RunRecord.Error"/> has the
/// type <see cref="TraconErrorTypes.Interrupted"/> and whose <see cref="RunRecord.CancelRequestedAt"/> is
/// <see langword="null"/>. Its run was stopped by the worker that ran it (the host stopped, or the worker lost the job's
/// lease), nobody asked for the stop, and the job continues the run: a start opens the row again and a close writes over it.
/// A cancellation request (<see cref="RequestCancellationAsync"/>) on such a row makes it closed for good.
/// </para>
/// </remarks>
public interface IRunStore
{
    /// <summary>Opens a new run record, or updates it if one already exists.</summary>
    /// <param name="info">The start information.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The effective record as it now stands, persisted. <see cref="RunRecord.UserId"/>,
    /// <see cref="RunRecord.Labels"/>, <see cref="RunRecord.ContinuedFromRunId"/> and
    /// <see cref="RunRecord.Culture"/> reflect this call's own COALESCE
    /// against the previous row (see <strong>Idempotency</strong> below), not
    /// necessarily the values this call was given.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <strong>Idempotency.</strong> This method is an UPSERT: calling it a
    /// second time with a <see cref="RunStartInfo.RunId"/> that already
    /// exists does not open a second row, it updates the existing one. This
    /// exists because a queued run is written twice — a placeholder row is
    /// written first (typically <see cref="RunStatus.Queued"/>), then
    /// rewritten once a worker actually starts it (typically
    /// <see cref="RunStatus.Running"/>); a workflow run that waits in its process
    /// for a concurrency slot is written the same way. The second call leaves the
    /// run's heartbeat (<see cref="TouchHeartbeatAsync"/>) as it was.
    /// </para>
    /// <para>
    /// <strong>The first heartbeat.</strong> A store that shares its database between nodes (PostgreSQL, SQL Server)
    /// marks a run that is <see cref="RunStatus.Running"/> as alive in the statement that writes it, with the
    /// database server's clock, so that <see cref="ClaimOrphanedRunsAsync"/> never has to judge a new run by
    /// <see cref="RunStartInfo.StartedAt"/>, which is the clock of the node that started it: a node whose clock is behind the
    /// database's by more than the orphan threshold would otherwise have its new run closed by the first scan, before its
    /// heartbeat writer had beaten once. A <see cref="RunStatus.Queued"/> run is not marked (the job queue owns it); it is
    /// marked by the write that makes it <see cref="RunStatus.Running"/>, unless it already has a mark, which is kept.
    /// </para>
    /// <para>
    /// Every field is overwritten by the second call <strong>except</strong>
    /// <see cref="RunStartInfo.UserId"/>, <see cref="RunStartInfo.Labels"/>,
    /// <see cref="RunStartInfo.ContinuedFromRunId"/> and <see cref="RunStartInfo.Culture"/>,
    /// which are COALESCED: a <see langword="null"/> value on the second call
    /// leaves the previous value in place, a non-null value replaces it. The
    /// reason is attribution: the first write (typically inside the HTTP
    /// request, where the caller's identity is known) may know the user; the
    /// second write (typically a background worker, which has no request to
    /// read identity from) usually does not, and must not erase what the
    /// first write recorded. The link of a continuation follows the same rule:
    /// the party that opens the continuation writes it, and the engine that
    /// runs it does not know it. The culture follows it too: a queued row holds
    /// the culture the run was requested with, and a run Tracon starts from this
    /// one reads it back from the row, as does <see cref="ClaimOrphanedRunsAsync"/>
    /// for a continuation it queues.
    /// </para>
    /// <para>
    /// A row never changes hands: when <see cref="RunStartInfo.RunId"/> names a run that another tenant holds, the call writes
    /// nothing, leaves that run as it is and throws a <see cref="TraconException"/> whose text does not name the other tenant.
    /// The upsert is for the tenant's own row.
    /// </para>
    /// <para>
    /// A conforming implementation returns the run as it holds it after the
    /// write: the COALESCE rule applied, and the text and the times as the
    /// store keeps them. A caller that reads the return value instead of
    /// re-querying the record must see what a <see cref="GetRunAsync"/> call
    /// would report.
    /// </para>
    /// <para>
    /// <strong>A Canceled row is not reopened.</strong> When the tenant's row reads <see cref="RunStatus.Canceled"/>, the
    /// call writes nothing and returns the row as it is, so its <see cref="RunRecord.Status"/> reads
    /// <see cref="RunStatus.Canceled"/>: a caller that asked for another status learns that its start did not happen. The
    /// check and the write are one step, so a cancel that lands just before the start is never written over. The exception
    /// is a row whose <see cref="RunRecord.Error"/> has the type <see cref="TraconErrorTypes.Interrupted"/> and that carries
    /// no <see cref="RunRecord.CancelRequestedAt"/>: its job's worker stopped or lost the lease, and the job continues the run
    /// under the same id, so the row is opened again. A row that reads <see cref="RunStatus.Completed"/> or
    /// <see cref="RunStatus.Failed"/> is opened again as before.
    /// </para>
    /// </remarks>
    ValueTask<RunRecord> StartRunAsync(RunStartInfo info, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the start of a run that was opened <see cref="RunStatus.Queued"/>, unless the row has left the queue in the
    /// meantime.
    /// </summary>
    /// <param name="info">The start information the run was opened with, with <see cref="RunStartInfo.Status"/> changed.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the row was written: it read <see cref="RunStatus.Queued"/>, or there was no row.
    /// <see langword="false"/> when the row exists and reads anything else, and is left as it is.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A run that waits in its process for a concurrency slot has a <see cref="RunStatus.Queued"/> row. The row can be closed
    /// while it waits: the job that carries the run is cancelled on another instance, which writes
    /// <see cref="RunStatus.Canceled"/> because it does not hold the run. <see cref="StartRunAsync"/> would write the status
    /// back over that closure and leave a row that reads <see cref="RunStatus.Running"/> with a completion time. This
    /// method writes the same row as <see cref="StartRunAsync"/> (the same COALESCE rules, the same first heartbeat), but
    /// only while the row still reads <see cref="RunStatus.Queued"/>.
    /// </para>
    /// <para>
    /// <strong>The default implementation reads the row and then calls <see cref="StartRunAsync"/>.</strong> A closure that
    /// lands between the two is overwritten as before, so the guarantee is only as strong as the window between two calls.
    /// A store that can make the check and the write one statement should override it and close the window; the SQL stores
    /// and the in-memory store do.
    /// </para>
    /// </remarks>
    async ValueTask<bool> PromoteQueuedRunAsync(RunStartInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);

        var current = await GetRunAsync(info.RunId, cancellationToken).ConfigureAwait(false);

        if (current is { Status: not RunStatus.Queued })
        {
            return false;
        }

        await StartRunAsync(info, cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>Appends an event to the run stream.</summary>
    /// <param name="runEvent">The event to append. The caller assigns its sequence number.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the event is written.</returns>
    /// <remarks>
    /// <para>
    /// <strong>Tenant behavior — EXPECTED tenant.</strong> When
    /// <see cref="RunEvent.TenantId"/> is set, the write is filtered by it:
    /// the event is written only if the run's own tenant matches. The
    /// <em>ambient</em> tenant (<c>ITenantContext</c>) is deliberately
    /// <strong>not</strong> consulted for this method — a workflow or a
    /// background job queue legitimately writes on behalf of a run whose
    /// tenant differs from whichever tenant happens to be ambient on the
    /// calling thread. A <see langword="null"/> <see cref="RunEvent.TenantId"/>
    /// performs no tenant check at all.
    /// </para>
    /// <para>
    /// <strong>Null / not-found semantics.</strong> Unlike
    /// <see cref="ReadEventsAsync"/> (which returns an empty sequence for an
    /// unknown run), this method throws <see cref="TraconException"/>
    /// when <see cref="RunEvent.RunId"/> does not identify an existing run,
    /// or when it exists but does not belong to the expected tenant.
    /// </para>
    /// <para>
    /// <strong>Event order.</strong> <see cref="RunEvent.Sequence"/> is
    /// assigned by the <em>caller</em>, not by this method — the store only
    /// writes it. The event stream is append-only: an implementation must
    /// never update or delete a written event. A second call carrying a
    /// <see cref="RunEvent.Sequence"/> value already used by this run is a
    /// caller error, not a legitimate retry, and must be rejected with
    /// <see cref="TraconException"/> rather than silently accepted or
    /// silently ignored — an implementation must not let a duplicate
    /// sequence number pass through as a raw driver exception either.
    /// </para>
    /// </remarks>
    ValueTask AppendEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default);

    /// <summary>Appends several events of one run to the stream, in one call.</summary>
    /// <param name="events">
    /// The events to append, in ascending <see cref="RunEvent.Sequence"/> order. They all belong to the same run and
    /// carry the same <see cref="RunEvent.TenantId"/>. The list is only read during the call: an implementation must
    /// not keep it, because the caller reuses it afterwards.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the events are written.</returns>
    /// <remarks>
    /// <para>
    /// Tracon writes a streamed reply this way: the text chunks of a run are queued while the previous group is on its
    /// way to the store and go out together, so a store that has a network between it and Tracon pays one round trip
    /// for a group and not one for each chunk. The rules of <see cref="AppendEventAsync"/> hold for every event of the
    /// group: the expected tenant, the sequence number the caller assigned, <see cref="TraconException"/> for an
    /// unknown run, a run of another tenant or a sequence number that is already written.
    /// </para>
    /// <para>
    /// <strong>The default implementation calls <see cref="AppendEventAsync"/> for each event, in order, and stops at
    /// the first failure.</strong> It is not atomic: when it fails, the events before the failing one are written. A
    /// store that can write the group in one statement should override it and write the group whole or not at all;
    /// Tracon treats a failed group as lost either way. An empty list writes nothing and is not an error.
    /// </para>
    /// <para>
    /// A group whose events name another run or another tenant (letter case aside, as <see cref="AmbientTenantScope"/>
    /// folds it) is refused with <see cref="ArgumentException"/> before any event is written.
    /// </para>
    /// </remarks>
    async ValueTask AppendEventsAsync(IReadOnlyList<RunEvent> events, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);

        if (events.Count > 1)
        {
            var runId = events[0].RunId;
            var tenantId = AmbientTenantScope.NormalizeOrNull(events[0].TenantId);

            for (var i = 1; i < events.Count; i++)
            {
                if (events[i].RunId != runId
                    || !string.Equals(AmbientTenantScope.NormalizeOrNull(events[i].TenantId), tenantId, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        "The events of one group must all belong to the same run and carry the same tenant.", nameof(events));
                }
            }
        }

        for (var i = 0; i < events.Count; i++)
        {
            await AppendEventAsync(events[i], cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gets the highest <see cref="RunEvent.Sequence"/> written for a run.
    /// </summary>
    /// <param name="runId">The run id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The highest sequence number written, or <see langword="null"/> when the
    /// run has no events yet or does not exist.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A run that is retried keeps its identity: the <c>runs</c> row is
    /// upserted, not reopened. The event stream has no such upsert — it is
    /// append-only and its sequence numbers are unique per run — so a second
    /// attempt that restarted its numbering at zero collided with the first
    /// attempt's events, and the writer that saw the collision disabled itself
    /// for the rest of the run. The work then finished while the record stayed
    /// in <see cref="RunStatus.Running"/> forever: the job endpoint reported
    /// Completed and the run endpoint contradicted it.
    /// </para>
    /// <para>
    /// <see cref="RunRecord.EventCount"/> cannot answer this question: it is
    /// written at completion, and a run being taken over has not completed.
    /// </para>
    /// </remarks>
    ValueTask<long?> GetLastEventSequenceAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Closes the run and updates its summary, unless the run is closed already.</summary>
    /// <param name="completion">The completion information.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when this call closed the row. <see langword="false"/> when the row was already closed
    /// (<see cref="RunStatus.Completed"/>, <see cref="RunStatus.Failed"/> or <see cref="RunStatus.Canceled"/>) and was left
    /// as it is.
    /// </returns>
    /// <exception cref="TraconException">There is no run with the id, or the run belongs to another tenant than the expected one.</exception>
    /// <remarks>
    /// <para>
    /// The check and the write are one step: of two parties that close the same run at the same time, exactly one is told
    /// <see langword="true"/>, and the row holds what that one wrote. A caller that announces the end of the run (writes its
    /// closing event, tells the sinks) does so only on <see langword="true"/>, so the end is announced once.
    /// </para>
    /// <para>
    /// A <see cref="RunStatus.Canceled"/> row whose job continues it (see <strong>Closed rows</strong> on the interface) is
    /// not closed for good, and a close writes over it. The non-terminal statuses <see cref="RunStatus.AwaitingInput"/> and
    /// <see cref="RunStatus.AwaitingApproval"/> are written and written over like a running row.
    /// </para>
    /// </remarks>
    ValueTask<bool> CompleteRunAsync(RunCompletion completion, CancellationToken cancellationToken = default);

    /// <summary>Gets a run record.</summary>
    /// <param name="runId">The run id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The record, or <see langword="null"/> when it does not exist.</returns>
    ValueTask<RunRecord?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Lists runs that match a filter, newest first.</summary>
    /// <param name="query">The filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The matching records.</returns>
    ValueTask<IReadOnlyList<RunRecord>> QueryRunsAsync(RunQuery query, CancellationToken cancellationToken = default);

    /// <summary>Returns the newest run of every value of one label key.</summary>
    /// <param name="query">The label key, the narrowing filters and the status the newest run must have.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// One run for each value of <see cref="LatestRunQuery.LabelKey"/> that has a run left after the filters, newest first.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The store narrows the runs by the filters, keeps the run with the newest <see cref="RunRecord.StartedAt"/> for each
    /// value of the key (the larger <see cref="RunRecord.Id"/> wins a tie, compared as text), and only then applies
    /// <see cref="LatestRunQuery.LatestStatuses"/> to the run it kept. See <see cref="LatestRunQuery"/> for the order and
    /// the reason for it. The tenant behavior is the one of <see cref="QueryRunsAsync"/>: the ambient tenant unless the
    /// query names one.
    /// </para>
    /// <para>
    /// <strong>This member has no default implementation, on purpose.</strong> The only correct default pages the whole
    /// history through <see cref="QueryRunsAsync"/> and groups it in memory, which is the cost this member exists to
    /// remove and fails silently as the history grows. A store implements it where the data lives: a SQL window function,
    /// a keyed index, an in-memory scan. A store written before this member existed fails to compile, which is the
    /// point.
    /// </para>
    /// </remarks>
    /// <example>
    /// The latest run of every content item whose latest run did not finish well:
    /// <code>
    /// public sealed class ContentRunReport(IRunStore store)
    /// {
    ///     public ValueTask&lt;IReadOnlyList&lt;RunRecord&gt;&gt; ListUnfinishedAsync(CancellationToken cancellationToken)
    ///         =&gt; store.ListLatestByLabelAsync(
    ///             new LatestRunQuery
    ///             {
    ///                 LabelKey = "contentId",
    ///                 LatestStatuses = [RunStatus.Failed, RunStatus.Canceled],
    ///             },
    ///             cancellationToken);
    /// }
    /// </code>
    /// </example>
    ValueTask<IReadOnlyList<RunRecord>> ListLatestByLabelAsync(LatestRunQuery query, CancellationToken cancellationToken = default);

    /// <summary>Summarizes runs.</summary>
    /// <param name="query">The filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Counts, token totals and the per-agent breakdown.</returns>
    /// <remarks>
    /// The summary is computed <strong>inside the store</strong>. Fetching records
    /// and aggregating them in memory would cover only a paged subset and give the
    /// wrong answer.
    /// </remarks>
    ValueTask<RunStatistics> GetStatisticsAsync(
        RunStatisticsQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the events of a run in sequence order. Live streaming and historical
    /// replay take the same path.
    /// </summary>
    /// <param name="runId">The run id.</param>
    /// <param name="fromSequence">Reading starts at this sequence number, inclusive.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The ordered event stream.</returns>
    /// <remarks>
    /// Reads in the ambient tenant, like <see cref="GetRunAsync"/>: a run of another tenant reads as an empty sequence,
    /// the same answer as a run that does not exist. Code that reads outside a request (a test, a job of its own) and
    /// whose run is not in the default tenant opens the run's tenant first:
    /// <c>using (AmbientTenantScope.Begin(record.TenantId)) { … }</c>.
    /// </remarks>
    IAsyncEnumerable<RunEvent> ReadEventsAsync(
        Guid runId,
        long fromSequence = 0,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the events of several runs in one call.</summary>
    /// <param name="query">The runs and the event types to read.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The events, grouped by run in the order <see cref="RunEventsQuery.RunIds"/> names the runs, and each run's events in
    /// <see cref="RunEvent.Sequence"/> order. A run that has no matching event has no entry.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Reads in the ambient tenant, like <see cref="ReadEventsAsync"/>: a run of another tenant, and a run that does not
    /// exist, add nothing to the answer and are not an error. An empty <see cref="RunEventsQuery.RunIds"/> reads nothing.
    /// </para>
    /// <para>
    /// A list screen that shows data the host wrote into each run's events reads a whole page this way, in one round trip
    /// on the SQL stores, instead of calling <see cref="ReadEventsAsync"/> once for each run.
    /// </para>
    /// <para>
    /// <strong>The default implementation calls <see cref="ReadEventsAsync"/> for each run, in order, and filters in
    /// memory.</strong> It gives the same answer as one read, with one call per run. A store that can read the runs in one
    /// statement should override it; the SQL stores do. The in-memory store keeps the default, which costs it nothing.
    /// </para>
    /// </remarks>
    async ValueTask<IReadOnlyList<RunEvent>> ReadEventsOfRunsAsync(
        RunEventsQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var events = new List<RunEvent>();

        foreach (var runId in query.RunIds)
        {
            await foreach (var runEvent in ReadEventsAsync(runId, 0, cancellationToken).ConfigureAwait(false))
            {
                if (query.Matches(runEvent))
                {
                    events.Add(runEvent);
                }
            }
        }

        return events;
    }

    /// <summary>Records a settled tool call.</summary>
    /// <param name="invocation">The call summary.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the record is written.</returns>
    /// <remarks>
    /// Kept apart from the event stream because durations and per-tool totals must
    /// be queryable without scanning the whole event stream.
    /// </remarks>
    ValueTask RecordToolInvocationAsync(
        ToolInvocationRecord invocation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the settled outcome of a call whose timeout had already been
    /// reported onto that call's EXISTING record.
    /// </summary>
    /// <param name="completion">The settled outcome.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when a record was updated;
    /// <see langword="false"/> when no record matches the run, the call
    /// identifier and the tenant — the run may have been deleted by retention
    /// before the call settled.
    /// </returns>
    /// <remarks>
    /// <para>
    /// This is the ONLY update on a tool record, and it fills in fields the
    /// timeout left empty: the result, the reported usage and the real
    /// duration. It never rewrites what the model was told —
    /// <see cref="ToolInvocationRecord.TimedOut"/> and
    /// <see cref="ToolInvocationRecord.Error"/> stay as they were written.
    /// </para>
    /// <para>
    /// A second row is deliberately NOT written: every per-tool total
    /// (<see cref="GetToolUsageAsync"/>) counts rows, so an extra row would
    /// report one call as two and halve the tool's error rate.
    /// </para>
    /// </remarks>
    ValueTask<bool> CompleteLateToolInvocationAsync(
        LateToolCompletion completion,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the tool calls of a run in chronological order.</summary>
    /// <param name="runId">The run id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The call records.</returns>
    ValueTask<IReadOnlyList<ToolInvocationRecord>> ListToolInvocationsAsync(
        Guid runId,
        CancellationToken cancellationToken = default);

    /// <summary>Records one non-token item reported inside a run: a workflow function node's, or a media service call's.</summary>
    /// <param name="record">The reported item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the item is written.</returns>
    /// <remarks>
    /// <para>
    /// Written the moment the node reports it, not at the end of the run, so a run that
    /// fails or is cancelled keeps what it had already spent. The tenant guard is the
    /// one of <see cref="RecordToolInvocationAsync"/>: when
    /// <see cref="NonTokenUsageRecord.TenantId"/> is set, the item is written only if the
    /// run's own tenant matches.
    /// </para>
    /// <para>
    /// The item does not change <see cref="RunRecord.NonTokenCost"/>; that snapshot comes
    /// with <see cref="CompleteRunAsync"/>.
    /// </para>
    /// </remarks>
    ValueTask RecordNonTokenUsageAsync(
        NonTokenUsageRecord record,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the non-token items reported inside a run (function nodes and media service calls), in the order reported.</summary>
    /// <param name="runId">The run id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The items; empty when the run reported none, or when it does not exist or belongs to
    /// another tenant.
    /// </returns>
    /// <remarks>
    /// The items of the run itself only, not of the runs below it. Tool measurements stay on
    /// <see cref="ListToolInvocationsAsync"/>.
    /// </remarks>
    ValueTask<IReadOnlyList<NonTokenUsageRecord>> ListNonTokenUsageAsync(
        Guid runId,
        CancellationToken cancellationToken = default);

    /// <summary>Summarizes usage per tool.</summary>
    /// <param name="query">The filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Call counts, failure rates and average durations.</returns>
    /// <remarks>
    /// Same reason as <see cref="GetStatisticsAsync"/>: the summary is computed
    /// <strong>inside the store</strong>.
    /// </remarks>
    ValueTask<IReadOnlyList<ToolUsage>> GetToolUsageAsync(
        ToolUsageQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Summarizes an experiment per variant: count, failure rate, tokens, duration.
    /// </summary>
    /// <param name="query">The filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Per-variant results. A variant that took no traffic is absent.</returns>
    /// <remarks>
    /// The experiment breakdown is available only through this query;
    /// <c>experiment_id</c> is not emitted as a metric tag, for cardinality reasons.
    /// </remarks>
    ValueTask<IReadOnlyList<ExperimentVariantResult>> GetExperimentResultsAsync(
        ExperimentResultsQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Produces the per-bucket time series of runs, failures, tokens and cost.
    /// </summary>
    /// <param name="query">The filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The ordered bucket list. Empty buckets are returned too, with zero counts.</returns>
    /// <exception cref="TraconException">
    /// The requested range exceeds <see cref="RunTimeSeriesBucketing.MaxBuckets"/>.
    /// </exception>
    ValueTask<IReadOnlyList<TimeSeriesPoint>> GetTimeSeriesAsync(
        RunTimeSeriesQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates the cost of a run. Used only by the maintenance endpoint (<c>POST
    /// /api/stats/recalculate-costs</c>); on the normal path the cost is written once
    /// by <see cref="CompleteRunAsync"/>.
    /// </summary>
    /// <param name="runId">
    /// The run id.
    /// </param>
    /// <param name="cost">
    /// The new cost. May be <see langword="null"/>.
    /// </param>
    /// <param name="tenantId">
    /// The EXPECTED tenant of the run. Defence in depth: the call has no default, so a
    /// caller states the tenant on purpose. <see langword="null"/> makes no tenant
    /// check, and only a maintenance path that already filtered by tenant passes it.
    /// </param>
    /// <param name="cancellationToken">
    /// The cancellation token.
    /// </param>
    /// <returns>
    /// A task that completes when the record is updated.
    /// </returns>
    ValueTask UpdateRunCostAsync(
        Guid runId,
        RunCost? cost,
        string? tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates the "still here" mark of in-flight runs in one batch, and reads back the
    /// cancellation requests that wait on them.
    /// </summary>
    /// <param name="runIds">The ids of the runs to mark.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The runs among <paramref name="runIds"/> that are still <c>Running</c> or
    /// <c>Queued</c> and carry a cancellation request (<see cref="RequestCancellationAsync"/>).
    /// The list is empty when none does. The caller cancels each one it owns.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Only <c>Running</c> and <c>Queued</c> rows are affected (a workflow run that
    /// waits in its process for a concurrency slot is <c>Queued</c> and still owned
    /// by that process); an id that does not exist or is in another status is
    /// skipped silently — this is a maintenance signal and must not interrupt a run.
    /// </para>
    /// <para>
    /// <strong>The mark is the store's own clock.</strong> The caller does not hand a time in: a store that shares its
    /// database between nodes (PostgreSQL, SQL Server) marks the row with the database server's clock, so that the node
    /// that closes orphaned runs compares the mark with a clock that is the same for every node; a store that runs in
    /// one process (in memory, SQLite, or a custom one) marks it with the <see cref="TimeProvider"/> it was given, the
    /// one <see cref="ClaimOrphanedRunsAsync"/> ages the mark on.
    /// </para>
    /// <para>
    /// The cancellation read is part of the same write. A store reads the request in
    /// the statement that marks the row, so a cancel costs no extra query. The same
    /// request comes back on every call until the run ends; the caller cancels
    /// idempotently.
    /// </para>
    /// <para>
    /// <c>[TenantAgnostic]</c>: the ids come from the calling process's OWN
    /// <c>IRunCancellationRegistry</c> and are therefore already limited to the runs
    /// that process actually executes. A tenant filter would also need one query per
    /// tenant, which defeats the point of a heartbeat: a cheap signal that stays off
    /// the hot path. Each returned request carries the run's own tenant, which the
    /// caller hands to <see cref="IRunCancellationRegistry.TryCancel"/>.
    /// </para>
    /// </remarks>
    ValueTask<IReadOnlyList<RunCancellationRequest>> TouchHeartbeatAsync(
        IReadOnlyCollection<Guid> runIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records on a run's row that its cancellation was requested: for a run another instance may own, and for every run
    /// <see cref="IRunCancellationService"/> cancels, before the cancel reaches it.
    /// </summary>
    /// <param name="runId">The id of the run to cancel.</param>
    /// <param name="tenantId">
    /// The EXPECTED tenant of the run. The write affects the row only when its tenant
    /// matches; a mismatch affects no row and is not an error.
    /// </param>
    /// <param name="at">The request time (UTC).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the run is <c>Running</c>, <c>Queued</c>, <c>AwaitingInput</c> or
    /// <c>AwaitingApproval</c>, or is a <c>Canceled</c> row its job continues (see <strong>Closed rows</strong> on the
    /// interface), and belongs to <paramref name="tenantId"/>, so a request is now on the row.
    /// <see langword="false"/> when the run does not exist, belongs to another tenant, or
    /// has already ended.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The call is idempotent. A second call keeps the FIRST request time
    /// (<see cref="RunRecord.CancelRequestedAt"/>) and still returns
    /// <see langword="true"/> while the run is active.
    /// </para>
    /// <para>
    /// The method only records the request. The instance that owns the run reads it back
    /// in <see cref="TouchHeartbeatAsync"/> and cancels the run itself, so the run ends
    /// within one heartbeat interval. A request on a row that ends first stays on the row
    /// as it was.
    /// </para>
    /// <para>
    /// A run that waits for a person (<c>AwaitingInput</c>, <c>AwaitingApproval</c>) has no
    /// owner that beats, and the heartbeat does not return it: the cancellation closes it
    /// itself, and the request on its row is what tells a reader of the closed run that
    /// somebody asked. Closing the row (<see cref="CompleteRunAsync"/>) keeps the request.
    /// </para>
    /// <para>
    /// A <c>Canceled</c> row its job continues takes the request too, and the request closes it for good: the job's next
    /// attempt does not open it again (<see cref="StartRunAsync"/>), so a cancel that lands while the job waits for that
    /// attempt is not lost.
    /// </para>
    /// <para>
    /// <strong>Tenant behavior — EXPECTED tenant.</strong> The ambient tenant
    /// (<c>ITenantContext</c>) is not consulted. The cancel endpoint passes the tenant of
    /// the run it already read.
    /// </para>
    /// </remarks>
    ValueTask<bool> RequestCancellationAsync(
        Guid runId,
        string tenantId,
        DateTimeOffset at,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes <c>Running</c> rows, and <c>Queued</c> rows that sent a heartbeat, that have
    /// not sent one for a long time as <c>Failed</c> and records the reason.
    /// </summary>
    /// <param name="staleAfter">
    /// <c>Running</c> rows whose last heartbeat is older than this — or that never
    /// sent one — count as orphaned, and so do <c>Queued</c> rows whose last heartbeat
    /// is older than this. The age is measured on the store's clock: the database
    /// server's on PostgreSQL and SQL Server, the same clock the heartbeat was
    /// marked with, so a node whose own clock is ahead cannot close a run that is
    /// beating. In memory and on SQLite there is no clock shared between nodes: the
    /// mark and the age are both read from the application's <see cref="TimeProvider"/>
    /// (the one the heartbeat writer marks with), so a host that registers its own
    /// clock ages a run on it. A <c>Running</c> row that has no mark at all is judged
    /// by the time it started, which its own node wrote: on PostgreSQL and SQL Server only a row an
    /// older version wrote is in that state (see <see cref="StartRunAsync"/>), and that fallback stays so that such a row
    /// does not remain <c>Running</c> for ever; in memory and on SQLite it is the state of a run that has not beaten yet,
    /// and the start time is read from the same clock as the age. The threshold is from one millisecond to
    /// <c>2147483647000</c> milliseconds (a little over 68 years): zero or less would call a run that is beating orphaned,
    /// so the store refuses it, as it refuses one the clock cannot subtract.
    /// </param>
    /// <param name="max">The maximum number of rows to close in this round.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The records of the closed runs.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="staleAfter"/> is outside that range. The check comes before anything else, before the cancellation
    /// token as well, and no run is closed.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Closing also writes a <see cref="RunEventType.RunFailed"/> event to the
    /// stream — the process that was writing the run is gone, so this method emits
    /// the event itself. The sequence number is one past the current maximum.
    /// </para>
    /// <para>
    /// A <c>Queued</c> row is owned by the job queue and this method DOES NOT TOUCH
    /// it — unless it has a heartbeat. A process writes a heartbeat for the runs it
    /// executes, and for a workflow run that waits in it for a concurrency slot
    /// (<c>Queued</c> until the slot is taken), so a <c>Queued</c> row with a stale
    /// heartbeat is a run whose process is gone. A <c>Queued</c> row that never sent
    /// one is a run still in the queue, however old.
    /// </para>
    /// <para>
    /// <c>[TenantAgnostic]</c>: this is maintenance work and scans the orphaned
    /// rows of every tenant. Filtering by the ambient tenant would leave the rows of
    /// other tenants <c>Running</c> forever.
    /// </para>
    /// </remarks>
    ValueTask<IReadOnlyList<RunRecord>> ClaimOrphanedRunsAsync(
        TimeSpan staleAfter,
        int max,
        CancellationToken cancellationToken = default);
}
