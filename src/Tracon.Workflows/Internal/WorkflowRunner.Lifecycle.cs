using System.Diagnostics;
using System.Text.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

// Starts and completes the workflow run, cancels it, and applies its time limit.
internal sealed partial class WorkflowRunner
{
    /// <summary>Starts the graph and triggers the first turn.</summary>
    /// <remarks>
    /// If <c>TurnToken</c> is not sent, the graph only swallows the
    /// incoming message and no agent speaks. Measured.
    /// </remarks>
    /// <returns>
    /// The started run, and whether it accepted a turn token. A graph whose first step takes none refuses it, and no pass
    /// is run for it.
    /// </returns>
    private async ValueTask<(StreamingRun Run, bool TurnSent)> StartAsync(
        Workflow workflow,
        WorkflowExecution execution,
        CancellationToken cancellationToken)
    {
        var checkpointManager = _options.Value.EnableCheckpointing
            ? CheckpointManager.CreateJson(new TraconCheckpointStore(_checkpointStore, _services.TenantContext), null)
            : null;

        StreamingRun run;

        if (execution.ResumeFrom is { } checkpointId)
        {
            if (checkpointManager is null)
            {
                throw new TraconException(
                    "Checkpoint writing must be enabled on the server to resume from a checkpoint.");
            }

            // Fetched once and reused below: the proactive generation check
            // needs it before attempting resume, and the failure message
            // (if resume still fails for another reason) needs the same
            // record - fetching it twice would waste a query on the common,
            // successful path AND on the failure path.
            var recorded = await _planner.FindCheckpointMetadataAsync(execution.SessionId, checkpointId, cancellationToken)
                .ConfigureAwait(false);

            if (recorded?.StateSchemaVersion > TraconCheckpointStore.CurrentStateSchemaVersion)
            {
                throw new TraconException(
                    $"Workflow '{execution.WorkflowName}' cannot be resumed from checkpoint '{checkpointId}': " +
                    $"it was written with Tracon schema generation {recorded.StateSchemaVersion}; " +
                    $"this Tracon version can read up to generation {TraconCheckpointStore.CurrentStateSchemaVersion}. " +
                    "Update the Tracon packages.");
            }

            try
            {
                run = await InProcessExecution.ResumeStreamingAsync(
                    workflow,
                    new CheckpointInfo(execution.SessionId, checkpointId),
                    checkpointManager,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException exception)
            {
                // MAF's raw message ("not compatible with the workflow") does
                // not say what to do about it. The cause is that executor ids
                // changed. A restart does not change them: WorkflowAgentIdentity
                // gives every agent step a permanent id. A change to the
                // graph does: the pattern, the steps, their order or the
                // node-list form, or a code-defined graph whose own
                // executors take a new id in each process.
                throw new TraconException(
                    $"Workflow '{execution.WorkflowName}' cannot be resumed from this checkpoint: " +
                    "the graph's structure differs from when the checkpoint was written. " +
                    "The workflow's pattern, its steps, their order or its node list changed, " +
                    "or a code-defined graph builds an executor whose id changes between processes. " +
                    "Start a new run.",
                    exception);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException or ArgumentException)
            {
                // Unlike the InvalidDataException case above (a known cause:
                // executor ids changed), this is the checkpoint STATE itself
                // failing to deserialize - the same class of failure
                // AgentSessionManager reports for sessions. The message
                // reports what was RECORDED, not a guess.
                var recordedMafVersion = recorded?.StateMafVersion ?? "unknown (written before version stamping existed)";

                throw new TraconException(
                    $"Workflow '{execution.WorkflowName}' cannot be resumed from checkpoint '{checkpointId}': " +
                    "its state could not be read. It was written with Microsoft Agent Framework " +
                    $"{recordedMafVersion}; this process is running {TraconCheckpointStore.CurrentMafVersion}. " +
                    "If the Microsoft Agent Framework version changed, start a new run instead of resuming.",
                    exception);
            }
        }
        else
        {
            var input = new List<ChatMessage>();

            if (execution.Message is { Length: > 0 } message)
            {
                input.Add(new ChatMessage(ChatRole.User, message));
            }

            // A SEPARATE overload is called when checkpointing is off: the
            // manager parameter is not nullable, and passing null would crash
            // at run time.
            run = checkpointManager is null
                ? await InProcessExecution.RunStreamingAsync(
                    workflow,
                    input,
                    execution.SessionId,
                    cancellationToken).ConfigureAwait(false)
                : await InProcessExecution.RunStreamingAsync(
                    workflow,
                    input,
                    checkpointManager,
                    execution.SessionId,
                    cancellationToken).ConfigureAwait(false);
        }

        // An EXTRA TurnToken must NOT be sent on a /respond call
        // (Answers non-empty): the checkpoint already republishes the pending
        // request BY ITSELF - the extra token
        // has a VISIBLE side effect whenever the graph's ENTRY node is an
        // AIAgentBinding (an agent-host SUBSCRIBED to the turn token): the
        // agent thinks it is "a new turn", reruns FROM SCRATCH, produces a
        // second (unanswered) WorkflowRequest, and the stream falls back into
        // AwaitingInput - previously MEASURED, a pattern that repeated 100% of
        // the time on EVERY respond call. On a graph made of plain executors
        // (not subscribed to TurnToken) this extra token had no visible
        // effect, which is why the existing coverage (ApprovalWorkflow,
        // WorkflowRunnerTests) never caught the defect at all.
        // 🚨 This is DELIBERATELY distinguished from a PLAIN /resume (Answers
        // EMPTY): the first attempt skipped the token on ALL resumes (even
        // when Answers was empty) and empirically left the
        // KontrolNoktasindanSurdurulur test hanging for up to 10 minutes (a
        // stream with no TurnToken on a checkpoint that has no pending request
        // at all, FULLY Idle, never ends naturally - it only stops at
        // RunTimeout). Resumes OTHER than ANSWERING a pending request
        // therefore KEEP the OLD behavior (always sending the token).
        var turnSent = execution.Answers.Count == 0
            && await run.TrySendMessageAsync(new TurnToken(emitEvents: true)).ConfigureAwait(false);

        return (run, turnSent);
    }

    /// <returns>The closing event, as the store and the sinks have it.</returns>
    private async ValueTask<RunEvent> CompleteAsync(
        WorkflowExecution execution,
        AgentRunScope scope,
        RunEventWriter writer,
        RunStatus status,
        RunError? error,
        Activity? activity,
        long startedAt,
        TimeSpan? requestTimeout)
    {
        // 🚨 Classified HERE, where the row closes, so every error the runner
        // builds gets a class: a participant's exception, the deadline, the
        // super-step limit, an undeliverable answer. Before, none did,
        // and a workflow failure was invisible on the error-class dashboard
        // while its own participant's row carried the class.
        if (error is not null)
        {
            error = _errors.Classify(error);
        }

        // A workflow row has no model of its own: only the agent
        // runs beneath it carry token cost, which shows up in the tree total. What
        // its own function nodes reported beyond tokens is the row's own snapshot,
        // read once here; an item reported later stays in the run's detail.
        var nonTokenCost = scope.NonTokenCost?.Seal();

        // 🚨 Asked BEFORE this process closes the row: afterwards the row says what this process wrote. A process that was only
        // silent (its lease ran out, a closer took the run over) ends its run later; the closer wrote the run's share into the
        // counter already, and this process writing it again would count one run twice. The window between the question and
        // the write is narrow and not shut; the counter is approximate and the other error is the worse one.
        var shareWritten = await ClosedByACloserAsync(execution, scope).ConfigureAwait(false);

        // The requests the run waits on are read once, before the row closes: the closing event names them, the inbox rows
        // are written from them, and the webhooks share them. Every one of them is in the store already: a request event is
        // written in order as the engine publishes it, and only the streamed text is ever queued behind the stream.
        var awaiting = status == RunStatus.AwaitingInput
            ? await ReadAwaitingRequestsAsync(execution).ConfigureAwait(false)
            : [];

        // Before the row says it waits: an answer that arrives at once must find the checkpoint it continues from.
        if (status == RunStatus.AwaitingInput)
        {
            await TakeOverCheckpointAsync(execution, scope).ConfigureAwait(false);
        }

        var closingPayload = AwaitingPayload(awaiting);

        // 🚨 The inbox rows and the request webhooks are written after the row is AwaitingInput and before any sink hears
        // the end: a sink that answers the request at once (lists it, queues the answer) must find the run waiting and its
        // request open, and the notice of the request must be queued before the answer it can cause.
        var closingEvent = await writer.CompleteAsync(
            status,
            usage: null,
            error,
            cost: null,
            nonTokenCost: nonTokenCost,
            modelId: null,
            modelProvider: null,
            closingEventPayload: closingPayload,
            closingPayloadHoldsIdsOnly: true,
            beforeClosingSinkDispatch: awaiting.Count > 0
                ? () => RecordAndAnnounceRequestsAsync(execution, scope, writer, awaiting, requestTimeout)
                : null,
            cancellationToken: CancellationToken.None).ConfigureAwait(false)

            // A runner's own writer never closes from outside, and only that kind of close comes back without its event.
            ?? throw new InvalidOperationException($"The closing event of workflow run {execution.RunId} was not written.");

        if (!writer.StartRefused && !writer.ClosingRefused)
        {
            if (!shareWritten)
            {
                await RecordQuotaAsync(execution, scope, nonTokenCost, CancellationToken.None).ConfigureAwait(false);
            }

            await PublishRunWebhookAsync(execution, scope, status, error, startedAt, nonTokenCost).ConfigureAwait(false);
        }

        // 🚨 The checkpoints of a run awaiting a human are NEVER deleted: the
        // response resumes from exactly those checkpoints. The cleanup
        // setting is only for runs that have genuinely finished.
        if (!_options.Value.KeepCheckpointsAfterCompletion &&
            status != RunStatus.AwaitingInput &&
            !IsLeftToItsJob(status) &&
            !await SessionHasOpenRunAsync(execution).ConfigureAwait(false))
        {
            await DiscardCheckpointsAsync(execution).ConfigureAwait(false);
        }

        if (!writer.StartRefused && !writer.ClosingRefused)
        {
            var elapsed = _services.TimeProvider.GetElapsedTime(startedAt);

            _services.Metrics?.RecordRun(
                execution.WorkflowName,
                status,
                scope.TenantId ?? _services.TenantContext.TenantId,
                modelId: null,
                elapsed,
                usage: null);
        }

        if (activity is null)
        {
            return closingEvent;
        }

        activity.SetTag(TraconDiagnostics.Tags.Status, status.ToString());

        if (error is not null)
        {
            activity.SetStatus(ActivityStatusCode.Error, error.Message);
        }

        // The span is stopped BEFORE it goes to the collector: stopping
        // triggers the ActivityStopped event, and the root span itself also
        // enters the buffer.
        activity.Stop();

        if (_services.TraceCollector is not null)
        {
            await _services.TraceCollector.CompleteRunAsync(
                activity.TraceId.ToString(),
                activity.SpanId.ToString(),
                execution.RunId,
                scope.TenantId ?? _services.TenantContext.TenantId,
                status,
                CancellationToken.None).ConfigureAwait(false);
        }

        activity.Dispose();

        return closingEvent;
    }

    /// <summary>
    /// Gives a resumed run that waits on the request it was resumed at the checkpoint it was resumed from.
    /// </summary>
    /// <remarks>
    /// A resume of a waiting run publishes the request again and stops: no step ran, so the engine wrote no checkpoint, and
    /// an answer to the run had nothing to continue from. The copy belongs to the run, so it stays answerable and can be
    /// resumed after the run it came from was cancelled or removed. A copy that cannot be written does not fail the run; an
    /// answer to it is then refused before it is recorded.
    /// </remarks>
    private async ValueTask TakeOverCheckpointAsync(WorkflowExecution execution, AgentRunScope scope)
    {
        if (execution is not { ResumeFrom: { } checkpointId, Answers.Count: 0 } || !_options.Value.EnableCheckpointing)
        {
            return;
        }

        try
        {
            var written = await _checkpointStore
                .ListByRunAsync(scope.TenantId ?? _services.TenantContext.TenantId, execution.RunId, CancellationToken.None)
                .ConfigureAwait(false);

            if (written.Count == 0 &&
                await _planner.FindCheckpointMetadataAsync(execution.SessionId, checkpointId, CancellationToken.None)
                    .ConfigureAwait(false) is { } source)
            {
                await new TraconCheckpointStore(_checkpointStore, _services.TenantContext)
                    .CopyToRunAsync(source, execution.RunId, _services.TimeProvider.GetUtcNow(), CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            _logger.LogWarning(
                exception,
                "Resumed workflow run {RunId} waits for input but could not take over the checkpoint it was resumed from; answer the run it continues instead.",
                execution.RunId);
        }
    }

    private static async ValueTask CancelAsync(StreamingRun run, CancellationToken cancellationToken)
    {
        try
        {
            await run.CancelRunAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            // The run's own token decides: after the caller cancelled,
            // the cancellation propagates as before; on the super-step limit
            // path nothing of ours is cancelled, so an OperationCanceledException
            // here is a failure and must not turn the limit into "Canceled".
            // A run that cannot be canceled does not change the fact that the
            // limit was exceeded; the error is swallowed and the run is
            // closed anyway.
        }
    }

    /// <summary>The stream's first event: the stored start, with the workflow's name and the session the stream has always named.</summary>
    /// <remarks>
    /// The number and the time are the stored event's, so a client joins it to the history; a run that continues a row
    /// numbers its start after the events already there. The text and the payload stay the stream's own (the stored start
    /// carries no query for a workflow). A writer that wrote no start (recording off or failed) gives the first number.
    /// </remarks>
    private RunEvent FirstEvent(WorkflowExecution execution, RunEvent? stored)
        => new()
        {
            RunId = execution.RunId,
            Sequence = stored?.Sequence ?? 0,
            Type = RunEventType.RunStarted,
            Timestamp = stored?.Timestamp ?? _services.TimeProvider.GetUtcNow(),
            Text = execution.WorkflowName,
            Payload = execution.SessionId,
        };

    /// <summary>
    /// The reason a cancelled run carries when nobody asked for the stop: its own
    /// deadline, the time limit of the job running it, or the worker that runs the job
    /// stopping or losing its lease. <see langword="null"/> for a stop its caller asked for.
    /// </summary>
    /// <param name="deadline">The run's own deadline, and the token the run was started with.</param>
    /// <returns>The reason, or <see langword="null"/>.</returns>
    /// <remarks>
    /// <para>
    /// Written once and read from the places that close a cancelled run. The status
    /// stays <see cref="RunStatus.Canceled"/> - a deadline stops a run, it does not
    /// fault one - so this text is the only thing that tells an operator a timeout
    /// apart from a cancellation somebody asked for.
    /// </para>
    /// <para>
    /// The job's reasons are read only when the run's own token was cancelled, and
    /// only from the job attempt the worker opened around its handler. The time limit
    /// gets its own type, which keeps recovery from continuing the run; the worker
    /// stopping and a lost lease get <see cref="TraconErrorTypes.Interrupted"/>, which
    /// does not; a job that was cancelled gets no reason, because somebody asked.
    /// </para>
    /// </remarks>
    private RunError? StopReason(RunDeadline deadline)
    {
        if (deadline.Fired)
        {
            return deadline.ToRunError();
        }

        if (!deadline.CallerStopped)
        {
            return null;
        }

        return AmbientJobAttempt.Current?.Reason switch
        {
            // The job's time limit is a reason of its own, not an
            // interruption; WorkflowRecovery never continues a run closed with it.
            JobStopReason.MaxDurationExceeded => AmbientJobAttempt.Current.ToRunError("Workflow run"),

            // 🚨 The host stopping and the lease going to another worker are not a cancel anybody asked for, and a host
            // that maps its own records from the sink must tell them apart from one: the status stays Canceled (the run
            // is left to its job, which may continue it), and the type says why. Recovery continues a run of this type;
            // only the job's time limit stops it.
            JobStopReason.WorkerStopping => Interrupted(_options.Value.ResumeInterruptedRuns
                ? "The host stopped while this workflow run was executing; its job will continue it from the latest checkpoint."
                : "The host stopped while this workflow run was executing."),
            JobStopReason.LeaseLost => Interrupted("The worker lost the lease on this workflow run's job."),
            _ => null,
        };

        static RunError Interrupted(string message)
            => new() { Type = TraconErrorTypes.Interrupted, Message = message };
    }

    /// <summary>
    /// Re-arms the run's deadline from the workflow's own run timeout, cut to the host's ceiling.
    /// </summary>
    /// <param name="execution">The run.</param>
    /// <param name="found">The workflow the graph came from: a stored definition, or a registration in code.</param>
    /// <param name="settings">The engine's settings.</param>
    /// <param name="deadline">The run's deadline.</param>
    /// <returns>A task that completes when the deadline is re-armed.</returns>
    /// <remarks>
    /// The save refuses a value above the ceiling, and so does the host's start for a workflow
    /// registered in code (<see cref="TraconWorkflowOptionsValidator"/>); a value that is above a
    /// ceiling lowered later still runs, cut to it, and the cut is logged.
    /// </remarks>
    private async ValueTask ApplyRunTimeoutAsync(
        WorkflowExecution execution,
        WorkflowCatalog.FoundWorkflow found,
        TraconWorkflowOptions settings,
        RunDeadline deadline)
    {
        if ((found.Definition?.RunTimeout ?? found.Code?.RunTimeout) is not { } requested)
        {
            return;
        }

        var ceiling = WorkflowDefinitionValidator.RunTimeoutCeiling(settings.RunTimeout, settings.MaxRunTimeout);
        var limit = requested;

        if (requested > ceiling)
        {
            _logger.LogWarning(
                "Workflow {Workflow} sets a run timeout of {Requested}, above the host's ceiling of {Ceiling}; run {RunId} is cut to the ceiling. {Fix}",
                execution.WorkflowName,
                requested,
                ceiling,
                execution.RunId,
                found.Code is null
                    ? "Save the workflow again with a value that fits."
                    : "Lower WorkflowRegistrationOptions.RunTimeout, or raise 'Tracon:Workflows:MaxRunTimeout'.");

            limit = ceiling;
        }

        await deadline.RearmAsync(limit, _services.TimeProvider, byRegistration: found.Code is not null).ConfigureAwait(false);
    }
}
