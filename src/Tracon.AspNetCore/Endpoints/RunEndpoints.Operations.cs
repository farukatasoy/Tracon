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

// RunEndpoints: input, comparison, and replay handlers.
internal static partial class RunEndpoints
{
    private static async Task<Results<Ok<RunInputResponse>, ProblemHttpResult>> GetRunInputAsync(
        Guid runId,
        [FromServices] IRunStore runs,
        [FromServices] IRunInputStore inputs,
        [FromServices] ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var run = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        if (run is null || !string.Equals(run.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return NotFound(runId);
        }

        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler,
                    tenants,
                    runId,
                    run.AgentName,
                    run.SessionId,
                    attributionContext,
                    RunAccess.Read,
                    NotFound(runId),
                    httpContext,
                    cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        var input = await inputs
            .GetAsync(tenants.TenantId, runId, cancellationToken)
            .ConfigureAwait(false);

        if (input is null)
        {
            return TypedResults.Problem(
                title: "No recorded input",
                detail: $"Run '{runId}' has no recorded input. It may have started while input " +
                        "recording was disabled, or been deleted by a retention policy.",
                statusCode: StatusCodes.Status404NotFound);
        }

        return TypedResults.Ok(new RunInputResponse
        {
            RunId = input.RunId,
            CreatedAt = input.CreatedAt,
            Messages = input.Messages,
        });
    }

    private static async Task<Results<Ok<RunComparisonResponse>, ProblemHttpResult>> CompareRunsAsync(
        Guid a,
        Guid b,
        [FromServices] IRunStore runs,
        [FromServices] IRunScoreStore scores,
        [FromServices] ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var left = await runs.GetRunAsync(a, cancellationToken).ConfigureAwait(false);
        var right = await runs.GetRunAsync(b, cancellationToken).ConfigureAwait(false);

        // The tenant boundary is checked separately for each side; "does not
        // exist" and "belongs to another tenant" return the same 404.
        if (left is null || !string.Equals(left.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return NotFound(a);
        }

        if (right is null || !string.Equals(right.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return NotFound(b);
        }

        // 🚨 A comparison reads TWO runs, so it passes the gate TWICE. Either
        // denial denies the whole comparison; asking once would let a caller
        // read a run they may not see by pairing it with one they may.
        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, a, left.AgentName, left.SessionId,
                    attributionContext, RunAccess.Read, NotFound(a), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } leftProblem)
        {
            return leftProblem;
        }

        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, b, right.AgentName, right.SessionId,
                    attributionContext, RunAccess.Read, NotFound(b), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } rightProblem)
        {
            return rightProblem;
        }

