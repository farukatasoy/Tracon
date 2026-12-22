using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// WorkflowEndpoints: helper responses and SSE event/follow streams.
internal static partial class WorkflowEndpoints
{
    /// <summary>
    /// The <c>202</c> of a queued run: the run id, the job id and the two addresses. A repeated
    /// answer that follows a run gets the one its first answer got.
    /// </summary>
    private static Accepted<AcceptedRunResponse> Accepted(Guid runId, Guid jobId, string prefix, HttpContext httpContext)
    {
        // RFC 7240 treats the preference as advisory: a 202 says it was applied.
        RespondAsyncPreference.MarkApplied(httpContext);

        var location = $"{prefix}/api/runs/{runId}";

        return TypedResults.Accepted(location, new AcceptedRunResponse
        {
            RunId = runId,
            JobId = jobId,
            Location = location,
            EventsLocation = $"{location}/events",
        });
    }

    private static WorkflowDescriptor Describe(WorkflowDefinition definition)
        => new()
        {
            Name = definition.Name,
            DisplayName = definition.DisplayName,
            Description = definition.Description,
            Origin = AgentDefinitionOrigin.Database,
            Kind = definition.Kind,
            AgentNames = definition.AgentNames,
            Nodes = definition.Nodes,
            Parameters = definition.Parameters,
            ResponseMode = definition.ResponseMode,
            RequestTimeout = definition.RequestTimeout,
            Version = definition.Version,
            UpdatedAt = definition.UpdatedAt,
        };

    private static ProblemHttpResult NotRegistered()
        => TypedResults.Problem(
            title: "Workflow engine not registered",
            detail: "Workflows are not enabled on this server.",
            statusCode: StatusCodes.Status501NotImplemented);

    private static ProblemHttpResult NotFound(string name)
        => TypedResults.Problem(
            title: "Workflow not found",
            detail: $"There is no workflow named '{name}'.",
            statusCode: StatusCodes.Status404NotFound);

