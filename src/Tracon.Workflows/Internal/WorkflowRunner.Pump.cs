using System.Diagnostics;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

// Pumps the events of a running workflow into the run, and delivers responses
// to its pending requests.
internal sealed partial class WorkflowRunner
{
    /// <summary>
    /// Runs the graph and streams its events. Errors are returned inside a
    /// <see cref="PumpedEvent"/>, not thrown as exceptions.
    /// </summary>
    /// <remarks>
    /// In an <c>async iterator</c> body, <c>yield return</c> cannot appear in
    /// the same block as <c>try/catch</c>; the error is therefore carried as a
    /// value and the caller turns it into a status.
    /// </remarks>
    private async IAsyncEnumerable<PumpedEvent> PumpAsync(
        Workflow workflow,
        WorkflowExecution execution,
        TraconWorkflowOptions settings,
        AgentRunScope scope,
        RunEventWriter writer,
        TraconRunRecordingOptions recording,
        CancellationTokenSource linked,
        Activity? runActivity)
    {
        // 🚨 The run's root span is made current BEFORE execution starts, for the same reason as the scope below:
        // the task the framework starts captures the ambient Activity too. The assignment made in the body of
        // RunGuardedAsync does not survive the first `yield return` (the next MoveNextAsync runs in the consumer's
        // context), so without it every span of every executor and every agent step was a root of its own trace and
        // the collector, which finds the owning run by walking the parent chain, gave it to no run (measured in
        // A stored workflow's run trace held `tracon.run` and nothing else).
        if (runActivity is not null)
        {
            Activity.Current = runActivity;
        }

        // 🚨 The scope is written BEFORE execution starts; the assignment
        // inside the loop is not enough. Measured:
        // InProcessExecution.RunStreamingAsync starts a background task that
        // runs the executors, and that task captures the ExecutionContext AT
        // THAT EXACT MOMENT. If the scope were only written before
        // MoveNextAsync, nested agent calls would be rejected with "run
        // recording is closed" and the workflow would run silently empty --
        // producing no agent row and no checkpoint at all.
        TraconRunContext.SetCurrent(scope);

        StreamingRun? run = null;
        var turnUnread = false;
        PumpedEvent? startupFailure = null;

        try
        {
            (run, turnUnread) = await StartAsync(workflow, execution, linked.Token).ConfigureAwait(false);
        }
        // 🚨 `when (linked.IsCancellationRequested)`. An
        // OperationCanceledException raised while neither the caller nor the
        // workflow timeout cancelled anything is a provider failure - most
        // often HttpClient reporting its own deadline - and recording it as a
        // cancelled workflow hid a real outage behind a user action.
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            startupFailure = PumpedEvent.FromCancellation();
        }
        catch (Exception exception)
        {
            startupFailure = PumpedEvent.FromFailure(_errors.ToRunError(exception, execution.RunId));
        }

        // 🚨 `yield return` cannot appear inside a `catch` block (CS1631).
        // The error is therefore captured as a value and streamed AFTER the
        // block ends.
        if (startupFailure is { } failure)
        {
            yield return failure;
            yield break;
        }

        if (run is null)
        {
            yield break;
        }

