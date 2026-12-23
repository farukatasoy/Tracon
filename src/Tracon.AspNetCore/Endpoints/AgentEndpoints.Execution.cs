using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// AgentEndpoints: run execution, queued runs, and SSE streaming.
internal static partial class AgentEndpoints
{
    private static async Task<IResult> RunAsync(
        string name,
        AgentRunRequest request,
        string prefix,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var preparation = await AgentTurnService
            .PrepareAsync(name, request, prefix, httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (preparation.Turn is not { } turn)
        {
            return preparation.Problem!;
        }

        // A request carrying 'Idempotency-Key' runs non-streaming.
        // The stored response must be deduplicatable; storing an SSE body
        // (loss of timing information, unpredictable size) is out of scope for
        // this change. This is why
        // the decision is made here, at the moment the stream mode is CHOSEN,
        // rather than in IdempotencyFilter: the filter never SEES a streaming
        // request, because a request carrying the header is already non-streaming.
        var streaming = !httpContext.Request.Headers.ContainsKey(IdempotencyFilter.HeaderName);

        return new AgentRunStream(turn, streaming);
    }

    /// <summary>
    /// Queues the run and returns <c>202 Accepted</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Approval decisions, client-side tool results, tool input answers, and attachments are not
    /// supported in this version: all four assume a live client connection
    /// (approval, tool result and tool input answer: input for the next turn; attachment: a
    /// <c>UriContent</c> reference that requires the path prefix), and a job
    /// running from the queue has no such context.
    /// </para>
    /// <para>
    /// The run id generated here is the id of both the <c>runs</c> row and the
    /// <c>jobs</c> record: they carry the same value. This ensures the
    /// <c>Location</c> returned to the client stays meaningful even before the
    /// job runs from the queue — if the actual row does not exist yet,
    /// <c>GET /api/runs/{id}</c> sees the just-written <see cref="RunStatus.Queued"/>
    /// row instead of a <c>404</c>.
    /// </para>
    /// <para>
    /// The experiment arm is assigned HERE, with the same key as the
    /// synchronous path (session id, else run id), and travels in the payload
    /// with the culture; the worker resolves that version and culture. The
    /// placeholder row carries no arm: only a run that actually starts counts
    /// in one.
    /// </para>
    /// </remarks>
    private static async Task<IResult> RunQueuedAsync(
        string name,
        AgentRunRequest request,
        IAgentCatalog catalog,
        IJobStore jobStore,
        IRunStore runStore,
        ITenantContext tenantContext,
        ExperimentAssignmentResolver experimentAssignment,
        IRunAttributionContext? attributionContext,
        TraconAsyncRunOptions options,
        IOptionsMonitor<TraconOptions> optionsMonitor,
        string prefix,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (!options.Enabled)
        {
            return Results.Problem(
                title: "Queuing not enabled",
                detail: "The 'Prefer: respond-async' header was sent, but queued runs are not enabled on this " +
                        "server. Send the request without the header to run it now.",
                statusCode: StatusCodes.Status501NotImplemented);
        }

        if (string.IsNullOrWhiteSpace(request.Message))
        {
            return Results.Problem(
                title: "Empty request",
                detail: "'message' is required for a queued run.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (request.Approvals.Count > 0 || request.ToolResults.Count > 0 ||
            request.InputResponses.Count > 0 || request.AttachmentIds.Count > 0)
        {
            return Results.Problem(
                title: "Not supported",
                detail: "A queued run ('Prefer: respond-async') does not support approval decisions, " +
                        "client-side tool results, tool input answers, or attachments in this version.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var lane = request.Lane ?? JobLanes.Default;

        if (!JobLanes.IsValidName(lane))
        {
            return Results.Problem(
                title: "Invalid lane",
                detail: $"'{lane}' is not a valid lane name. A lane name must be 1-64 characters: lowercase " +
                        "ASCII letters, digits, '.', '_', or '-', starting with a letter or digit.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // Assigned at enqueue time, with the synchronous path's key
        // So a session lands in the same arm whichever way it runs.
        // The worker has no request to assign from, and resolving without the
        // arm ran the current version and counted the run in no arm.
        var runId = TraconId.NewId();
        var assignmentKey = request.SessionId ?? runId.ToString("D");

        var assignment = await experimentAssignment
            .ResolveAsync(tenantContext.TenantId, name, assignmentKey, cancellationToken)
            .ConfigureAwait(false);

        Microsoft.Agents.AI.AIAgent? agent;

        // Validated against the version and culture the worker will resolve,
        // so a compile failure of the assigned version is a 400 here rather
        // than a failed job after the 202.
        try
        {
            agent = assignment is null
                ? await catalog.ResolveAsync(name, new AgentResolveOptions { Culture = request.Culture }, cancellationToken).ConfigureAwait(false)
                : await catalog.ResolveAsync(name, new AgentResolveOptions { Version = assignment.Version, Culture = request.Culture }, cancellationToken).ConfigureAwait(false);
        }
        catch (TraconException ex)
        {
            return Results.Problem(
                title: "Agent compilation failed",
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (agent is null)
        {
            return Results.Problem(
                title: "Agent not found",
                detail: $"There is no agent named '{name}'.",
                statusCode: StatusCodes.Status404NotFound);
        }

        // The values the caller sent are checked against the schema of
        // the version the worker will run (the experiment arm's), with the same
        // gate and the same 400 body the synchronous endpoint gives, before a run
        // row exists. The worker checks again: a payload is durable data.
        if (request.Parameters is { Count: > 0 })
        {
            var parameterGate = await AgentParameterGate
                .CheckAsync(optionsMonitor, httpContext.RequestServices, name, assignment?.Version, request.Parameters, cancellationToken)
                .ConfigureAwait(false);

            if (parameterGate.Problem is { } parameterProblem)
            {
                return parameterProblem;
            }
        }
        else if (agent.GetService<UnboundParameterGuard>() is { RequiresValues: true } unbound)
        {
            // Unchanged: no values were sent and the schema has a
            // required parameter with no default.
            return AgentParameterGate.Problem(unbound.Missing);
        }

        // The job store decides whether the job is ready on the registered clock, so the time it is scheduled for is read from it.
        var now = (httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

        // Read once, so the placeholder row and the job payload carry the same
        // values (RunAttributionGate already checked them above).
        var queuedUserId = attributionContext?.UserId;
        var queuedLabels = attributionContext?.Labels;

        // Placeholder row: if the client calls GET /api/runs/{id} with this id
        // before the worker picks up the job and ACTUALLY runs the agent, it
        // should see Queued, not 404. When StartRunAsync is called a SECOND
        // time with the same id by the worker (see AgentRunJobHandler), the
        // store treats this as an UPSERT; no new row is OPENED.
        await runStore.StartRunAsync(
            new RunStartInfo
            {
                RunId = runId,
                AgentName = name,
                Status = RunStatus.Queued,
                StartedAt = now,
                TenantId = tenantContext.TenantId,

                // 🚨 Attribution is captured HERE, inside the HTTP request, and
                // not later by the worker: an HTTP-bound IRunAttributionContext
                // has no request to read from a background job. The worker's
                // second StartRunAsync call carries no user, and the store's
                // upsert COALESCEs rather than overwrites, so this value
                // survives.
                UserId = queuedUserId,
                Labels = queuedLabels,
                SessionId = request.SessionId,
                Culture = RunCulture.Recorded(request.Culture),
            },
            cancellationToken).ConfigureAwait(false);

        // 🚨 Job.Id is given the SAME value as the run id (TraconId.NewId()
        // is NOT called again here). In the general pattern the job id
        // and the run id are separate; here they are deliberately merged,
        // otherwise a second way (scanning the job store) would be needed for
        // GET /api/runs/{id} to return something other than 404 before the
        // worker picks up the job.
        // A queue that refuses the job closes the placeholder row above.
        var job = await QueuedRunPlaceholder.EnqueueAsync(
            jobStore,
            httpContext.RequestServices.GetRequiredService<RunClosure>(),
            new JobRecord
            {
                Id = runId,
                TenantId = tenantContext.TenantId,
                HandlerKey = JobHandlerKeys.AgentRun,
                Lane = lane,
                TargetName = name,
                Status = JobStatus.Pending,
                Payload = BuildQueuedRunPayload(
                    runId,
                    request.Message,
                    request.SessionId,
                    queuedUserId,
                    queuedLabels,
                    request.Culture,
                    assignment,
                    request.Parameters,
                    request.Documents),
                MaxAttempts = options.MaxAttempts,
                ScheduledFor = now,
                CreatedAt = now,
            },
            [],
            httpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Tracon.AgentEndpoints"),
            cancellationToken).ConfigureAwait(false);

        // 🚨 RFC 7240 treats the preference as *advisory*; the server may ignore
        // it. Tracon does not carry this ambiguity: if the preference was
        // applied, the response carries BOTH 202 AND 'Preference-Applied'
        // (repeats the same rule).
        RespondAsyncPreference.MarkApplied(httpContext);

        var location = $"{prefix}/api/runs/{runId}";

        return TypedResults.Accepted(location, new AcceptedRunResponse
        {
            RunId = runId,
            JobId = job.Id,
            Location = location,
            EventsLocation = $"{location}/events",
        });
    }

    /// <summary>
    /// Builds the payload for a <see cref="JobHandlerKeys.AgentRun"/> job. Parsing
    /// happens in <c>AgentRunJobHandler.ParsePayload</c> (hand-written, AOT-compatible).
    /// </summary>
    private static JsonElement BuildQueuedRunPayload(
        Guid runId,
        string message,
        string? sessionId,
        string? userId,
        IReadOnlyDictionary<string, string>? labels,
        string? culture,
        ExperimentAssignment? assignment,
        IReadOnlyDictionary<string, string>? parameters,
        IReadOnlyList<AgentRunDocument> documents)
        => JsonSerializer.SerializeToElement(new
        {
            runId = runId.ToString(),
            message,
            sessionId,

            // The values and the reference documents travel in the
            // durable payload. 🚨 jobs.payload is NOT a protected column
            // (ProtectedColumn lists none for it): the message text already
            // sits there in plain form, and these now sit beside it. The site
            // says so in background-work.md; a protection for the payload is its
            // own candidate. Absent when the caller sent none, so a payload an
            // older build wrote and one written now read the same.
            parameters = parameters is { Count: > 0 } ? parameters : null,
            documents = documents.Count > 0
                ? documents.Select(static document => new { name = document.Name, content = document.Content }).ToArray()
                : null,

            // The worker has no request to read these from. A job
            // without them (enqueued by an older build) runs the current
            // version with the default instructions, as it always did. The
            // worker checks the arm against the experiment store before it
            // honors it, because a scheduled job's payload is hand-written.
            culture,
            agentVersion = assignment?.Version,
            experimentId = assignment?.ExperimentId.ToString(),
            variant = assignment?.Variant,

            // 🚨 The identity is captured HERE, inside the HTTP request, for
            // the same reason the runs row captures it a few lines above: an
            // HTTP-bound IRunAttributionContext has nothing to read from
            // inside a background worker. Without it, a queued run that opens
            // a session would open it unowned - or, with
            // RequireAuthenticatedOwner on, fail in the worker long after the
            // caller received its 202. The worker replays this value through
            // AmbientRunAttributionScope so the session manager resolves the
            // owner from the one source it uses everywhere else.
            userId,

            // The labels travel with the user, for the same reason. The
            // runs row kept them through the placeholder, but the worker opened
            // its scope without them, so the run's sub-agents and tools saw
            // none. Absent when there are none, as an older build wrote it.
            labels = labels is { Count: > 0 } ? labels : null,
        });

}