    /// <summary>
    /// Asks the gate about a workflow run, once its tenant is settled.
    /// </summary>
    /// <remarks>
    /// A run that is missing or belongs to another tenant is deliberately
    /// left ALONE here: the runner already answers it with the same "there is
    /// no run with id" body it always did, and short-circuiting it here would
    /// change that answer for an installation with no handler registered. The
    /// gate is only asked about a run this tenant really has, which is also why
    /// another tenant's identity never reaches a consumer's handler.
    /// </remarks>
    private static async ValueTask<ProblemHttpResult?> AuthorizeWorkflowRunAsync(
        Guid runId,
        IRunStore runs,
        ITenantContext tenants,
        IRunAuthorizationHandler? runAuthorizationHandler,
        IRunAttributionContext? attributionContext,
        RunAccess access,
        ProblemHttpResult denied,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (runAuthorizationHandler is null)
        {
            return null;
        }

        if (await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false) is not { } record ||
            !string.Equals(record.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return null;
        }

        return await RunAuthorizationGate
            .CheckRunResourceAsync(
                runAuthorizationHandler, tenants, runId, record.AgentName, record.SessionId,
                attributionContext, access, denied, httpContext, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The response a denied run START gets: 403, like every other run-starting surface.</summary>
    private static ProblemHttpResult NotAuthorized()
        => TypedResults.Problem(
            title: "Run not authorized",
            detail: "This run is not authorized.",
            statusCode: StatusCodes.Status403Forbidden);

    private static ProblemHttpResult RunNotFound(Guid runId)
        => TypedResults.Problem(
            title: "Run not found",
            detail: $"There is no run with id '{runId}'.",
            statusCode: StatusCodes.Status404NotFound);

    /// <summary>
    /// Writes workflow events as SSE.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Written as a separate <see cref="IResult"/> because the status code
    /// cannot be changed after the stream has started; an <c>event: error</c>
    /// frame is sent on failure. The same pattern is also used for agent trial runs.
    /// </para>
    /// <para>
    /// A run whose row the endpoint opened itself (<paramref name="preOpened"/>: every answer's run,
    /// opened before its record so the record never names a missing run) is closed here when the
    /// engine never took it over - it failed before its first event, or the client went away
    /// first. Left open, the row would read as a run in flight and lock a single-answer request:
    /// a repeated answer follows a running run and never starts again.
    /// </para>
    /// </remarks>
    /// <param name="events">The engine's events.</param>
    /// <param name="runId">The run the stream announces.</param>
    /// <param name="preOpened">Closes the row the endpoint opened and tells the sinks; <see langword="null"/> when the engine opens it.</param>
    /// <param name="tenantId">The tenant of a pre-opened row.</param>
    private sealed class WorkflowEventStream(
        IAsyncEnumerable<RunEvent> events,
        Guid runId,
        RunClosure? preOpened = null,
        string? tenantId = null) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);

            var cancellationToken = httpContext.RequestAborted;
            var engineStarted = false;
            RunError? unstarted = null;

            try
            {
                await StreamAsync(httpContext, () => engineStarted = true, error => unstarted = error, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (preOpened is not null && !engineStarted)
                {
                    // Best effort, like every other close of a row the endpoint opened: a store error here used to escape
                    // after the headers were sent, and the response ended in an exception for work that had already been
                    // refused. The row stays as it was opened; the gate closes a queued row whose job is over when the
                    // answer comes again (WorkflowResponseGate).
                    try
                    {
                        await preOpened.CloseAsync(
                            new RunClosureRequest
                            {
                                RunId = runId,
                                TenantId = tenantId,
                                Status = unstarted is null ? RunStatus.Canceled : RunStatus.Failed,
                                Error = unstarted ?? new RunError
                                {
                                    Type = nameof(OperationCanceledException),
                                    Message = "The connection closed before the run started.",
                                },
                            },
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
                    {
                        httpContext.RequestServices
                            .GetRequiredService<ILoggerFactory>()
                            .CreateLogger("Tracon.WorkflowEndpoints")
                            .LogWarning(
                                exception,
                                "Run {RunId}, opened for a streamed answer that never started, could not be closed.",
                                runId);
                    }
                }
            }
        }

        private async Task StreamAsync(
            HttpContext httpContext,
            Action started,
            Action<RunError> failedBeforeStart,
            CancellationToken cancellationToken)
        {
            var writer = await SseWriter.StartAsync(httpContext.Response, cancellationToken).ConfigureAwait(false);
            // Stops the writer's keep-alive loop before the response ends.
            await using var writerScope = writer.ConfigureAwait(false);
            long sequence = 0;
            var startedSeen = false;
            var parameterBlocked = false;
            string? failureText = null;

            try
            {
                await writer.WriteEventAsync(
                    sequence++,
                    "run",
                    JsonSerializer.Serialize(new WorkflowRunAccepted(runId), JsonOptions),
                    cancellationToken).ConfigureAwait(false);

                await foreach (var runEvent in events.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    // The engine yields its first event only after it opened the run's row, or,
                    // for a run stopped before that, after it closed the row itself; from here on
                    // the engine closes the row, whatever happens.
                    if (!startedSeen)
                    {
                        startedSeen = true;
                        started();
                    }

                    // Only the workflow run's own parameter values are read on its own row: a step's content block is
                    // written on the step's run.
                    parameterBlocked |= runEvent.Type == RunEventType.ContentBlocked && runEvent.RunId == runId;

                    if (runEvent.Type == RunEventType.RunFailed && runEvent.RunId == runId)
                    {
                        failureText = runEvent.Text;
                    }

                    await writer.WriteEventAsync(
                        sequence++,
                        "event",
                        JsonSerializer.Serialize(runEvent, JsonOptions),
                        cancellationToken).ConfigureAwait(false);
                }

                // A run a content guard refused before its first step ends the stream as a blocked agent run does.
                if (parameterBlocked && failureText is not null)
                {
                    await writer.WriteEventAsync(
                        sequence,
                        "error",
                        JsonSerializer.Serialize(
                            new WorkflowRunFailed(TraconContentBlockedException.ContentBlockedErrorType, failureText),
                            JsonOptions),
                        cancellationToken).ConfigureAwait(false);

                    return;
                }

                await writer.WriteEventAsync(
                    sequence,
                    "done",
                    JsonSerializer.Serialize(new WorkflowRunCompleted(runId), JsonOptions),
                    cancellationToken).ConfigureAwait(false);
            }
            // 🚨 `when (httpContext.RequestAborted.IsCancellationRequested)`,
            // not a bare catch. HttpClient reports its own request timeout as a
            // TaskCanceledException, so a provider that never answers raises one
            // while the client is still connected and waiting; a bare catch
            // ended the response as if the CLIENT had gone away, and the caller
            // saw a clean, empty success.
            catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
            {
                // The client disconnected. There is no one left to write to.
            }
            catch (Exception ex)
            {
                // Missed here: the SSE headers (200,
                // text/event-stream) have ALREADY been sent. The old filter caught
                // only TraconException, InvalidOperationException and
                // HttpRequestException, so anything else — the runner's own
                // OperationCanceledException when RunTimeout fired during the slot
                // wait, a consumer runner's exception, a store fault — closed the
                // connection with no 'error' frame, and the client could not tell
                // it from a dropped connection. Every exception becomes a frame.
                //
                // Only TraconException's own message is ours; SafeErrorText keeps
                // a foreign one (an HttpRequestException can carry a host:port) out.
                var correlationId = SafeErrorText.NewCorrelationId();

                httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Tracon.WorkflowEndpoints")
                    .LogError(ex, "Streaming workflow run {RunId} failed. (ref: {CorrelationId})", runId, correlationId);

                if (!startedSeen)
                {
                    failedBeforeStart(ClosingRunError.From(ex, correlationId));
                }

                await writer.WriteEventAsync(
                    sequence,
                    "error",
                    JsonSerializer.Serialize(
                        new WorkflowRunFailed(SafeErrorText.CodeOf(ex), SafeErrorText.ForPersistence(ex, correlationId)),
                        JsonOptions),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }

        private sealed record WorkflowRunAccepted(Guid RunId);

        private sealed record WorkflowRunCompleted(Guid RunId);

        private sealed record WorkflowRunFailed(string Type, string Message);
    }

    /// <summary>
    /// Writes, as SSE, the work an identical earlier answer started: the frames of
    /// <see cref="WorkflowEventStream"/> (<c>run</c>, <c>event</c>…, then <c>done</c> or
    /// <c>error</c>), read from the stored runs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The follower does not own the work: when its connection drops, only this read stops, and the
    /// run goes on for the connection (or the job) that started it.
    /// </para>
    /// <para>
    /// <strong>It follows the work, not one run.</strong> A queued answer interrupted by a restart
    /// continues under a new run (its recovery chain). When the followed run ends, a continuation of
    /// it is followed next, announced with its own <c>run</c> frame; while the answer's queue job is
    /// not finished and no continuation exists yet, the stream waits for one.
    /// </para>
    /// <para>
    /// <strong>It never reports a missing run as success.</strong> A run whose row is gone, and work
    /// that ended without a single stored event (it never started), end with an <c>error</c> frame,
    /// not <c>done</c>. A run whose parameter values a content guard refused ends with the same
    /// <c>error</c> frame as the live stream.
    /// </para>
    /// <para>
    /// The stored events are the run's history and match the live stream with two measured
    /// differences. The stored <see cref="RunEventType.RunStarted"/> carries neither the workflow
    /// name nor the session; this stream fills them from the run, as the live stream writes them.
    /// The closing event keeps its stored sequence number, where the live stream numbers it one
    /// past. Events the engine writes beside the graph's (a function node's tool record, a quota
    /// notice) are stored only, so a follower can see more than the live client did.
    /// </para>
    /// </remarks>
    /// <param name="startRunId">The run to follow first: the last run of the answer's chain.</param>
    /// <param name="headRunId">The run the answer started; its queue job, if any, carries this id.</param>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="runs">The run store.</param>
    /// <param name="jobs">The job store.</param>
    /// <param name="pollInterval">How often new events are read.</param>
    private sealed class WorkflowFollowStream(
        Guid startRunId,
        Guid headRunId,
        string tenantId,
        IRunStore runs,
        IJobStore jobs,
        TimeSpan pollInterval) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);

            var cancellationToken = httpContext.RequestAborted;
            var timeProvider = httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var writer = await SseWriter.StartAsync(httpContext.Response, cancellationToken).ConfigureAwait(false);
            await using var writerScope = writer.ConfigureAwait(false);
            long sequence = 0;
            var current = startRunId;
            var readAny = false;

            // The first stored event of `current` that was not written yet. A run the job runs again under the same id
            // continues its own sequence, so it is read on from here and not from the start.
            long nextStored = 0;

            // As the live stream does, a run whose parameter values a content guard refused ends with an error frame. Such
            // a run stops before its graph: it holds a block and no graph event. A block beside graph events is a function
            // node's own model call, which the live stream does not report.
            var graphStarted = false;
            var blocked = false;
            string? failureText = null;

            try
            {
                await writer.WriteEventAsync(
                    sequence++,
                    "run",
                    JsonSerializer.Serialize(new FollowedRun(current), JsonOptions),
                    cancellationToken).ConfigureAwait(false);

                while (true)
                {
                    var readUpTo = nextStored;

                    await foreach (var (stored, run) in RunEventTail
                                       .ReadAsync(
                                           runs,
                                           current,
                                           next: nextStored,
                                           pollInterval,
                                           timeProvider,
                                           token => new ValueTask(writer.WriteKeepAliveAsync("waiting", token)),
                                           cancellationToken)
                                       .ConfigureAwait(false))
                    {
                        // A run that was closed before any process started it holds one event, the closing one the closer
                        // wrote; that is not a run that started, and it still ends the stream with an error, not "done".
                        readAny |= !RunClosure.IsClosingEvent(stored.Type);
                        nextStored = stored.Sequence + 1;

                        // Every run, and every attempt of one, begins with this event.
                        if (stored.Type == RunEventType.RunStarted)
                        {
                            (graphStarted, blocked, failureText) = (false, false, null);
                        }

                        graphStarted |= stored.Type is RunEventType.WorkflowStarted or RunEventType.SuperStepStarted
                            or RunEventType.ExecutorInvoked or RunEventType.ExecutorFailed;
                        blocked |= stored.Type == RunEventType.ContentBlocked;

                        if (stored.Type == RunEventType.RunFailed)
                        {
                            failureText = stored.Text;
                        }

                        var runEvent = stored.Type == RunEventType.RunStarted && run is not null
                            ? stored with { Text = run.WorkflowName ?? run.AgentName, Payload = run.SessionId }
                            : stored;

                        await writer.WriteEventAsync(
                            sequence++,
                            "event",
                            JsonSerializer.Serialize(runEvent, JsonOptions),
                            cancellationToken).ConfigureAwait(false);
                    }

                    if (await runs.GetRunAsync(current, cancellationToken).ConfigureAwait(false) is null)
                    {
                        await FailAsync(writer, sequence, "The run that took this answer no longer exists.").ConfigureAwait(false);

                        return;
                    }

                    if (await NextRunAsync(writer, cancellationToken).ConfigureAwait(false) is not { } next)
                    {
                        break;
                    }

                    // The same run again is the job running it a second time under its id (workflow recovery off): its
                    // events go on from the last one written, and the stream announces no new run.
                    if (next == current && nextStored == readUpTo)
                    {
                        // The same run, and the read found nothing new: pause rather than ask the store again at once.
                        await Task.Delay(pollInterval, timeProvider, cancellationToken).ConfigureAwait(false);
                    }

                    if (next != current)
                    {
                        current = next;
                        nextStored = 0;

                        await writer.WriteEventAsync(
                            sequence++,
                            "run",
                            JsonSerializer.Serialize(new FollowedRun(current), JsonOptions),
                            cancellationToken).ConfigureAwait(false);
                    }
                }

                if (!readAny)
                {
                    await FailAsync(writer, sequence, "The run that took this answer never started.").ConfigureAwait(false);

                    return;
                }

                if (blocked && !graphStarted && failureText is not null)
                {
                    await FailAsync(writer, sequence, failureText, TraconContentBlockedException.ContentBlockedErrorType)
                        .ConfigureAwait(false);

                    return;
                }

                await writer.WriteEventAsync(
                    sequence,
                    "done",
                    JsonSerializer.Serialize(new FollowedRun(current), JsonOptions),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
            {
                // The follower went away; the work it followed is not its own and goes on.
            }
            catch (Exception ex)
            {
                // The SSE headers are already sent: every failure becomes a frame.
                var correlationId = SafeErrorText.NewCorrelationId();

                httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Tracon.WorkflowEndpoints")
                    .LogError(ex, "Following workflow run {RunId} failed. (ref: {CorrelationId})", current, correlationId);

                await writer.WriteEventAsync(
                    sequence,
                    "error",
                    JsonSerializer.Serialize(
                        new FollowFailed(SafeErrorText.CodeOf(ex), SafeErrorText.ForPersistence(ex, correlationId)),
                        JsonOptions),
                    CancellationToken.None).ConfigureAwait(false);
            }

            async ValueTask<Guid?> NextRunAsync(SseWriter sse, CancellationToken token)
            {
                while (true)
                {
                    var continuations = await runs
                        .QueryRunsAsync(
                            new RunQuery
                            {
                                TenantId = tenantId,
                                ContinuedFromRunId = current,
                                Kind = RunKind.Workflow,
                                Take = 1,
                            },
                            token)
                        .ConfigureAwait(false);

                    if (continuations.Count > 0)
                    {
                        return continuations[0].Id;
                    }

                    // The queue job still owns the work: its recovery will open a continuation.
                    if (await jobs.GetAsync(tenantId, headRunId, token).ConfigureAwait(false) is not
                        { Status: JobStatus.Pending or JobStatus.Leased or JobStatus.Running })
                    {
                        return null;
                    }

                    // With workflow recovery off, a job whose first attempt ended is leased again and runs the SAME run id:
                    // the row goes back to Running and writes on from its last event. Without this look the stream waited
                    // for a continuation that never comes and ended without a word of the second attempt. An event we have
                    // not written is the sign (a short second attempt can be over between two polls, so the status alone
                    // would miss it); a row that runs again with no event yet is the other.
                    if (await runs.GetLastEventSequenceAsync(current, token).ConfigureAwait(false) is { } last && last >= nextStored)
                    {
                        return current;
                    }

                    if (await runs.GetRunAsync(current, token).ConfigureAwait(false) is { Status: RunStatus.Running or RunStatus.Queued })
                    {
                        return current;
                    }

                    await sse.WriteKeepAliveAsync("waiting", token).ConfigureAwait(false);
                    await Task.Delay(pollInterval, timeProvider, token).ConfigureAwait(false);
                }
            }
        }

        private static Task FailAsync(
            SseWriter writer, long sequence, string message, string type = nameof(InvalidOperationException))
            => writer.WriteEventAsync(
                sequence,
                "error",
                JsonSerializer.Serialize(new FollowFailed(type, message), JsonOptions),
                CancellationToken.None);

        private sealed record FollowedRun(Guid RunId);

        private sealed record FollowFailed(string Type, string Message);
    }
}