        await using (run.ConfigureAwait(false))
        {
            var superSteps = new SuperStepCounter(settings.MaxSuperSteps, freshStart: execution.ResumeFrom is null && execution.Answers.Count == 0);

            // Answers for pending requests are looked up by id; the same
            // request is never answered twice.
            var answers = execution.Answers.ToDictionary(
                static answer => answer.RequestId,
                StringComparer.Ordinal);

            var delivered = new HashSet<string>(StringComparer.Ordinal);

            // The finish reason of every streamed step of the super step in progress (see WorkflowStepReasons).
            var stepReasons = new WorkflowStepReasons();

            // The failure an executor event reports is logged
            // ONCE, under one ref, and the same ref names it on the event and
            // on the run row - MAF can report one exception as an executor
            // failure, a graph error and a thrown step.
            (Exception Exception, string CorrelationId)? loggedFailure = null;

            // 🚨 The stream must be reopened AFTER the response is sent.
            // Measured: SendResponseAsync queues a message, but the
            // WatchStreamAsync enumerator being consumed at that moment has
            // already decided to finish; only a new enumerator sees the
            // continuing super-steps.
            var reopened = false;

            // A stream reopened without an answer is for a pass the ended stream did not run, and its first event must
            // start that pass. Anything else is the rest of a pass a step asked to halt: the run ends there (see
            // StreamReopenRule).
            var expectPassStart = false;
            var haltRequested = false;

            while (true)
            {
                var responded = false;

                // Whether this enumerator read any event AFTER the last answer it delivered. See the reopen decision below.
                var readSinceResponse = false;

                // The enumerator's own token: cancelled by the run's, and by StalledStreamGuard when a reopened stream
                // has nothing left to wait for.
                using var streamSource = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                var enumerator = run
                    .WatchStreamAsync(blockOnPendingRequest: false, streamSource.Token)
                    .GetAsyncEnumerator(streamSource.Token);

                try
                {
                    while (true)
                    {
                        // 🚨 MAF does NOT honor an external cancellation token in
                        // the middle of a running step. Measured (2026-08-18)
                        // on a real sequential graph: the caller
                        // cancels, MoveNextAsync still returns the remaining
                        // events, the stream ends normally and the run was
                        // recorded as Completed with error: null — the opposite
                        // of what the caller was told, at full cost.
                        //
                        // The boundary between two super-steps is the first
                        // place Tracon can see the request, so cancellation
                        // is enforced HERE, using MAF's own CancelRunAsync path
                        // rather than abandoning the enumerator: a half-run step
                        // must still close through the framework.
                        if (linked.IsCancellationRequested)
                        {
                            await CancelAsync(run, linked.Token).ConfigureAwait(false);

                            yield return PumpedEvent.FromCancellation();

                            yield break;
                        }

                        WorkflowEvent? workflowEvent = null;
                        PumpedEvent? stepFailure = null;

                        try
                        {
                            // 🚨 The scope is rewritten on EVERY step; the reason
                            // is in the class documentation. Executors run
                            // exactly inside this call, so writing the scope
                            // only outside the loop is not enough.
                            TraconRunContext.SetCurrent(scope);

                            // The step is asked for here, in this body, as before; only the wait for it is guarded.
                            var moving = enumerator.MoveNextAsync().AsTask();

                            if (reopened
                                ? await StalledStreamGuard.MoveNextAsync(
                                    moving,
                                    () => run.GetStatusAsync(CancellationToken.None),
                                    streamSource,
                                    StalledStreamGuard.Grace,
                                    _services.TimeProvider,
                                    linked.Token).ConfigureAwait(false)
                                : await moving.ConfigureAwait(false))
                            {
                                workflowEvent = enumerator.Current;
                            }
                        }
                        // Same filter, same reason as StartAsync above.
                        catch (OperationCanceledException) when (linked.IsCancellationRequested)
                        {
                            stepFailure = PumpedEvent.FromCancellation();
                        }
                        catch (Exception exception)
                        {
                            stepFailure = PumpedEvent.FromFailure(_errors.ToRunError(exception, execution.RunId, loggedFailure));
                        }

                        if (stepFailure is { } failed)
                        {
                            yield return failed;
                            yield break;
                        }

                        if (workflowEvent is null)
                        {
                            // A reopened stream the guard ended: the framework's run loop was waiting for input and the
                            // stream for a halt signal it had already given to the first stream (see StalledStreamGuard).
                            if (reopened && streamSource.IsCancellationRequested && !linked.IsCancellationRequested
                                && _logger.IsEnabled(LogLevel.Debug))
                            {
                                _logger.LogDebug(
                                    "Workflow run {RunId}: a reopened event stream stayed silent for {Grace} while the run was halted; the wait was ended.",
                                    execution.RunId,
                                    StalledStreamGuard.Grace);
                            }

                            break;
                        }

                        if (expectPassStart)
                        {
                            expectPassStart = false;

                            if (workflowEvent is not WorkflowStartedEvent)
                            {
                                haltRequested = true;
                                break;
                            }
                        }

                        readSinceResponse = true;

                        // The pass that takes a turn token starts with this event (see StreamReopenRule).
                        if (workflowEvent is WorkflowStartedEvent)
                        {
                            turnUnread = false;
                        }

                        if (workflowEvent is SuperStepStartedEvent started && superSteps.Exceeds(started))
                        {
                            await CancelAsync(run, linked.Token).ConfigureAwait(false);

                            yield return PumpedEvent.FromFailure(new RunError
                            {
                                Type = nameof(TraconException),
                                Message = $"Workflow exceeded the {settings.MaxSuperSteps} super-step limit and was " +
                                          "stopped. The handoff or group chat loop may not be terminating; " +
                                          "lower the 'maxIterations' value or add a termination condition to " +
                                          "the agent instructions.",
                            });

                            yield break;
                        }

                        // The response is sent BEFORE the event is written to the
                        // stream: a pending-request event should describe only a
                        // request that is genuinely still pending.
                        if (workflowEvent is RequestInfoEvent info)
                        {
                            var delivery = await TryRespondAsync(run, info.Request, answers, delivered)
                                .ConfigureAwait(false);

                            if (delivery.Failure is { } deliveryFailure)
                            {
                                yield return PumpedEvent.FromFailure(deliveryFailure);
                                yield break;
                            }

                            if (delivery.Delivered)
                            {
                                responded = true;
                                readSinceResponse = false;

                                await RecordDeliveryAsync(execution).ConfigureAwait(false);

                                continue;
                            }
                        }

                        // A step on the host's own agent has no run of its own that could refuse an input request
                        // Tracon cannot carry, and the framework drops it from what it forwards. The step's updates
                        // are the one place it shows, so the workflow refuses it here; the step the framework has
                        // already started may still finish.
                        if (UnsupportedRequestIn(workflowEvent) is { } unsupported)
                        {
                            RunEvent? notice = null;

                            try
                            {
                                notice = await writer.AppendReservedAsync(
                                    ContentEventPayload.Describe(unsupported, recording.MaxPayloadLength), linked.Token)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (linked.IsCancellationRequested)
                            {
                            }

                            await CancelAsync(run, linked.Token).ConfigureAwait(false);

                            // A cancellation that arrived meanwhile wins, as for an agent run.
                            if (notice is null || linked.IsCancellationRequested)
                            {
                                yield return PumpedEvent.FromCancellation();

                                yield break;
                            }

                            yield return PumpedEvent.FromEvent(notice);
                            yield return PumpedEvent.FromFailure(
                                _errors.ToRunError(UnsupportedInputRequests.Refusal(unsupported), execution.RunId));

                            yield break;
                        }

                        string? failureText = null;

                        if (WorkflowRunErrors.FailureOf(workflowEvent) is { } reported)
                        {
                            loggedFailure = _errors.LogFailure(reported, execution.RunId, workflowEvent, loggedFailure);
                            failureText = SafeErrorText.ForPersistence(loggedFailure.Value.Exception, loggedFailure.Value.CorrelationId);
                        }

                        stepReasons.Observe(workflowEvent);

                        var asked = await DescribeApprovalAsync(workflowEvent, linked.Token).ConfigureAwait(false);
                        var mapping = WorkflowEventMapper.Map(
                            workflowEvent, failureText, recording.MaxPayloadLength, asked.Presentation, asked.AgentName);

                        // An unrecognized event is in the run record now
                        // (tracon.workflow.event), so the log drops to Debug: it is no
                        // longer the only trace of it.
                        if (!mapping.IsKnown && _logger.IsEnabled(LogLevel.Debug))
                        {
                            _logger.LogDebug(
                                "Unrecognized workflow event '{EventType}' was recorded in run {RunId}. " +
                                "A code workflow raised its own event, or Microsoft Agent Framework added a new event type.",
                                workflowEvent.GetType().Name,
                                execution.RunId);
                        }

                        if (mapping.Draft is not { } draft)
                        {
                            continue;
                        }

                        if (draft.Type == RunEventType.MessageDelta && !recording.RecordMessageDeltas)
                        {
                            continue;
                        }

                        // A super step that ends, or a graph that fails, ends every step in it: the notices of the cut
                        // ones go first, inside their super step.
                        IReadOnlyList<RunEventDraft> notices = workflowEvent is SuperStepCompletedEvent or WorkflowErrorEvent
                            ? stepReasons.TakeNotices()
                            : [];

                        var written = new List<RunEvent>(notices.Count + 1);
                        var stopped = false;

                        foreach (var next in notices.Append(draft))
                        {
                            // 🚨 Repeated in every loop that awaits (TRC0501): a sink called by the append must see the
                            // run's scope, and the consumer's context came back with the last yield.
                            TraconRunContext.SetCurrent(scope);

                            // The reserved path for a draft of a `tracon.` type, which the public AppendAsync refuses.
                            if (await AppendUnlessStoppedAsync(writer, next, next.Type == RunEventType.Custom, linked).ConfigureAwait(false) is not { } appended)
                            {
                                stopped = true;
                                break;
                            }

                            written.Add(appended);
                        }

                        foreach (var runEvent in written)
                        {
                            yield return PumpedEvent.FromEvent(runEvent);
                        }

                        if (stopped)
                        {
                            await CancelAsync(run, linked.Token).ConfigureAwait(false);

                            yield return PumpedEvent.FromCancellation();

                            yield break;
                        }

                        // 🚨 A graph-level error FAILS the run. Measured
                        // When it was only written to the event
                        // stream without changing the status, an executor had
                        // crashed, no output was ever produced, and the run
                        // was still recorded as "Completed" - a row that
                        // looked green in the list but had no result.
                        if (workflowEvent is WorkflowErrorEvent graphError)
                        {
                            yield return PumpedEvent.FromFailure(_errors.ToRunError(graphError, execution.RunId, loggedFailure));
                        }
                    }
                }
                finally
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }

                if (haltRequested)
                {
                    break;
                }

                // 🚨 A stream can end before the pass that takes the last input was read, with or without an answer (see
                // StreamReopenRule). Ending the run there recorded it Completed while the framework was still running it.
                //
                // 🚨 An answered request does NOT prove the orchestration still
                // has work left. Measured (2026-08-14): a Magentic orchestration
                // that hits its round limit
                // produces its own WorkflowOutputEvent and finishes; the pump
                // then reopened the stream, Microsoft Agent Framework rejected
                // the call with "the orchestration has already completed", and
                // a run that had genuinely produced its result was recorded as
                // RunFailed.
                //
                // The framework's OWN state answers the question, so no message
                // text is matched: matching the round-limit sentence would break
                // the moment MAF rewords it.
                var statusBeforeReopen = await run.GetStatusAsync(CancellationToken.None).ConfigureAwait(false);

                // 🚨 An IDLE status is not proof that nothing is left to read. Measured (2026-11-02, with
                // Microsoft Agent Framework 1.26.0 and no Tracon code at all): an enumerator that ends right
                // after the answer was sent has read nothing since, because it ended at the halt that was
                // written BEFORE the answer. The work the answer set going then runs on the framework's own
                // loop and, when it is short, is over before the status is read here, so the status is Idle.
                // The earlier rule broke out on Idle and left the output event unread in the framework's
                // channel: the run was recorded as completed with no output (1 in 1 700 runs of the
                // functional tests; a one-millisecond await between the send and this read lost 98 % of
                // them). A reopened enumerator drains that channel, so the output comes back.
                //
                // The framework reports the run ENDED instead when a step of that work failed, and the failure is then
                // what is left unread: it is drained the same way, so the run is not recorded completed.
                //
                // Idle or ended after events WERE read since the answer is the end of the work the enumerator
                // watched, so that case still stops (the Magentic case above). Pending requests and a running graph
                // reopen as before.
                if (!StreamReopenRule.ReadAgain(statusBeforeReopen, turnUnread, responded, readSinceResponse))
                {
                    break;
                }

                // One new stream per token: a loop that never wakes for it ends at the guard of the reopened stream.
                turnUnread = false;
                expectPassStart = !responded;
                reopened = true;
            }

            // A stream can end without closing its last super step (a halt, a reopened stream the guard ended).
            foreach (var notice in stepReasons.TakeNotices())
            {
                TraconRunContext.SetCurrent(scope);

                if (await AppendUnlessStoppedAsync(writer, notice, reserved: true, linked).ConfigureAwait(false) is not { } appendedNotice)
                {
                    yield return PumpedEvent.FromCancellation();

                    yield break;
                }

                yield return PumpedEvent.FromEvent(appendedNotice);
            }

            // When a request is still pending, execution is not half-done, it
            // is SUSPENDED: its state has been written to a checkpoint and it
            // resumes from exactly here once a human answer arrives. Counting
            // this as an error would wrongly mark the run as failed.
            var finalStatus = await run.GetStatusAsync(CancellationToken.None).ConfigureAwait(false);

            if (finalStatus == Microsoft.Agents.AI.Workflows.RunStatus.PendingRequests)
            {
                yield return settings.EnableCheckpointing
                    ? PumpedEvent.FromAwaiting()
                    : PumpedEvent.FromFailure(new RunError
                    {
                        Type = nameof(TraconException),
                        Message = "Workflow is waiting for a human answer, but checkpoint writing is " +
                                  "disabled, so this wait cannot be resumed. " +
                                  "Enable checkpoint writing on the server.",
                    });
            }
        }
    }

    /// <summary>Writes a draft of a pumped event.</summary>
    /// <param name="writer">The run's writer.</param>
    /// <param name="draft">The draft.</param>
    /// <param name="reserved">Whether the draft carries a <c>tracon.</c> type, which only the writer's own path accepts.</param>
    /// <param name="linked">The run's cancellation.</param>
    /// <returns>The event as written; <see langword="null"/> when the run was stopped while it was being written.</returns>
    /// <remarks>
    /// The deadline or the caller can stop the run between reading an event and writing it. That is the run stopping, as at
    /// a step boundary, not an error for the caller to catch: the exception used to leave the stream, which ended without
    /// its closing event (measured on CI, the run timeout test, one run in hundreds).
    /// </remarks>
    private static async ValueTask<RunEvent?> AppendUnlessStoppedAsync(
        RunEventWriter writer,
        RunEventDraft draft,
        bool reserved,
        CancellationTokenSource linked)
    {
        try
        {
            return reserved
                ? await writer.AppendReservedAsync(draft, linked.Token).ConfigureAwait(false)
                : await writer.AppendAsync(draft, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Finds an input request Tracon cannot carry in what an agent step of the graph produced.</summary>
    /// <remarks>A tool approval request is not one: the framework turns it into a workflow request.</remarks>
    private static InputRequestContent? UnsupportedRequestIn(WorkflowEvent workflowEvent)
        => workflowEvent switch
        {
            AgentResponseUpdateEvent { Update: { } update } => UnsupportedInputRequests.Find(update.Contents),
            AgentResponseEvent { Response: { } response } => UnsupportedInputRequests.Find(response.Messages),
            _ => null,
        };

    /// <summary>
    /// Names the agent behind a tool approval request and asks the registered
    /// <see cref="IToolApprovalPresenter"/> how to show it.
    /// </summary>
    /// <param name="workflowEvent">The event about to be recorded.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The agent and the presentation; both <see langword="null"/> for any other event. A presenter decorates and
    /// never blocks (<see cref="ToolApprovalPresenterRunner"/>), and an agent whose wrapper is not known stays unnamed.
    /// </returns>
    private async ValueTask<(string? AgentName, ToolApprovalPresentation? Presentation)> DescribeApprovalAsync(
        WorkflowEvent workflowEvent,
        CancellationToken cancellationToken)
    {
        if (workflowEvent is not RequestInfoEvent { Request: var request } ||
            !WorkflowRequestDescriptor.IsToolApproval(request) ||
            !request.TryGetDataAs<ToolApprovalRequestContent>(out var approval))
        {
            return (null, null);
        }

        // The id carries the name only as the framework rewrote it; the wrapper knows the real one.
        var agentName = WorkflowRequestDescriptor.ExecutorIdentityOf(request.PortInfo.PortId) is { } identity
            ? _agentCache?.NameOf(identity)
            : null;

        if (_services.ApprovalPresenterRunner is null)
        {
            return (agentName, null);
        }

        var presentations = await _services.ApprovalPresenterRunner
            .ResolveAllAsync([approval], _services.TenantContext.TenantId, agentName, cancellationToken)
            .ConfigureAwait(false);

        return (agentName, presentations.GetValueOrDefault(approval.RequestId));
    }

    /// <summary>
    /// Sends the answer we hold for a pending request, if any.
    /// </summary>
    /// <returns>
    /// Whether the answer was sent, and whether a conversion error occurred while sending it.
    /// </returns>
    /// <remarks>
    /// A conversion error (wrong type, missing field) <strong>ends the
    /// run</strong>. Swallowing it and going back to waiting would make the
    /// user resend the same answer over and over with no way to see why it
    /// does not progress.
    /// </remarks>
    private static async ValueTask<ResponseDelivery> TryRespondAsync(
        StreamingRun run,
        ExternalRequest request,
        Dictionary<string, WorkflowAnswer> answers,
        HashSet<string> delivered)
    {
        if (!answers.TryGetValue(request.RequestId, out var answer) || !delivered.Add(request.RequestId))
        {
            return default;
        }

        ExternalResponse response;

        try
        {
            response = WorkflowResponseFactory.Create(request, answer);
        }
        catch (TraconException exception)
        {
            return new ResponseDelivery(false, new RunError
            {
                Type = nameof(TraconException),
                Message = exception.Message,
            });
        }

        await run.SendResponseAsync(response).ConfigureAwait(false);

        return new ResponseDelivery(true, null);
    }

    /// <summary>
    /// Records that this run handed its answer to the workflow, so the same answer is not
    /// given again for a run that goes on to fail.
    /// </summary>
    /// <param name="execution">The run that delivered the answer.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// Best-effort, like every write of the run's own record: a failure is logged and the run
    /// goes on. A lost write leaves the record <see cref="WorkflowResponseStatus.Accepted"/>, and
    /// the same answer can then start the work again if this run fails - at least once, the
    /// guarantee a resume already gives; a tool approval is not started again once its run started
    /// answering. A run with no record (a caller of the runner that skipped the HTTP layer) changes
    /// nothing. A recovery continuation has no record of its own: the record is the one of the run
    /// it continues, and it is written first, so a failed write of the continuation's own id does
    /// not cost it.
    /// </remarks>
    private async ValueTask RecordDeliveryAsync(WorkflowExecution execution)
    {
        if (_responses is null || execution.AnsweredRequest is null)
        {
            return;
        }

        // Only a recovery writes a continuation link on the row of an answer: the answer gate opens its rows without one.
        if (execution.RowMayBeOpen)
        {
            try
            {
                if (await ReadFirstRunOfChainAsync(execution.RunId).ConfigureAwait(false) is { } answered)
                {
                    await _responses.MarkDeliveredAsync(answered, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
            {
                LogDeliveryNotRecorded(exception, execution.RunId);
            }
        }

        try
        {
            await _responses.MarkDeliveredAsync(execution.RunId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            LogDeliveryNotRecorded(exception, execution.RunId);
        }
    }

    /// <summary>The run a continuation chain started from; <see langword="null"/> when the run continues none.</summary>
    /// <remarks>The link names its run even when that run's row was removed, so the walk ends on it.</remarks>
    private async ValueTask<Guid?> ReadFirstRunOfChainAsync(Guid runId)
    {
        var seen = new HashSet<Guid> { runId };
        Guid? first = null;
        var run = await _services.RunStore.GetRunAsync(runId, CancellationToken.None).ConfigureAwait(false);

        while (run?.ContinuedFromRunId is { } continued &&
               seen.Count < WorkflowContinuationChain.MaxLength &&
               seen.Add(continued))
        {
            first = continued;
            run = await _services.RunStore.GetRunAsync(continued, CancellationToken.None).ConfigureAwait(false);
        }

        return first;
    }

    private void LogDeliveryNotRecorded(Exception exception, Guid runId)
        => _logger.LogWarning(
            exception,
            "Workflow run {RunId} delivered its answer, but the delivery could not be recorded. The run " +
            "continues; if it fails, the same answer can start the work again unless it decided a tool call.",
            runId);
}
