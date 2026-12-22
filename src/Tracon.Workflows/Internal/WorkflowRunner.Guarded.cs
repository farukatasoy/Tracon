using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.Logging;

namespace Tracon;

// Drives one workflow execution end to end under its slots, deadline and run scope.
internal sealed partial class WorkflowRunner
{
    private async IAsyncEnumerable<RunEvent> RunGuardedAsync(
        WorkflowExecution execution,
        TraconWorkflowOptions settings,
        RunDeadline deadline,
        CancellationTokenSource linked)
    {
        // A run id the caller did not choose was made for this run a moment ago (a start, a resume and a response
        // all make one when the request names none), so no earlier attempt wrote an event under it and the writer
        // does not ask the store where one stopped.
        var writer = _services.CreateWriter(execution.RunId, _logger, runIdIsNew: !execution.RowMayBeOpen);

        // 🚨 The root span is started IN THE BODY OF THIS METHOD. Activity.Current
        // is an AsyncLocal, and an assignment made inside a helper method does not
        // flow back to the caller; if the span were started there, the spans of the
        // agents would be siblings of the root span instead of its children
        var activity = ActivitySource.StartActivity(TraconDiagnostics.RunActivityName, ActivityKind.Internal);

        // Read BEFORE the scope is built. The scope promises the same
        // user and labels the run record carries (AgentRunScope.UserId/Labels),
        // and every node and tool of the root reads them from it; built first,
        // it carried neither. The read writes no AsyncLocal.
        var ambientAttribution = RunAttributionReader.Read(
            _services.AttributionContext,
            (message, exception) => _logger.LogWarning(
                exception,
                "{Message} Workflow run {RunId} continues and is recorded with no user and no labels.",
                message,
                execution.RunId));

        // The labels the caller named for this run win over the ambient ones (WorkflowRunRequest.Labels); the user is
        // always the ambient one.
        var attribution = (ambientAttribution.UserId, Labels: execution.Labels ?? ambientAttribution.Labels);

        // A resume or an answer whose caller names no labels continues the labels of the run it continues, the same rule
        // the queue and the answer gate apply, so a streamed resume and a queued one leave the same row.
        if (attribution.Labels is null && execution.SourceRunId is { } sourceRunId)
        {
            attribution = (attribution.UserId, await ReadSourceLabelsAsync(sourceRunId, execution.RunId, linked.Token).ConfigureAwait(false));
        }

        // The definition is read ONCE, here, BEFORE the row opens. The row stamps the
        // version it was compiled from (runs.agent_version), and the graph, the parameter schema
        // and the run timeout below all come from this same read - a stamp and a graph taken from
        // two reads could name two versions of a workflow being edited. A failure of the read is
        // held, not thrown: the row must open first so the run id the endpoint announced points at
        // a run, and the failure is raised inside the setup block below, which closes it.
        WorkflowCatalog.FoundWorkflow? found = null;
        ExceptionDispatchInfo? lookupFailure = null;

        try
        {
            found = await _catalog.FindAsync(execution.WorkflowName, execution.DefinitionVersion, linked.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            lookupFailure = ExceptionDispatchInfo.Capture(exception);
        }

        // How long a request this run publishes may wait. Taken from the SAME read as the
        // graph, so a run compiled from a version carries that version's limit; the row it writes
        // freezes the time, and an edit made while the run waits does not move it.
        var requestTimeout = found?.Code?.RequestTimeout ?? found?.Definition?.RequestTimeout;

        // The ceiling is the logical run's. A run that continues an earlier one (a person's answer, an
        // operator's resume, a recovery) starts from what the chain already spent. Read before the budget is
        // built and held like the definition's read: the row must open first, and a chain that cannot be read
        // fails the run in the setup block below, not with a budget of zero.
        var carryOver = BudgetCarryOver.None;
        Guid? continues = null;
        ExceptionDispatchInfo? lineageFailure = null;

        try
        {
            (carryOver, continues) = await ReadContinuationAsync(execution, linked.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, linked.Token))
        {
            lineageFailure = ExceptionDispatchInfo.Capture(exception);
        }
        catch (OperationCanceledException)
        {
            // Stopped before the row opened: the run opens, then closes Canceled in the setup block below.
        }

        var budget = _traconOptions.Value.AgentGraph.CreateBudget(_services.TimeProvider, carryOver);

        // The workflow names the counter its steps add to. An agent step is a child
        // run of this root and writes its own tokens and cost when it ends, even one that a
        // step left running in the background past the workflow's last event.
        budget.Account = new TreeAccount(_services.TenantContext.TenantId, execution.WorkflowName, attribution.UserId, _services.QuotaEnforcer);

        var workflowSession = new WorkflowSessionAnchor();

        var scope = new AgentRunScope
        {
            RunId = execution.RunId,
            RootRunId = execution.RunId,
            Depth = 0,
            AgentName = execution.WorkflowName,
            TenantId = _services.TenantContext.TenantId,
            SessionId = execution.SessionId,

            // A workflow's session id never gets a sessions record: its anchor is this run's row. Every step and sub-agent
            // below carries the same anchor, which is marked below once the row is in the store.
            WorkflowSession = workflowSession,
            UserId = attribution.UserId,
            Labels = attribution.Labels,
            Budget = budget,
            Writer = writer,

            // The handoff count of this run, from the SAME read of the definition the graph is
            // compiled from. The scope is the run's own object, so every step adds to one counter; a resume
            // or an answer is a new run and builds its own.
            Handoffs = found?.Definition is { Kind: WorkflowKind.Handoff } handoffDefinition
                ? HandoffLimit.For(handoffDefinition)
                : null,

            // What the function nodes of this workflow report beyond tokens adds up
            // here; the agent steps below keep their own (a tool's measurement) and
            // reach the same budget.
            NonTokenCost = new NonTokenCostAccumulator(_traconOptions.Value.Pricing.Currency, budget),
        };

        if (activity is not null)
        {
            activity.SetTag(TraconDiagnostics.Tags.RunId, execution.RunId);
            activity.SetTag(TraconDiagnostics.Tags.AgentName, execution.WorkflowName);
            activity.SetTag(TraconDiagnostics.Tags.TenantId, scope.TenantId);
            activity.SetTag(TraconDiagnostics.Tags.SessionId, execution.SessionId);
            activity.SetTag(TraconDiagnostics.Tags.Streaming, true);
            _services.TraceCollector?.BeginRun(activity.TraceId.ToString(), activity.SpanId.ToString());
        }

        TraconRunContext.SetCurrent(scope);

        // A read, not a reservation. The slot is taken after setup; if one is free now the row opens
        // Running as it always did, and a race with another run only shows a run as Queued (or Running) for
        // a moment longer than it was.
        //
        // The tenant is read ONCE, here: the ambient tenant is an AsyncLocal, and this iterator resumes on
        // whatever flow its consumer moves it with, so a later read could name another tenant's slot.
        var tenantId = _services.TenantContext.TenantId;
        var opensQueued = _concurrency.IsFull || _tenantSlots?.IsFull(tenantId) == true;

        var startInfo = new RunStartInfo
        {
            RunId = execution.RunId,
            AgentName = execution.WorkflowName,
            Kind = RunKind.Workflow,
            WorkflowName = execution.WorkflowName,
            StartedAt = _services.TimeProvider.GetUtcNow(),
            TenantId = scope.TenantId,

            // A workflow is ONE run for quota purposes, so it is one
            // run for attribution too: the whole workflow belongs to whoever
            // started it. The agent steps underneath resolve the same
            // ambient attribution independently and record it on their own
            // child rows.
            //
            // 🚨 Read through RunAttributionReader, NOT straight off the
            // interface: a consumer implementation can throw, and an
            // over-long user id would fail the insert on SQL Server
            // (user_id is nvarchar(200)) and silently disable the writer for
            // the whole workflow. The agent path shares this reader.
            UserId = attribution.UserId,
            Labels = attribution.Labels,
            SessionId = execution.SessionId,
            IsStreaming = true,

            // The version the run is compiled from. A workflow defined in code has no
            // versions, and a run whose definition could not be read stamps none.
            AgentVersion = found?.Definition?.Version,

            // A resume points back at the run it resumes, so the chain a later continuation reads
            // its budget back along is whole. Null when the row was opened with a link already.
            ContinuedFromRunId = continues,

            // A run that would wait for a slot is Queued while it waits and Running once it has
            // one, so what the list shows is what the run is doing.
            Status = opensQueued ? RunStatus.Queued : RunStatus.Running,
        };

        var startedAt = _services.TimeProvider.GetTimestamp();
        var status = RunStatus.Completed;
        RunError? error = null;

        // 🚨 The run row is OPEN from writer.StartAsync below until
        // CompleteAsync, and this method is an async iterator: every
        // line between those two only runs WHILE SOMEBODY IS STILL
        // ENUMERATING. A consumer that breaks out of `await foreach`, or an
        // exception unwinding through a `yield return`, disposes the
        // enumerator and resumes the body only to run its `finally` blocks.
        // Without this one the run was simply left at Running: measured
        // 2026-09-20 on windows-latest, where the sibling race
        // `Cancellation_requested_inside_a_function_node_still_records_Canceled`
        // went red on two tag runs while passing 40/40 locally.
        //
        // RunReconciliationService would eventually claim the orphan, but it
        // closes orphans as Failed - a run the caller walked away from would
        // be reported, minutes later, as a failure that never happened.
        var closed = false;
        var holdsSlot = false;
        IDisposable? tenantSlot = null;

        try
        {
            // The row opens INSIDE the try. A stop that arrives while the row is being opened (the caller leaves,
            // an operator cancels, the deadline passes) ends the write with a cancellation after the store took
            // the row and before the first event; outside the try that left a row at Running and a span open
            // with nothing to close them, and the closing write below only ran for a run that got further.
            var stoppedBeforeStart = false;
            RunEvent? started = null;

            try
            {
                started = await writer.StartAsync(
                    startInfo,

                    // Workflow runs start with a structured input, not a single user
                    // message; the eval case promotion covers only agent
                    // runs.
                    query: null,
                    linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                stoppedBeforeStart = true;
            }

            // The row anchors the workflow's session: what a step keeps under the session id (conversation memory, the
            // session workspace) is found again through it by session delete and retention. Only a row the store took
            // anchors it; a failed write leaves the run going and the steps keeping nothing under the id.
            if (writer.StartAnswered)
            {
                workflowSession.MarkWritten();
            }

            // 🚨 The row was cancelled before this start (the job was cancelled on an instance that does not hold the run, after
            // a worker took it): the store left it cancelled, and the graph must not start. The end is the canceller's, so the
            // writer stores no closing event and tells no sink; the stream still gets its end.
            if (writer.StartRefused)
            {
                var refusedEvent = await CompleteAsync(execution, scope, writer, RunStatus.Canceled, error: null, activity, startedAt, requestTimeout)
                    .ConfigureAwait(false);

                closed = true;

                yield return refusedEvent;
                yield break;
            }

            // 🚨 A stop that came before the row opened (the caller, an operator's cancel, the deadline while the run's
            // reads ran) does not escape as an exception: the stream read it as a failure and closed a row that an
            // endpoint opened ahead of the run as Failed, while this runner told the sinks and the webhooks Canceled. The
            // run is closed here, Canceled with the deadline named when it was the deadline, and its closing event is
            // the stream's last, like any other end. A row opened ahead of the run is closed where it is, never opened
            // again: no start is written for it.
            if (stoppedBeforeStart)
            {
                // A run id the caller gave may name a row opened ahead of the run, or no row at all (the run endpoint names
                // the id and opens nothing). Only a row that is there is adopted: adopting none would send the close to a
                // store that has no such run, count a lost record that never existed and wait out a retry pause.
                if (execution.RowMayBeOpen && !writer.RowSent)
                {
                    try
                    {
                        if (await _services.RunStore.GetRunAsync(execution.RunId, CancellationToken.None).ConfigureAwait(false) is not null)
                        {
                            await writer.AdoptAsync(startInfo.TenantId, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(
                            exception,
                            "Workflow run {RunId} was stopped before it started and its row could not be read; its close may not reach the store.",
                            execution.RunId);
                    }
                }

                var stoppedEvent = await CompleteAsync(execution, scope, writer, RunStatus.Canceled, StopReason(deadline), activity, startedAt, requestTimeout)
                    .ConfigureAwait(false);

                closed = true;

                yield return stoppedEvent;
                yield break;
            }

            // 🚨 A Queued row is closed by reconciliation only when it has a heartbeat (IRunStore
            // .ClaimOrphanedRunsAsync): the job queue owns every other Queued row. This one is owned by this
            // process, so it says so now and does not wait for the first heartbeat cycle; a process that stopped
            // in between would leave the row Queued for good.
            //
            // Only while run reconciliation is on: with it off nothing writes a heartbeat and nothing reads one, and a
            // host that turned it off does not get a write it never asked for. A runner built with no options (by hand)
            // writes it.
            if (opensQueued && (_services.Reconciliation?.Enabled ?? true))
            {
                await writer.TouchHeartbeatAsync(CancellationToken.None).ConfigureAwait(false);
            }

            yield return FirstEvent(execution, started);

            // A run that answers a request names, in its own history, the run and
            // the request it answers - the only link back, since the answer starts a new row
            // Written on None like the closing event: the link must not be lost to a
            // stop that comes before the graph does anything.
            if (execution.AnsweredRequest is { } answered)
            {
                yield return await writer.AppendAsync(
                        new RunEventDraft(RunEventType.WorkflowResponseApplied)
                        {
                            Text = answered.RequestId,
                            Payload = WorkflowResponseLink.Write(answered.SourceRunId, answered.RequestId),
                        },
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }

            // Graph setup is tried separately: an error here (agent not found,
            // invalid definition) is one the user can fix, and it must not leave
            // the run open.
            //
            // Set up BEFORE the slot wait, not after it. The definition
            // carries its own run timeout, and the deadline counts the slot wait;
            // read after the wait, a workflow allowed an hour timed out in the
            // queue on the installation's ten minutes. Setup spends no model call,
            // so it needs no slot.
            Workflow? workflow = null;
            IReadOnlyList<RunEvent> guardEvents = [];

            try
            {
                lookupFailure?.Throw();
                lineageFailure?.Throw();

                var resolved = found
                    ?? throw new TraconException(
                        $"There is no workflow named '{execution.WorkflowName}'.");

                var graph = await _catalog.CompileAsync(resolved, linked.Token).ConfigureAwait(false);

                await ApplyRunTimeoutAsync(execution, resolved, settings, deadline).ConfigureAwait(false);

                // Values are checked against the schema of the SAME
                // definition the graph was built from, before any model
                // call. A failure here closes the run like a graph-setup
                // failure: the caller can fix it and nothing was spent.
                var binding = await _binder.BindAsync(execution, resolved, scope, linked.Token)
                    .ConfigureAwait(false);

                // A value a content guard blocked ends the run here, before any step; what the guards decided stays.
                guardEvents = binding.Events;
                binding.Refusal?.Throw();
                scope = binding.Scope;

                workflow = graph;
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                // Stopped during setup: closed below like any other stop, with its reason.
                status = RunStatus.Canceled;
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, linked.Token))
            {
                status = RunStatus.Failed;
                error = _errors.ToRunError(exception, execution.RunId);
            }

            // What the content guards decided about the run's parameter values is part of the run's history; a
            // client that follows the stream reads it there.
            foreach (var guardEvent in guardEvents)
            {
                yield return guardEvent;
            }

            // The wait for a concurrency slot belongs to the run: the deadline
            // already counts it, so a run that times out here closes like any
            // other timed-out run — Canceled, naming the setting.
            //
            // The tenant's slot comes FIRST, the shared one second, and they are given back
            // the other way round. A run held back by its tenant's limit then waits holding no shared
            // slot, so it delays nobody else; taken the other way round it would sit on a shared slot
            // that another tenant's run could use. Both are released in the finally below.
            if (workflow is not null)
            {
                try
                {
                    if (_tenantSlots is not null)
                    {
                        tenantSlot = await _tenantSlots.AcquireAsync(tenantId, linked.Token).ConfigureAwait(false);
                    }

                    await _concurrency.AcquireAsync(linked.Token).ConfigureAwait(false);
                    holdsSlot = true;
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    status = RunStatus.Canceled;
                }
            }

            // The run has what it waited for: a row opened Queued becomes Running now, on the token that
            // cannot be canceled, because the wait is over and the next write is the run's own. A row closed while the
            // run waited (its job was cancelled on another instance, which does not hold the run) stays closed, and
            // the graph does not start: the run ends Canceled like one stopped in the wait.
            var rowClosed = false;

            if (workflow is not null && holdsSlot && opensQueued
                && !await writer.PromoteAsync(startInfo with { Status = RunStatus.Running }, CancellationToken.None)
                    .ConfigureAwait(false))
            {
                rowClosed = true;
                status = RunStatus.Canceled;
            }

            if (workflow is not null && holdsSlot && !rowClosed)
            {
                await foreach (var produced in PumpAsync(
                                       workflow,
                                       execution,
                                       settings,
                                       scope,
                                       writer,
                                       _services.Recording,
                                       linked,
                                       activity)
                                   .ConfigureAwait(false))
                {
                    if (produced.Failure is { } failure)
                    {
                        status = RunStatus.Failed;
                        error = failure;
                        continue;
                    }

                    if (produced.Canceled)
                    {
                        status = RunStatus.Canceled;
                        continue;
                    }

                    if (produced.Awaiting)
                    {
                        status = RunStatus.AwaitingInput;
                        continue;
                    }

                    yield return produced.Event!;
                }

                // 🚨 MAF ends the stream QUIETLY when the token is canceled: no
                // OperationCanceledException reaches the pump, MoveNextAsync simply
                // returns false. Measured on a real sequential graph (2026-08-18):
                // the caller cancels, the graph stops after the
                // running step, and without this line the run was recorded as
                // Completed with error: null — the caller was told the opposite of
                // what happened. A silent stop is a CANCELLATION, not a completion.
                //
                // Only a would-be Completed run is rewritten: a run that already
                // failed keeps its error, and one waiting for a human answer keeps
                // AwaitingInput, because that state is a legitimate pause rather
                // than an outcome.
                if (linked.IsCancellationRequested && status == RunStatus.Completed)
                {
                    status = RunStatus.Canceled;
                }
            }

            // 🚨 The deadline is the one stop nobody asked for, so it is the one
            // that has to name itself. A caller who cancels already knows why
            // and gets no reason; a run that ran past its run timeout gets the
            // setting's name, on every path that ends it - setup, the slot wait,
            // the graph. Only the timeout source is consulted, never the linked
            // one: the linked source is also tripped by the caller and by
            // POST /api/runs/{id}/cancel, and blaming the deadline for those
            // would put a wrong reason on a correct stop.
            if (status == RunStatus.Canceled && error is null)
            {
                error = StopReason(deadline);
            }

            var closingEvent = await CompleteAsync(execution, scope, writer, status, error, activity, startedAt, requestTimeout)
                .ConfigureAwait(false);

            closed = true;

            // The client must also see the closing event: if the stream cuts off
            // before saying "done", the client cannot tell a dropped connection
            // from a finished job. It is the event the writer numbered, cut and
            // stamped for the store and the sinks, not a copy built here: a copy
            // read the count after the close had taken its number, and missed the
            // cut of the text and the payload.
            yield return closingEvent;
        }
        finally
        {
            if (holdsSlot)
            {
                _concurrency.Release();
            }

            tenantSlot?.Dispose();

            // Reached only when the body did not close the run itself. The
            // status is Canceled rather than Failed because nothing failed:
            // either the caller cancelled, or it stopped reading, and both
            // are "somebody stopped this". CompleteAsync passes
            // CancellationToken.None all the way down, so the closing write
            // still lands on an already-cancelled token.
            if (!closed)
            {
                await CompleteAsync(execution, scope, writer, RunStatus.Canceled, error ?? StopReason(deadline), activity, startedAt, requestTimeout)
                    .ConfigureAwait(false);
            }
        }
    }
}
