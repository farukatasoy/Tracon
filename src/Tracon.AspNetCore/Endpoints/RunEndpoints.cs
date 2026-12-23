using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Run record and event stream endpoints.
/// </summary>
internal static partial class RunEndpoints
{
    /// <summary>
    /// The maximum number of runs returned in a single tree.
    /// </summary>
    /// <remarks>
    /// The upper bound is deliberately much larger than the budget's
    /// <c>MaxTotalRuns</c> default (25): the tree must not look truncated on
    /// an installation with a raised budget. It is still not unbounded,
    /// though; this endpoint is not paginated.
    /// </remarks>
    private const int MaxTreeSize = 200;

    /// <summary>Maps the run endpoints.</summary>
    /// <param name="builder">The endpoint route builder.</param>
    /// <param name="options">The access and streaming settings.</param>
    /// <param name="roles">The resolved role policies.</param>
    /// <param name="prefix">
    /// The normalized path prefix. Needed to build the comparison location in
    /// the replay response.
    /// </param>
    public static void Map(
        IEndpointRouteBuilder builder,
        TraconEndpointOptions options,
        TraconRolePolicies roles,
        string prefix)
    {
        // 🚨 Every query parameter of this list has a default value, and the injected parameters come first so that it can.
        // Measured on this endpoint: written as `string[]? label` and `RunStatus[]? status` without a default, ASP.NET
        // Core reports both array parameters as REQUIRED, the OpenAPI document says `required: true`, and the generated
        // clients turn them into mandatory arguments, although the endpoint answers a request that has neither. The same
        // `?` on a string or a nullable value type is read as optional. A default value is the one signal that both
        // readers honor.
        builder.MapGet("/api/runs", async Task<Results<Ok<IReadOnlyList<RunRecord>>, ProblemHttpResult>> (
                IRunStore runs,
                [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
                [FromServices] IRunAttributionContext? attributionContext,
                ITenantContext tenants,
                HttpContext httpContext,
                CancellationToken cancellationToken,
                [FromQuery] string? agentName = null,
                [FromQuery] RunStatus[]? status = null,
                [FromQuery] RunKind? kind = null,
                [FromQuery] string? sessionId = null,
                [FromQuery] string? errorType = null,
                [FromQuery] string? userId = null,
                [FromQuery] string[]? label = null,
                [FromQuery] DateTimeOffset? startedAfter = null,
                [FromQuery] bool? includeChildren = null,
                [FromQuery] Guid? parentRunId = null,
                [FromQuery] Guid? rootRunId = null,
                [FromQuery] Guid? continuedFromRunId = null,
                [FromQuery] int? skip = null,
                [FromQuery] int? take = null,
                [FromQuery] RunErrorClass? errorClass = null,
                [FromQuery] DateTimeOffset? startedBefore = null) =>
            {
                // 🚨 A denied list is REJECTED (403), never silently filtered:
                // there is no single run identity to hide, and filtering rows
                // out server-side would break the skip/take paging contract —
                // the same rule the session list follows.
                if (await RunAuthorizationGate
                        .CheckRunResourceAsync(
                            runAuthorizationHandler,
                            tenants,
                            runId: null,
                            agentName: null,
                            sessionId: null,
                            attributionContext,
                            RunAccess.Read,
                            NotAuthorized(),
                            httpContext,
                            cancellationToken)
                        .ConfigureAwait(false) is { } authorizationProblem)
                {
                    return authorizationProblem;
                }

                // The filter is compared with the session ids of the store, so it follows the rules those ids follow.
                if (SessionIdLimits.Check(sessionId, "sessionId") is { } sessionIdProblem)
                {
                    return sessionIdProblem;
                }

                var (labelFilters, labelProblem) = RunAttributionGate.ParseLabelFilters(label);

                if (labelProblem is not null)
                {
                    return TypedResults.Problem(
                        title: "Invalid label filter",
                        detail: labelProblem,
                        statusCode: StatusCodes.Status400BadRequest);
                }

                if (startedAfter is { } lower && startedBefore is { } upper && upper <= lower)
                {
                    return TypedResults.Problem(
                        title: "Range invalid",
                        detail: "'startedBefore' must be after 'startedAfter'.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var records = await runs.QueryRunsAsync(
                    new RunQuery
                    {
                        AgentName = agentName,
                        Statuses = status is { Length: > 0 } ? status : null,
                        Kind = kind,
                        SessionId = sessionId,
                        ErrorType = errorType,
                        UserId = userId,
                        Labels = labelFilters,
                        ErrorClass = errorClass,
                        StartedAfter = startedAfter,
                        StartedBefore = startedBefore,

                        // The default is root runs only: when an agent calls other
                        // agents, the list fills with rows the user did not start.
                        OnlyRootRuns = includeChildren is not true,
                        ParentRunId = parentRunId,
                        RootRunId = rootRunId,
                        ContinuedFromRunId = continuedFromRunId,
                        Skip = Math.Max(skip ?? 0, 0),
                        Take = Math.Clamp(take ?? 50, 1, 200),
                    },
                    cancellationToken).ConfigureAwait(false);

                return TypedResults.Ok(records);
            })
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconListRuns")
            .WithTags("Tracon", "Runs")
            .WithSummary("Lists runs from newest to oldest.")
            .WithDescription(
                "By default, ONLY root runs are returned. To also see child runs, use " +
                "'includeChildren=true'; pass 'rootRunId' for an entire tree, or 'parentRunId' for " +
                "the direct children of a run. 'status' may be repeated ('status=Failed&status=Running') " +
                "and matches a run with ANY of the statuses. 'userId' narrows the list to one user's runs, and " +
                "'label' takes a 'key:value' pair ('label=team:payments'); a bare 'label=team' " +
                "matches any value of that key. 'label' may be repeated: the same key again adds an " +
                "alternative value ('label=team:payments&label=team:billing' is team IN (payments, billing)), " +
                "and a different key is an extra condition every run must meet (AND). At most 8 different " +
                "keys, 100 values for a key, keys of 64 characters and values of 256 are accepted; more " +
                "returns 400. Both dimensions are recorded from the server-side " +
                "IRunAttributionContext, never from the run request body. 'continuedFromRunId' returns " +
                "the runs that continue a given run after an interruption (each continuation names the " +
                "run it continues in 'continuedFromRunId'); ask again with the newest one to walk the " +
                "chain forward. 'startedAfter' and 'startedBefore' bound the start time, both exclusive; " +
                "'startedBefore' at or before 'startedAfter' returns 400. 'errorClass' takes a run error class " +
                "('errorClass=ProviderError'); 'Unknown' returns failed runs only, including the failed runs that " +
                "carry no class. A value that names no class returns 400. If a registered " +
                "IRunAuthorizationHandler denies the caller, the response is 403 — the list is " +
                "REJECTED, never silently filtered. A 'sessionId' longer than 200 characters, or one " +
                "that starts or ends with whitespace, returns 400.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        builder.MapGet("/api/runs/{runId:guid}/tree", async Task<Results<Ok<IReadOnlyList<RunRecord>>, ProblemHttpResult>> (
                Guid runId,
                IRunStore runs,
                [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
                [FromServices] IRunAttributionContext? attributionContext,
                ITenantContext tenants,
                HttpContext httpContext,
                CancellationToken cancellationToken) =>
            {
                if (await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false) is not { } record)
                {
                    return NotFound(runId);
                }

                if (await RunAuthorizationGate
                        .CheckRunResourceAsync(
                            runAuthorizationHandler,
                            tenants,
                            runId,
                            record.AgentName,
                            record.SessionId,
                            attributionContext,
                            RunAccess.Read,
                            NotFound(runId),
                            httpContext,
                            cancellationToken)
                        .ConfigureAwait(false) is { } authorizationProblem)
                {
                    return authorizationProblem;
                }

                // The tree is always fetched from the ROOT. A request from a child
                // run's detail also returns the whole tree; without seeing sibling
                // branches, the user cannot tell where in the tree they are.
                var rootRunId = record.RootRunId ?? record.Id;

                var tree = await runs.QueryRunsAsync(
                    new RunQuery
                    {
                        RootRunId = rootRunId,
                        OnlyRootRuns = false,
                        Take = MaxTreeSize,
                    },
                    cancellationToken).ConfigureAwait(false);

                return TypedResults.Ok(tree);
            })
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconGetRunTree")
            .WithTags("Tracon", "Runs")
            .WithSummary("Returns the entire tree a run belongs to, starting from the root.")
            .WithDescription(
                "The tree is always resolved from the ROOT, whichever member is asked for: a " +
                "request naming a child run still returns the whole tree, because without the " +
                "sibling branches a client cannot tell where in the tree that run sits. Each " +
                "entry carries its parent, so the shape is rebuilt on the client. At most 200 " +
                "runs are returned; a tree larger than that is truncated rather than paged.");

        builder.MapGet("/api/runs/{runId:guid}", async Task<Results<Ok<RunRecord>, ProblemHttpResult>> (
                Guid runId,
                IRunStore runs,
                [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
                [FromServices] IRunAttributionContext? attributionContext,
                ITenantContext tenants,
                HttpContext httpContext,
                CancellationToken cancellationToken) =>
            {
                if (await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false) is not { } record)
                {
                    return NotFound(runId);
                }

                if (await RunAuthorizationGate
                        .CheckRunResourceAsync(
                            runAuthorizationHandler,
                            tenants,
                            runId,
                            record.AgentName,
                            record.SessionId,
                            attributionContext,
                            RunAccess.Read,
                            NotFound(runId),
                            httpContext,
                            cancellationToken)
                        .ConfigureAwait(false) is { } authorizationProblem)
                {
                    return authorizationProblem;
                }

                return TypedResults.Ok(record);
            })
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconGetRun")
            .WithTags("Tracon", "Runs")
            .WithSummary("Returns the summary of a single run.")
            .WithDescription(
                "The summary carries status, timings, token counts, and — when pricing is " +
                "configured — cost; it does not carry the conversation. Read the messages from " +
                "the events endpoint, and the recorded input from the input endpoint. A run row " +
                "is written when the run starts, so a run that is still going is readable here " +
                "with a non-terminal status.");

        builder.MapGet("/api/runs/{runId:guid}/events", async Task<Results<ProblemHttpResult, IResult>> (
                Guid runId,
                IRunStore runs,
                [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
                [FromServices] IRunAttributionContext? attributionContext,
                ITenantContext tenants,
                HttpContext httpContext,
                CancellationToken cancellationToken) =>
            {
                // The existence check happens before the stream starts; the status
                // code cannot be changed once the response has started. The
                // authorization check has to clear the same bar: a denial must
                // arrive as a status code, never as a stream that opens and
                // then stops.
                if (await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false) is not { } record)
                {
                    return NotFound(runId);
                }

                if (await RunAuthorizationGate
                        .CheckRunResourceAsync(
                            runAuthorizationHandler,
                            tenants,
                            runId,
                            record.AgentName,
                            record.SessionId,
                            attributionContext,
                            RunAccess.Read,
                            NotFound(runId),
                            httpContext,
                            cancellationToken)
                        .ConfigureAwait(false) is { } authorizationProblem)
                {
                    return authorizationProblem;
                }

                return new RunEventStream(runId, runs, options.RunEventPollInterval);
            })
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconStreamRunEvents")
            .WithTags("Tracon", "Runs")
            .WithSummary("Streams a run's events over SSE; live and historical use the same path.")
            .WithDescription(
                "If the connection drops, the client resumes from its last sequence number using the " +
                "'Last-Event-ID' header. If the run is still in progress, the stream stays open until it completes. " +
                "This stream's frame names ('run.started', 'tool.invoking', ...) are a different, larger set than " +
                "the direct run-agent stream's ('run', 'update', 'approvals', 'done', 'error') — the two are " +
                "separate contracts, not one seen through two content types.")
            .Produces<string>(StatusCodes.Status200OK, contentType: "text/event-stream")
            .ProducesProblem(StatusCodes.Status404NotFound);

        builder.MapPost("/api/runs/{runId:guid}/cancel", CancelRunAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconCancelRun")
            .WithTags("Tracon", "Runs")
            .WithSummary("Requests cancellation of a run.")
            .WithDescription(
                "202 reports that the run is canceled or that cancellation was REQUESTED; the final status is read from " +
                "'GET /api/runs/{id}'. The request reaches the run whichever instance receives it: a run that " +
                "belongs to a queued job is canceled through the job queue (the worker stops it within its poll " +
                "interval, 10 seconds by default), and any other run executing on a different instance reads the " +
                "request on its next heartbeat ('cancelRequestedAt' on the run shows it; 30 seconds by default). " +
                "That second path needs 'Tracon:RunReconciliation:Enabled'; without it the call returns 409 when " +
                "the run is not executing on the receiving instance. A run that waits for a person (AwaitingInput, " +
                "AwaitingApproval) is closed as Canceled by this call and the 202 carries it that way: the open " +
                "requests of a workflow and the pending tool approvals of an agent are closed first, so an answer " +
                "that comes later is refused. An agent run whose tool approval was decided is not changed: the run that " +
                "carries the decision out is canceled, and the 202 carries that run. Returns 409 when the run has already ended. Canceling a root run also " +
                "stops every child run in the tree; canceling a child run on its own does not affect the root.");

        MapRunInjectionEndpoints(builder, roles);

        builder.MapPost("/api/runs/{runId:guid}/feedback", SaveFeedbackAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconSaveRunFeedback")
            .WithTags("Tracon", "Runs")
            .WithSummary("Writes a score for a run or for a single message.")
            .Accepts<RunFeedbackRequest>("application/json")
            .WithDescription(
                "When the same author writes the same 'name' onto the same target (run or message) a second " +
                "time, the row is UPDATED, not a new row opened; a different name opens a new row, so one " +
                "reviewer can score a run for both 'helpfulness' and 'accuracy'. A blank 'name' becomes " +
                "'overall'. If 'messageId' is left blank, the score applies to the whole run. A 'categorical' " +
                "score carries 'textValue' instead of 'value'; every other kind carries 'value'.");

        builder.MapGet("/api/runs/{runId:guid}/feedback", ListFeedbackAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconListRunFeedback")
            .WithTags("Tracon", "Runs")
            .WithSummary("Lists all scores for a run.")
            .WithDescription(
                "Both human scores and scores written by automatic evaluators appear in one " +
                "list; the source is a field on each entry, not a separate endpoint. A run " +
                "belonging to another tenant is reported as 404 rather than 403, so the API " +
                "does not confirm that the run exists. A run with no scores returns an empty " +
                "list, not 404.");

        builder.MapDelete("/api/runs/{runId:guid}/feedback/{scoreId:guid}", DeleteFeedbackAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconDeleteRunFeedback")
            .WithTags("Tracon", "Runs")
            .WithSummary("Deletes a score.")
            .WithDescription(
                "The deletion is recorded in the audit trail, so removing a score is itself " +
                "traceable. The run must belong to the calling tenant; otherwise the response " +
                "is 404. An unknown score id also returns 404, so repeating the call is not " +
                "idempotent. Aggregate statistics computed from scores are recalculated on the " +
                "next read rather than adjusted here.");

        builder.MapGet("/api/runs/{runId:guid}/input", GetRunInputAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconGetRunInput")
            .WithTags("Tracon", "Runs")
            .WithSummary("Returns the recorded input messages for a run.")
            .WithDescription(
                "Returns 404 for a run that started while input recording was disabled " +
                "(Tracon:RunRecording:RecordRunInput = false), or that was deleted by a retention " +
                "policy; such a run cannot be replayed.");

        builder.MapGet("/api/runs/{a:guid}/compare/{b:guid}", CompareRunsAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconCompareRuns")
            .WithTags("Tracon", "Runs")
            .WithSummary("Returns the summaries of two runs side by side.")
            .WithDescription(
                "The diff is NOT computed on the server; the endpoint returns the two summaries and the UI " +
                "shows the comparison — the same pattern as the agent definition version diff.");

        builder.MapPost("/api/runs/{runId:guid}/replay", async (
                Guid runId,
                [FromServices] RunReplayService replays,
                [FromServices] IAuditLog auditLog,
                [FromServices] IAuditActorResolver actorResolver,
                [FromServices] ITenantContext tenants,
                [FromServices] ILoggerFactory loggerFactory,
                [FromServices] IAuthorizationService? authorization,
                [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
                [FromServices] IRunAttributionContext? attributionContext,
                [FromServices] TraconMetrics metrics,
                [FromServices] ITraconDrainState drainState,
                HttpContext httpContext,
                CancellationToken cancellationToken) => await ReplayRunAsync(
                    runId,
                    replays,
                    auditLog,
                    actorResolver,
                    tenants,
                    loggerFactory,
                    roles,
                    authorization,
                    runAuthorizationHandler,
                    attributionContext,
                    httpContext,
                    prefix,
                    metrics,
                    drainState,
                    cancellationToken).ConfigureAwait(false))
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconReplayRun")
            .WithTags("Tracon", "Runs")
            .WithSummary("Starts a new run with recorded input.")
            .Accepts<RunReplayRequest>("application/json")
            .WithDescription(
                "The input is preserved, the conditions change: 'agentVersion', 'modelId', and " +
                "'toolMode'. The default 'toolMode' value is 'ReplayTools', and NO tool actually runs — " +
                "recorded results are replayed. Replaying a call with no recorded result STOPS the " +
                "replay and returns 422; so does a replay the run budget stops. A content guard that cannot inspect " +
                "the content returns 503 with 'errorType' 'content_guard_failed'. 'LiveTools' ACTUALLY runs tools, produces side effects, " +
                "requires the Admin role, and returns 409 if a tool requires approval. An agent carrying " +
                "a client-side tool (AddClientTool) cannot be replayed in ANY tool mode and also returns " +
                "409 — its body runs in the caller's browser and no call to it was recorded. " +
                "Replay is sessionless: if the source run belongs to a session, only that TURN's " +
                "input is replayed; the conversation history is not carried over. Replay STARTS a " +
                "run, so a registered IRunAuthorizationHandler is asked with the SOURCE run's id; a " +
                "denial returns 403 before any run row is opened. An agent that declares " +
                "parameters is replayed with the values the source run was bound with; 'parameters' " +
                "changes the names it gives and keeps the rest, and a name the replayed version does not " +
                "declare returns 400. A run that recorded no values (input recording was off, or it " +
                "predates parameter recording) cannot be replayed when the agent declares parameters, " +
                "and returns 400. A workflow run is not replayed; it is continued from its checkpoints.")
            .Produces<RunReplayResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

}