        return TypedResults.Ok(new RunComparisonResponse
        {
            Left = await BuildSideAsync(left, runs, scores, tenants, cancellationToken).ConfigureAwait(false),
            Right = await BuildSideAsync(right, runs, scores, tenants, cancellationToken).ConfigureAwait(false),
        });
    }

    private static async ValueTask<RunComparisonSide> BuildSideAsync(
        RunRecord run,
        IRunStore runs,
        IRunScoreStore scores,
        ITenantContext tenants,
        CancellationToken cancellationToken)
    {
        var tools = await runs.ListToolInvocationsAsync(run.Id, cancellationToken).ConfigureAwait(false);
        var runScores = await scores.ListAsync(tenants.TenantId, run.Id, cancellationToken).ConfigureAwait(false);

        return new RunComparisonSide
        {
            RunId = run.Id,
            AgentName = run.AgentName,
            AgentVersion = run.AgentVersion,
            ModelId = run.ModelId,
            Status = run.Status,
            DurationMs = run.CompletedAt is { } completed
                ? (long)(completed - run.StartedAt).TotalMilliseconds
                : null,
            Usage = run.Usage,
            Cost = run.Cost,
            ToolCallCount = tools.Count,
            ErrorClass = run.Error?.Class,
            ErrorMessage = run.Error?.Message,
            ReplayOfRunId = run.ReplayOfRunId,
            Output = await ReadOutputAsync(runs, run.Id, cancellationToken).ConfigureAwait(false),
            Scores = runScores,
        };
    }

    /// <summary>
    /// Reads the text a run produced from its event stream.
    /// </summary>
    /// <remarks>
    /// The non-streaming path (<c>RunCoreAsync</c>) writes both a
    /// <c>MessageDelta</c> for every <c>TextContent</c> and a final
    /// <c>MessageCompleted</c>; the streaming path produces only
    /// <c>MessageDelta</c> events and NEVER writes an equivalent "completed"
    /// event. Summing both would DOUBLE-COUNT the text on the non-streaming
    /// path; that is why <c>MessageCompleted</c> wins when it is present.
    /// </remarks>
    private static async ValueTask<string?> ReadOutputAsync(
        IRunStore runs,
        Guid runId,
        CancellationToken cancellationToken)
    {
        var completed = new StringBuilder();
        var deltas = new StringBuilder();

        await foreach (var runEvent in runs.ReadEventsAsync(runId, 0, cancellationToken).ConfigureAwait(false))
        {
            switch (runEvent.Type)
            {
                case RunEventType.MessageCompleted when runEvent.Text is { Length: > 0 } text:
                    completed.Append(text);
                    break;

                case RunEventType.MessageDelta when runEvent.Text is { Length: > 0 } delta:
                    deltas.Append(delta);
                    break;

                default:
                    break;
            }
        }

        var result = completed.Length > 0 ? completed.ToString() : deltas.ToString();

        return result.Length == 0 ? null : result;
    }

    /// <summary>
    /// Reruns a recorded run with the same input under changed conditions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The run is <strong>non-streaming</strong> and returns a single JSON body.
    /// A streaming replay would add nothing to the design: what the comparison
    /// cares about is the final output, and the event stream is already
    /// readable via <c>GET /api/runs/{id}/events</c>.
    /// </para>
    /// <para>
    /// <see cref="ReplayToolMode.LiveTools"/> requires the <c>Admin</c> role.
    /// The endpoint is bound to <c>Operator</c>; the difference is enforced
    /// HERE, at runtime, because the role depends on the mode itself. If role
    /// policies are not registered at all (authorization disabled), no
    /// additional check is performed — the deployment is already explicitly
    /// unprotected.
    /// </para>
    /// </remarks>
    private static async Task<IResult> ReplayRunAsync(
        Guid runId,
        [FromServices] RunReplayService replays,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] ITenantContext tenants,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] TraconRolePolicies roles,
        [FromServices] IAuthorizationService? authorization,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        HttpContext httpContext,
        string prefix,
        [FromServices] TraconMetrics metrics,
        ITraconDrainState drainState,
        CancellationToken cancellationToken)
    {
        // 🚨 A replay starts a run in this process: checked BEFORE anything
        // else, like the agent run endpoint, so no 'runs' row opens.
        if (DrainGate.Check(drainState) is { } drainProblem)
        {
            return drainProblem;
        }

        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<RunReplayRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        // A replay starts a new run, so its attribution is checked
        // first, like every other run-starting endpoint.
        if (RunAttributionGate.Check(attributionContext) is { } attributionProblem)
        {
            return attributionProblem;
        }

        if (request.ToolMode == ReplayToolMode.LiveTools &&
            roles.Admin is { } adminPolicy &&
            authorization is not null)
        {
            var authorized = await authorization
                .AuthorizeAsync(httpContext.User, resource: null, adminPolicy)
                .ConfigureAwait(false);

            if (!authorized.Succeeded)
            {
                return Results.Problem(
                    title: "Insufficient permission",
                    detail: "'LiveTools' mode ACTUALLY runs tools and produces side effects; " +
                            "the Admin role is required. Use 'ReplayTools' or 'NoTools' for a " +
                            "side-effect-free replay.",
                    statusCode: StatusCodes.Status403Forbidden);
            }
        }

        RunReplayPreparation preparation;

        try
        {
            preparation = await replays.PrepareAsync(runId, request, cancellationToken).ConfigureAwait(false);
        }
        catch (TraconException ex)
        {
            // Preparing a replay compiles the source run's agent, which can be refused: a tenant provider binding
            // whose key has no value, an unknown tool. The agent run and the OpenAI-compatible endpoints answer 400
            // "Agent compilation failed" for the same exception; the replay compiles through its own path and let
            // it out as a 500.
            return Results.Problem(
                title: "Agent compilation failed",
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (preparation.Outcome != RunReplayOutcome.Ready)
        {
            return preparation.Outcome switch
            {
                RunReplayOutcome.RunNotFound => Results.Problem(
                    title: "Run not found",
                    detail: preparation.Detail,
                    statusCode: StatusCodes.Status404NotFound),
                RunReplayOutcome.InputNotFound => Results.Problem(
                    title: "No recorded input",
                    detail: preparation.Detail,
                    statusCode: StatusCodes.Status404NotFound),
                RunReplayOutcome.ApprovalRequired => Results.Problem(
                    title: "A tool requiring approval cannot run live",
                    detail: preparation.Detail,
                    statusCode: StatusCodes.Status409Conflict),
                RunReplayOutcome.ClientToolNotReplayable => Results.Problem(
                    title: "A client-side tool cannot be replayed",
                    detail: preparation.Detail,
                    statusCode: StatusCodes.Status409Conflict),
                _ => Results.Problem(
                    title: "Replay not supported",
                    detail: preparation.Detail,
                    statusCode: StatusCodes.Status400BadRequest),
            };
        }

        // 🚨 Replay is the SIXTH run-starting surface, and missed it:
        // this endpoint's own summary says "Starts a new run with recorded
        // input". The gate is asked with RunAccess.Start, but through
        // CheckRunResourceAsync rather than CheckRunAsync, because the request
        // must carry the SOURCE run's id - without it a handler cannot tell
        // "start a run of agent X" apart from "replay somebody else's recorded
        // conversation", which is the whole reason replay needed covering.
        // It runs after PrepareAsync (where the source run's tenant ownership
        // is settled) and BEFORE any run row is opened, so a denied replay
        // leaves no row behind and consumes no quota.
        var sourceRun = preparation.SourceRun!;

        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler,
                    tenants,
                    runId,
                    sourceRun.AgentName,
                    sessionId: null,
                    attributionContext,
                    RunAccess.Start,
                    NotAuthorized(),
                    httpContext,
                    cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        var newRunId = TraconId.NewId();

        try
        {
            var response = await preparation.Agent!.RunAsync(
                preparation.Messages,
                session: null,
                new TraconRunOptions
                {
                    RunId = newRunId,
                    AgentVersion = preparation.AgentVersion,
                    ReplayOfRunId = runId,
                    ParameterValues = preparation.ParameterValues,
                    Culture = sourceRun.Culture,
                },
                cancellationToken).ConfigureAwait(false);

            await AuditRecorder.WriteAsync(
                auditLog,
                actorResolver,
                loggerFactory.CreateLogger("Tracon.RunEndpoints"),
                metrics,
                tenants.TenantId,
                action: "run.replay",
                entity: $"run:{newRunId}",
                before: null,
                after: AuditPayload.Write(writer =>
                {
                    writer.WriteString("sourceRunId", runId.ToString());
                    writer.WriteString("toolMode", request.ToolMode.ToString());
                }),
                cancellationToken).ConfigureAwait(false);

            return TypedResults.Ok(new RunReplayResponse
            {
                RunId = newRunId,
                SourceRunId = runId,
                ToolMode = request.ToolMode,
                AgentVersion = preparation.AgentVersion,
                ModelId = preparation.ModelId,
                Output = response.Text,
                CompareLocation = $"{prefix}/api/runs/{runId}/compare/{newRunId}",
            });
        }
        catch (ReplayToolMismatchException ex)
        {
            // 🚨 422: a mismatched tool call is not an ERROR, it is a FINDING —
            // it means the new version calls a different tool. Silently
            // skipping it would leave the model with a gap it cannot see, and
            // running it live would produce an unwanted side effect.
            return Results.Problem(
                title: "Recorded tool result not found",
                detail: ex.Message,
                statusCode: StatusCodes.Status422UnprocessableEntity,
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["toolName"] = ex.ToolName,
                    ["arguments"] = ex.Arguments,
                    ["runId"] = newRunId,
                });
        }
        catch (TraconRunBudgetExceededException ex)
        {
            // 🚨 422, not 502: the run budget is Tracon's own policy, and the replay is the only thing the
            // caller asked for. A 502 says "the provider is broken" and sends the caller to the wrong system;
            // the message names the setting to raise, and the new run is a Failed record the caller can open.
            return Results.Problem(
                title: "Run budget exhausted",
                detail: ex.Message,
                statusCode: StatusCodes.Status422UnprocessableEntity,
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["errorType"] = ex.ErrorType,
                    ["runId"] = newRunId,
                });
        }
        catch (TraconContentGuardException ex)
        {
            // The guard's service is the broken part, not the model provider, and the replay can succeed once it answers.
            return Results.Problem(
                title: "Content guard failed",
                detail: ex.Message,
                statusCode: StatusCodes.Status503ServiceUnavailable,
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["errorType"] = ex.ErrorType,
                    ["guard"] = ex.GuardName,
                    ["runId"] = newRunId,
                });
        }
        catch (TraconException ex) when (RunStopRefusal.Matches(ex))
        {
            // The replayed run ended at a stop of its own (a loop criterion, a structured answer, the output limit, the
            // provider's filter): the provider answered, so a 502 would send the caller to the wrong system. The new run
            // is a Failed record the caller can open.
            return Results.Problem(
                title: RunStopRefusal.Title(ex),
                detail: ex.Message,
                statusCode: StatusCodes.Status422UnprocessableEntity,
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["errorType"] = ex.ErrorType,
                    ["runId"] = newRunId,
                });
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            // 🚨 The exception type is deliberately NOT caught with a narrow
            // list, a direct consequence of one fact: official provider SDKs do
            // NOT throw `HttpRequestException` (OpenAI throws
            // `System.ClientModel.ClientResultException`, Azure throws
            // `RequestFailedException`), and a narrow list would turn a real
            // model error into an unhandled 500. Measured: this endpoint was
            // first written with the list `TraconException or
            // InvalidOperationException or HttpRequestException`, and in the
            // sample application a `403 model_not_found` slipped through
            // exactly this way.
            //
            // The run record is already closed at this point (RunRecordingAgent
            // catches the error and marks the row Failed); the only remaining
            // work here is translating the error into a status code the
            // client can understand.
            var correlationId = SafeErrorText.NewCorrelationId();
            loggerFactory.CreateLogger("Tracon.RunEndpoints")
                .LogError(ex, "Run replay {RunId} failed. (ref: {CorrelationId})", newRunId, correlationId);

            return Results.Problem(
                title: "Replay failed",
                detail: SafeErrorText.ForPersistence(ex, correlationId),
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

}
