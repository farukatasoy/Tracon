using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Background service that periodically closes <c>Running</c> runs that have
/// not sent a heartbeat for a long time, marking them <c>Failed</c>.
/// </summary>
/// <remarks>
/// <para>
/// If a process crashes in the middle of <c>agent.RunAsync</c> (on the default
/// <c>MaxAttempts = 1</c> path), the row stays <c>Running</c> forever and
/// silently dilutes the denominator of <c>RunStatistics.ErrorRate</c> (
/// <c>settled = CompletedRuns + FailedRuns + CanceledRuns</c>). This service
/// finds that row, closes it, and records the reason.
/// </para>
/// <para>
/// While <see cref="RunReconciliationOptions.Enabled"/> is <see langword="false"/>
/// (the default), no SQL query is issued at all. Even when enabled, it
/// runs only ONE scan across the cluster -- <see cref="SingletonGuard"/> is
/// the SAME pattern <c>McpDiscoveryService</c> uses.
/// </para>
/// <para>
/// Right after a scan closes orphaned <c>Running</c> rows, this is also
/// where automatic continuation (<see cref="TraconRunContinuationOptions"/>)
/// is triggered — see <see cref="TryContinueAsync"/>. While that option is
/// off (the default), a claimed row is closed exactly as it is today;
/// nothing further happens.
/// </para>
/// </remarks>
internal sealed class RunReconciliationService(
    RunClosure closure,
    ISingletonLeaseStore leaseStore,
    IJobStore jobStore,
    IToolRegistry toolRegistry,
    IOptionsMonitor<RunReconciliationOptions> optionsMonitor,
    IOptionsMonitor<SingletonExecutionOptions> singletonOptionsMonitor,
    IOptionsMonitor<TraconRunContinuationOptions> continuationOptionsMonitor,
    SchemaReadyGate schemaReadyGate,
    TimeProvider? timeProvider = null,
    ILogger<RunReconciliationService>? logger = null,
    HostedToolRegistry? hostedTools = null,
    IAgentDefinitionStore? definitions = null,
    IRunInputStore? inputs = null,
    ParameterizedAgentFactory? parameterFactory = null,
    InterruptedRunQuotaWriter? quotaShare = null) : BackgroundService, ISwitchedLoop
{
    /// <summary>
    /// How long the work that follows the claim of one run may take: its announcement, its quota share and the decision about
    /// its continuation. The same reasoning as the cancel service's budget after a close: the row is closed, the work is the
    /// closer's, and the host stopping is not a reason to drop it.
    /// </summary>
    internal static readonly TimeSpan AfterClaimBudget = RunCancellationService.AfterCloseBudget;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    // The closer is the one the container registers: it reaches the run event sinks. Its store is the run store of this
    // class, so that the two can never be different stores.
    private readonly IRunStore _runStore = closure.Store;
    private readonly RunClosure _closure = closure;
    private readonly TickOptions<RunReconciliationOptions> _tickOptions = new(optionsMonitor, logger, "run reconciliation scan");
    private readonly TickOptions<TraconRunContinuationOptions> _continuationOptions = new(continuationOptionsMonitor, logger, "run reconciliation scan (continuation)");

    /// <summary>Reads, from the application services, whether this loop runs.</summary>
    /// <param name="services">The application services.</param>
    /// <returns><see langword="true"/> when the loop runs.</returns>
    public static bool IsEnabled(IServiceProvider services)
        => IsSwitchedOn(services.GetRequiredService<IOptionsMonitor<RunReconciliationOptions>>().CurrentValue);

    /// <summary>The rule both the gate and the loop itself read.</summary>
    internal static bool IsSwitchedOn(RunReconciliationOptions options) => options.Enabled;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsSwitchedOn(optionsMonitor.CurrentValue))
        {
            return;
        }

        // 🚨 Wait for the schema to be ready BEFORE the first SQL attempt.
        try
        {
            await schemaReadyGate.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Single-executor selection: when disabled (the default),
        // guard.IsHeld is always true and RunAsync returns immediately without
        // issuing any query to the store.
        var guard = new SingletonGuard(leaseStore, singletonOptionsMonitor, "run-reconciliation", logger, _clock);
        var guardTask = guard.RunAsync(stoppingToken);

        using var timer = new PeriodicTimer(optionsMonitor.CurrentValue.ScanInterval, _clock);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                if (guard.IsHeld)
                {
                    await TickAsync(stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            await guardTask.ConfigureAwait(false);
        }
    }

    private async Task TickAsync(CancellationToken stoppingToken)
    {
        if (!_tickOptions.TryRead(out var options))
        {
            return;
        }

        // Read BEFORE the claim, with the scan's own options: the claim closes every run it returns, and the decision to
        // continue each one needs these. A read that failed after the claim would leave the claimed runs closed with no
        // decision made, and no later scan looks at those rows again.
        if (!_continuationOptions.TryRead(out var continuation))
        {
            return;
        }

        try
        {
            var claimed = await _runStore
                .ClaimOrphanedRunsAsync(options.OrphanThreshold, options.MaxRunsPerScan, stoppingToken)
                .ConfigureAwait(false);

            if (claimed.Count > 0 && logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "{Count} orphaned run(s) closed (threshold: {Threshold}).",
                    claimed.Count,
                    options.OrphanThreshold);
            }

            // 🚨 One run at a time, each in its own try. The claim above already closed every one of these rows,
            // so a run this loop skips is not orphaned any more and no later scan looks at it: an exception
            // from one run's continuation must not decide the fate of the runs claimed after it.
            foreach (var record in claimed)
            {
                // 🚨 What follows the claim is a debt of rows that are already closed, and no later scan looks at them: it
                // runs under a budget of its own for each run, not under the host's stop. A stop that cancelled it here
                // dropped the announcement, the quota share and the continuation decision of this run AND of every run
                // claimed after it. The host's own shutdown timeout still bounds the whole pass.
                // A judge run of the control plane never reached the sinks or the quota while it ran, and it has no
                // session to continue in: the claim closing its row is all there is to do. Told to a sink, its end was the
                // end of a run the sink never saw start; its share was spend that is not the tenant's.
                if (JudgeRuns.IsJudgeRun(record))
                {
                    continue;
                }

                using var budget = new CancellationTokenSource(AfterClaimBudget, _clock);

                // The store wrote the closing event in the statement that closed the row, so no writer handed it to the
                // sinks: a sink that saw this run start hears that it ended.
                await AnnounceClosedAsync(record, budget.Token).ConfigureAwait(false);

                // A root run the claim closed never wrote its share to the quota counter: its process stopped before it ended.
                // Written here, after the row is closed and before the decision about its continuation, which may return early.
                await RecordQuotaShareAsync(record, budget.Token).ConfigureAwait(false);

                try
                {
                    await TryContinueAsync(record, continuation, budget.Token).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                    {
                        logger.LogWarning(exception, "Could not decide the continuation of orphaned run {RunId}.", record.Id);
                    }
                }
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, stoppingToken))
        {
            // A reconciliation pass must never crash the process: a failure
            // is retried on the next tick.
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Orphaned run reconciliation pass failed.");
            }
        }
    }

    /// <summary>Tells the sinks that a claimed run ended; a failure, or a budget that ran out, is logged and the pass goes on.</summary>
    /// <param name="record">The run the claim closed.</param>
    /// <param name="budget">The run's own budget for the work after the claim.</param>
    private async ValueTask AnnounceClosedAsync(RunRecord record, CancellationToken budget)
    {
        try
        {
            await _closure.AnnounceClosedAsync(record, budget).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Could not tell the run event sinks that orphaned run {RunId} ended.", record.Id);
            }
        }
    }

    /// <summary>
    /// Writes the quota share of a claimed run, if it ran: a root's, or what a child agent run's tools reported; a failure, or a budget
    /// that ran out, is logged and the pass goes on. The writer tells the kinds of rows apart.
    /// </summary>
    /// <param name="record">The run the claim closed.</param>
    /// <param name="budget">The run's own budget for the work after the claim.</param>
    private async ValueTask RecordQuotaShareAsync(RunRecord record, CancellationToken budget)
    {
        if (quotaShare is null)
        {
            return;
        }

        try
        {
            await quotaShare.RecordAsync(record, ran: null, budget).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Could not write the quota share of orphaned run {RunId}.", record.Id);
            }
        }
    }

    /// <summary>
    /// Decides whether a just-closed orphaned run is continued, and either
    /// enqueues it or records why not.
    /// </summary>
    /// <remarks>
    /// Checked in order: enabled AND session-bound, then a root agent turn
    /// (<see cref="RunContinuationEligibility"/>), then within
    /// <see cref="TraconRunContinuationOptions.MaxAttempts"/>, then
    /// whether every tool the run called may safely run again. Any step
    /// failing closed just RETURNS — the row is already correctly
    /// <see cref="RunStatus.Failed"/> from the claim. A refusal the operator
    /// can act on (not a root agent turn, an unsafe tool) is also written to
    /// the run as a <see cref="RunEventType.RunContinuationBlocked"/> event.
    /// </remarks>
    private async Task TryContinueAsync(RunRecord record, TraconRunContinuationOptions continuation, CancellationToken cancellationToken)
    {
        if (!continuation.Enabled ||
            record.SessionId is not { Length: > 0 } ||
            record.TenantId is not { Length: > 0 } tenantId)
        {
            return;
        }

        // An operator asked to cancel this run from another instance, and the process
        // that owned it died before it read the request. The claim closed the row as Failed
        // (the process died; the operator's wish is not the cause), but opening a continuation
        // would run the work the operator asked to stop.
        if (record.CancelRequestedAt is { } requestedAt)
        {
            await WriteBlockedEventAsync(
                record,
                $"cancellation was requested at {requestedAt:O}, and the process that ran it stopped before it could cancel the run.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // A workflow root, a workflow step or a callable sub-agent's run is
        // not an agent turn of its own. The claim already closed it as Failed;
        // the event says why nothing follows, and for a workflow how to resume it.
        if (RunContinuationEligibility.Refusal(record) is { } refusal)
        {
            await WriteBlockedEventAsync(record, refusal, cancellationToken).ConfigureAwait(false);
            return;
        }

        // 🚨 GetRunAsync (the chain walk) and ListToolInvocationsAsync read their
        // tenant IMPLICITLY from the ambient ITenantContext (unlike
        // QueryRunsAsync); this background loop carries no ambient tenant on its
        // own, so it is opened here for the source run's OWN tenant. Without it,
        // the tool ledger silently reads empty and every run looks tool-free
        // (K memory note), and the chain walk stops at the first ancestor, so
        // MaxAttempts above 1 never sees the older links.
        string? unsafeTool;
        string? definitionRefusal = null;

        using (AmbientTenantScope.Begin(tenantId))
        {
            if (!await WithinContinuationLimitAsync(record, continuation.MaxAttempts, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            // The rules the continuation job applies to the definition, applied before the job exists: a job its handler
            // refuses leaves a placeholder run that is Failed and never started, and the interrupted run learns nothing.
            if (definitions is not null)
            {
                // The definition the catalog runs for the name: the job that continues the run reads the same one.
                AgentDefinition? stored = null;
                string? lookupFailure = null;

                try
                {
                    stored = (await CompilableDefinitionReader
                        .ReadAsync(definitions, parameterFactory, record.AgentName, record.AgentVersion, cancellationToken)
                        .ConfigureAwait(false)).Definition;
                }
                catch (TraconException exception)
                {
                    // A source that fails while the name is looked up: the run is not continued and the event says why.
                    // The lookup has already recorded the failure and normalized its text.
                    lookupFailure = $"The definition of agent '{record.AgentName}' could not be read, so the run cannot be continued: {exception.Message}";
                }

                definitionRefusal = lookupFailure
                    ?? RunContinuationEligibility.DefinitionRefusal(stored, record.AgentName, record.AgentVersion);

                // The recorded input and the parameter values the turn is sent with: the handler refuses a run without
                // them after the job exists, and the run it leaves behind is a placeholder that never started.
                if (definitionRefusal is null && inputs is not null && stored is not null)
                {
                    var input = await inputs.GetAsync(tenantId, record.Id, cancellationToken).ConfigureAwait(false);

                    definitionRefusal = RunContinuationEligibility.InputRefusal(record.Id, input)
                        ?? (input is null
                            ? null
                            : RunContinuationEligibility.ParameterDecision(record.Id, record.AgentName, input, stored, parameterFactory).Refusal);
                }
            }

            unsafeTool = await FindUnsafeToolAsync(record.Id, cancellationToken).ConfigureAwait(false);
        }

        if (definitionRefusal is not null)
        {
            await WriteBlockedEventAsync(record, definitionRefusal, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (unsafeTool is not null)
        {
            await WriteBlockedEventAsync(
                record,
                $"tool '{unsafeTool}' may not be safely repeated (destructive or external effect, not declared SafeToRepeat).",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        await EnqueueContinuationAsync(record, tenantId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Walks <see cref="RunRecord.ContinuedFromRunId"/> backward, bounded by
    /// <paramref name="maxAttempts"/>.
    /// </summary>
    /// <remarks>
    /// Stops as soon as the count reaches the limit — for the common
    /// <c>MaxAttempts = 1</c> case, a run that is already itself a
    /// continuation (<see cref="RunRecord.ContinuedFromRunId"/> set) is
    /// rejected WITHOUT fetching anything.
    /// </remarks>
    private async ValueTask<bool> WithinContinuationLimitAsync(RunRecord record, int maxAttempts, CancellationToken cancellationToken)
    {
        var priorContinuations = 0;
        var cursor = record.ContinuedFromRunId;

        while (cursor is { } ancestorId)
        {
            priorContinuations++;

            if (priorContinuations >= maxAttempts)
            {
                return false;
            }

            var ancestor = await _runStore.GetRunAsync(ancestorId, cancellationToken).ConfigureAwait(false);
            cursor = ancestor?.ContinuedFromRunId;
        }

        return true;
    }

    /// <summary>
    /// Finds the first tool call in the run's ledger whose effect cannot be
    /// safely repeated. <see langword="null"/> if the run is safe to continue.
    /// </summary>
    /// <remarks>
    /// A tool no longer in the registry (renamed or removed since the run)
    /// is treated as unsafe: its effect and <c>SafeToRepeat</c> declaration
    /// can no longer be read, so safety cannot be verified. Three kinds of tool are the exception. A hosted tool: the
    /// provider ran its call inside a model turn that already answered, and a continuation does not run it again. The
    /// searches Tracon adds to a run itself (the knowledge search, the conversation memory search, the file text search): they
    /// were never in the registry and they only read, so a repeat has no effect to undo. And the file tools of a session
    /// workspace, judged by the effect the workspace gives them: a read or a write passes, because the continuation plays
    /// a recorded call back from the record and asks for approval again for one it has no record of; a delete stops the
    /// continuation, as a destructive registry tool does, because a workspace delete cannot declare that it is safe to
    /// repeat. A <c>file_access_</c> name the workspace does not offer is an unknown tool.
    /// </remarks>
    private async ValueTask<string?> FindUnsafeToolAsync(Guid runId, CancellationToken cancellationToken)
    {
        var invocations = await _runStore.ListToolInvocationsAsync(runId, cancellationToken).ConfigureAwait(false);

        if (invocations.Count == 0)
        {
            return null;
        }

        var descriptors = toolRegistry.List();

        foreach (var invocation in invocations)
        {
            // A hosted tool's call ran at the provider inside a model call that already answered: a continuation
            // sends the history on and runs no hosted call again, so there is no effect to repeat.
            if (hostedTools?.Contains(invocation.ToolName) == true)
            {
                continue;
            }

            var descriptor = descriptors.FirstOrDefault(
                candidate => string.Equals(candidate.Name, invocation.ToolName, StringComparison.Ordinal));

            // The registry's verdict comes first: a registered tool that shares one of these names is judged by its
            // own declaration, not excused by the name.
            if (descriptor is null && BuiltInToolGovernance.IsRepeatableRead(invocation.ToolName))
            {
                continue;
            }

            if (descriptor is null && SessionWorkspaceProvider.ToolNames.Contains(invocation.ToolName, StringComparer.Ordinal))
            {
                if (SessionWorkspaceProvider.EffectOf(invocation.ToolName) == ToolEffect.Destructive)
                {
                    return invocation.ToolName;
                }

                continue;
            }

            if (descriptor is null || (descriptor.Effect is ToolEffect.Destructive or ToolEffect.External && !descriptor.SafeToRepeat))
            {
                return invocation.ToolName;
            }
        }

        return null;
    }

    /// <summary>Records on the run why automatic continuation did not follow.</summary>
    /// <param name="record">The claimed run.</param>
    /// <param name="reason">The clause that follows "Automatic continuation was refused: ".</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task WriteBlockedEventAsync(RunRecord record, string reason, CancellationToken cancellationToken)
    {
        try
        {
            // 🚨 The last sequence, not the events: ReadEventsAsync filters by the
            // AMBIENT tenant, and this loop has none of its own. For another
            // tenant's run it read nothing, the event took sequence 0 - the one
            // the claim's RunFailed event already holds - and the write was
            // refused as a duplicate, so the refusal never reached the run.
            var last = await _runStore.GetLastEventSequenceAsync(record.Id, cancellationToken).ConfigureAwait(false);

            await _runStore.AppendEventAsync(
                new RunEvent
                {
                    RunId = record.Id,
                    Sequence = (last ?? -1) + 1,
                    Type = RunEventType.RunContinuationBlocked,
                    Text = $"Automatic continuation was refused: {reason}",
                    Timestamp = _clock.GetUtcNow(),
                    TenantId = record.TenantId,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Could not record why continuation was refused: {RunId}.", record.Id);
            }
        }
    }

    private async Task EnqueueContinuationAsync(RunRecord record, string tenantId, CancellationToken cancellationToken)
    {
        var continuationRunId = TraconId.NewId();
        var now = _clock.GetUtcNow();

        // The continuation belongs to the user and carries the labels of the run it continues, as the worker will
        // record them when it opens the run; the queued row says so from the start, so a list that filters by user or
        // label finds it while it waits and when it closes without ever running.
        var (userId, labels) = QueuedRunAttribution.FromRecord(record);

        // A placeholder row, same rationale as the HTTP queued-run path
        // (AgentEndpoints.RunQueuedAsync): if enqueuing below fails, there
        // must be a row to close back to Failed.
        await _runStore.StartRunAsync(
            new RunStartInfo
            {
                RunId = continuationRunId,
                AgentName = record.AgentName,
                Status = RunStatus.Queued,
                StartedAt = now,
                TenantId = tenantId,
                UserId = userId,
                Labels = labels,
                SessionId = record.SessionId,
                ContinuedFromRunId = record.Id,
                Culture = record.Culture,
            },
            cancellationToken).ConfigureAwait(false);

        try
        {
            await jobStore.EnqueueAsync(
                new JobRecord
                {
                    Id = continuationRunId,
                    TenantId = tenantId,
                    HandlerKey = JobHandlerKeys.RunContinuation,
                    TargetName = record.AgentName,
                    Status = JobStatus.Pending,
                    Payload = BuildContinuationPayload(record.Id, continuationRunId),
                    MaxAttempts = 1,
                    ScheduledFor = now,
                    CreatedAt = now,
                },
                [],
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            var correlationId = SafeErrorText.NewCorrelationId();

            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Could not enqueue continuation for run {RunId}. (ref: {CorrelationId})", record.Id, correlationId);
            }

            try
            {
                await _closure.CloseAsync(
                    new RunClosureRequest
                    {
                        RunId = continuationRunId,
                        TenantId = tenantId,
                        Status = RunStatus.Failed,
                        Error = ClosingRunError.From(exception, correlationId),
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception completionException) when (OperationCancellation.IsFailure(completionException, cancellationToken))
            {
                if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        completionException,
                        "Could not close the un-enqueued continuation placeholder: {RunId}.",
                        continuationRunId);
                }
            }
        }
    }

    /// <summary>
    /// Builds the payload for a <see cref="JobHandlerKeys.RunContinuation"/> job.
    /// Parsing happens in <c>RunContinuationJobHandler.ParsePayload</c>
    /// (hand-written, AOT-compatible); this is written by hand for the same reason.
    /// </summary>
    private static System.Text.Json.JsonElement BuildContinuationPayload(Guid sourceRunId, Guid continuationRunId)
    {
        using var buffer = new MemoryStream();

        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("sourceRunId", sourceRunId);
            writer.WriteString("continuationRunId", continuationRunId);
            writer.WriteEndObject();
        }

        using var document = System.Text.Json.JsonDocument.Parse(buffer.ToArray());

        return document.RootElement.Clone();
    }
}
