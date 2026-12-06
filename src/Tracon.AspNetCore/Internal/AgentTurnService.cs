using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// The turn of an agent run that every run surface shares: the gates a run passes before it starts, the agent resolved
/// for the request, the pending answers of the session matched, and the options the run starts with.
/// </summary>
/// <remarks>
/// <para>
/// The management API's run endpoint and the AG-UI endpoint (<c>Tracon.AGUI</c>) both call this. A turn is set up
/// in one place, so a gate or a match added here reaches every surface that runs an agent, and a second copy cannot
/// fall behind the first. What stays with the surface is the wire: the SSE frames, the JSON body and the way a refusal
/// is written.
/// </para>
/// <para>
/// Everything in <see cref="PrepareAsync"/> happens BEFORE the response begins. Once the status line and the headers are
/// on the wire a problem can no longer be a <c>ProblemDetails</c> the caller can read (the same physical limit every streaming endpoint has).
/// </para>
/// </remarks>
internal static partial class AgentTurnService
{
    /// <summary>
    /// Runs the gates a run passes after the request body is read: attribution, authorization, session ownership,
    /// quota and the context-window pre-flight, in that order.
    /// </summary>
    /// <param name="name">The agent name.</param>
    /// <param name="request">The run request.</param>
    /// <param name="channel">The surface that starts the run; the authorization handler reads it.</param>
    /// <param name="httpContext">The request; the gates read their services from it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The refusal to answer with, or <see langword="null"/> when the run may start.</returns>
    /// <remarks>
    /// <para>
    /// The order is part of the contract. Authorization runs AFTER attribution (it needs the resolved user) and BEFORE the
    /// quota check (an unauthorized call must not consume the tenant's quota). The quota check happens BEFORE the run starts:
    /// an in-progress run is not cut off when the quota is exceeded, only a new run gets a 429.
    /// </para>
    /// <para>
    /// Ownership guards the run surface too, not only the session endpoints: continuing a conversation reads its
    /// whole history back into the model, so leaving this door open would make gating <c>GET /api/sessions/{id}</c> decorative.
    /// Inert while ownership is off, which is the default.
    /// </para>
    /// </remarks>
    public static async ValueTask<IResult?> CheckRunGatesAsync(
        string name,
        AgentRunRequest request,
        RunChannel channel,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var services = httpContext.RequestServices;
        var tenantContext = services.GetRequiredService<ITenantContext>();
        var attributionContext = services.GetService<IRunAttributionContext>();

        // 🚨 Attribution is checked BEFORE the run starts, so an oversized label set is REJECTED rather than trimmed.
        // The run request body is deliberately NOT a source of attribution: a userId field there would let any client
        // write spend against another user's name.
        if (RunAttributionGate.Check(attributionContext) is { } attributionProblem)
        {
            return attributionProblem;
        }

        if (request.SessionId is { Length: > SessionIdLimits.MaxLength })
        {
            return Results.Problem(
                title: "Session id too long",
                detail: $"'sessionId' cannot exceed {SessionIdLimits.MaxLength} characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (request.SessionId is { } edgeSessionId && SessionIdLimits.HasEdgeWhitespace(edgeSessionId))
        {
            return Results.Problem(
                title: "Session id has surrounding whitespace",
                detail: "'sessionId' cannot start or end with whitespace.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (await RunAuthorizationGate
                .CheckRunAsync(
                    services.GetService<IRunAuthorizationHandler>(),
                    tenantContext,
                    channel,
                    name,
                    request.SessionId,
                    attributionContext,
                    httpContext,
                    cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        if (await SessionOwnershipGate
                .CheckRunSessionAsync(
                    services.GetService<IOptionsMonitor<TraconSessionOwnershipOptions>>(),
                    attributionContext,
                    services.GetRequiredService<ISessionStore>(),
                    services.GetRequiredService<IRunStore>(),
                    request.SessionId,
                    httpContext,
                    cancellationToken)
                .ConfigureAwait(false) is { } ownershipProblem)
        {
            return ownershipProblem;
        }

        if (await QuotaGate
                .CheckAsync(services.GetService<QuotaEnforcer>(), tenantContext, name, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } quotaProblem)
        {
            return quotaProblem;
        }

        // Pre-flight context-window check: disabled by default, and even when enabled it never touches
        // a provider - only PreflightGate/ContextWindowEstimator run.
        if (await PreflightGate
                .CheckAsync(
                    services.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
                    services.GetRequiredService<ContextWindowEstimator>(),
                    services.GetRequiredService<IAgentCatalog>(),
                    name,
                    request.Message,
                    cancellationToken)
                .ConfigureAwait(false) is { } preflightProblem)
        {
            return preflightProblem;
        }

        return null;
    }

    /// <summary>
    /// Resolves the agent of a run request and checks everything about the request that can still be refused with a
    /// proper status code: the attachments, the parameters, the client-side tool results and the tool input answers.
    /// </summary>
    /// <param name="name">The agent name.</param>
    /// <param name="request">The run request.</param>
    /// <param name="prefix">The path prefix attachment references are built with.</param>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="surface">
    /// The surface the request came in on when it is not the management API's run endpoint (<c>ag-ui</c>); it is written
    /// into the audit row of an approval decision so the two can be told apart.
    /// </param>
    /// <param name="checkAssignedVersion">
    /// A surface's own check of the definition this run is going to use, called with the version the experiment
    /// assigned (<see langword="null"/> when the run takes the current one) before the agent is compiled. Returns the
    /// refusal, or <see langword="null"/> to go on. A check made before the assignment would read another version than
    /// the run resolves.
    /// </param>
    /// <param name="parameterSource">
    /// Who supplied <see cref="AgentRunRequest.Parameters"/>: the front end (the default), or the host's own code that stood
    /// in for it. A tool of the run reads it with the values.
    /// </param>
    /// <param name="allowEmptyRequest">
    /// Whether a request that carries no message, answer or tool result is accepted. It is for the AG-UI opening request,
    /// which resolves the agent and the session and runs nothing; every other caller keeps the <c>400</c>.
    /// </param>
    /// <returns>The turn that is ready to run, or the refusal to answer with.</returns>
    public static async ValueTask<TurnPreparation> PrepareAsync(
        string name,
        AgentRunRequest request,
        string prefix,
        HttpContext httpContext,
        CancellationToken cancellationToken,
        string? surface = null,
        Func<int?, ValueTask<IResult?>>? checkAssignedVersion = null,
        ParameterValueSource parameterSource = ParameterValueSource.Client,
        bool allowEmptyRequest = false)
    {
        var services = httpContext.RequestServices;
        var catalog = services.GetRequiredService<IAgentCatalog>();
        var sessions = services.GetRequiredService<AgentSessionManager>();
        var attachmentStore = services.GetRequiredService<IAttachmentStore>();
        var tenantContext = services.GetRequiredService<ITenantContext>();
        var experimentAssignment = services.GetRequiredService<ExperimentAssignmentResolver>();
        var optionsMonitor = services.GetRequiredService<IOptionsMonitor<TraconOptions>>();

        // Approval decisions and tool results are valid requests on their own:
        // a user approving a pending call or answering a client-side tool call
        // does not write a new message.
        if (!allowEmptyRequest &&
            string.IsNullOrWhiteSpace(request.Message) &&
            request.Approvals.Count == 0 &&
            request.ToolResults.Count == 0 &&
            request.InputResponses.Count == 0 &&
            request.AttachmentIds.Count == 0)
        {
            return TurnPreparation.Refused(Results.Problem(
                title: "Empty request",
                detail: "One of 'message', 'attachmentIds', 'approvals', 'toolResults', or 'inputResponses' is required.",
                statusCode: StatusCodes.Status400BadRequest));
        }

        if (request.Approvals.Count > 0 && string.IsNullOrWhiteSpace(request.SessionId))
        {
            return TurnPreparation.Refused(Results.Problem(
                title: "Session required for approval",
                detail: "A pending approval request lives in session history; 'sessionId' is required.",
                statusCode: StatusCodes.Status400BadRequest));
        }

        if (request.ToolResults.Count > 0 && string.IsNullOrWhiteSpace(request.SessionId))
        {
            return TurnPreparation.Refused(Results.Problem(
                title: "Session required for tool result",
                detail: "A pending client-side tool call lives in session history; 'sessionId' is required.",
                statusCode: StatusCodes.Status400BadRequest));
        }

        if (request.InputResponses.Count > 0 && string.IsNullOrWhiteSpace(request.SessionId))
        {
            return TurnPreparation.Refused(Results.Problem(
                title: "Session required for tool input",
                detail: "A pending tool input request lives in session history; 'sessionId' is required.",
                statusCode: StatusCodes.Status400BadRequest));
        }

        // Attachment ownership is validated before the stream starts: once the
        // response has begun, we cannot return a proper ProblemDetails.
        var attachments = new List<AttachmentDescriptor>(request.AttachmentIds.Count);

        foreach (var attachmentId in request.AttachmentIds)
        {
            if (await attachmentStore.GetAsync(tenantContext.TenantId, attachmentId, cancellationToken)
                    .ConfigureAwait(false) is not { } descriptor)
            {
                return TurnPreparation.Refused(Results.Problem(
                    title: "Attachment not found",
                    detail: $"There is no attachment with id '{attachmentId}', or it does not belong to this tenant.",
                    statusCode: StatusCodes.Status400BadRequest));
            }

            attachments.Add(descriptor);
        }

        // The id is generated here (not inside AgentRunStream.ExecuteAsync): the
        // experiment assignment key (session id ?? run id) must be known before
        // the stream starts.
        var runId = TraconId.NewId();
        var assignmentKey = request.SessionId ?? runId.ToString("D");

        var assignment = await experimentAssignment
            .ResolveAsync(tenantContext.TenantId, name, assignmentKey, cancellationToken)
            .ConfigureAwait(false);

        if (checkAssignedVersion is not null &&
            await checkAssignedVersion(assignment?.Version).ConfigureAwait(false) is { } versionProblem)
        {
            return TurnPreparation.Refused(versionProblem);
        }

        // 🚨 Missing/unknown parameters are checked BEFORE the run starts, so
        // the response is a proper ProblemDetails - this is not possible once
        // the stream has started. The gate is a no-op (Definition null,
        // Problem null) for the overwhelming majority of agents that declare
        // no parameter schema at all.
        var parameterGate = await AgentParameterGate
            .CheckAsync(optionsMonitor, httpContext.RequestServices, name, assignment?.Version, request.Parameters, cancellationToken)
            .ConfigureAwait(false);

        if (parameterGate.Problem is { } parameterProblem)
        {
            return TurnPreparation.Refused(parameterProblem);
        }

        Microsoft.Agents.AI.AIAgent? agent;

        // Resolution compiles a declarative definition; an unknown tool or
        // provider fails here. The response has not started yet, so we can
        // still return a proper ProblemDetails - this is not possible once the
        // stream has started.
        //
        // The values go to the catalog, which binds them, bypasses
        // CompiledAgentCache for them and applies the same decorators every other
        // resolve applies (run recording, telemetry, tool approval). This block
        // used to compile the stored definition itself and apply the decorators by
        // hand, which also meant it ran the STORED definition even when a custom
        // source outranked it. The gate above answers the early 400 and reads the
        // schema through the same lookup the catalog uses, so the two agree.
        try
        {
            agent = await catalog
                .ResolveAsync(
                    name,
                    new AgentResolveOptions
                    {
                        Version = assignment?.Version,
                        Culture = request.Culture,
                        Parameters = request.Parameters,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TraconParameterException ex)
        {
            // Raced a change of the schema between the gate and the resolve: the same 400 the gate gives.
            return TurnPreparation.Refused(Results.Problem(
                title: "Invalid run parameters",
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest,
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["missingParameters"] = ex.MissingParameters,
                    ["unknownParameters"] = ex.UnknownParameters,
                    ["tooLongParameters"] = ex.TooLongParameters,
                }));
        }
        catch (TraconException ex)
        {
            return TurnPreparation.Refused(Results.Problem(
                title: "Agent compilation failed",
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest));
        }

        if (agent is null)
        {
            return TurnPreparation.Refused(Results.Problem(
                title: "Agent not found",
                detail: $"There is no agent named '{name}'.",
                statusCode: StatusCodes.Status404NotFound));
        }

        // 🚨 Client-side tool results are matched against pending calls BEFORE
        // the stream starts: the default streaming path sends the SSE headers
        // (200, text/event-stream) before BuildMessagesAsync runs, so a 400/409
        // ProblemDetails is no longer possible once execution reaches there
        // (same physical constraint). BuildMessagesAsync
        // matches again to build the actual message; matching has no side
        // effects, so repeating it is safe.
        if (request.ToolResults.Count > 0)
        {
            if (request.ToolResults.Any(static result =>
                    (result.Result?.Length ?? 0) > ClientToolResultResolver.MaxResultLength ||
                    (result.ErrorMessage?.Length ?? 0) > ClientToolResultResolver.MaxResultLength))
            {
                return TurnPreparation.Refused(Results.Problem(
                    title: "Tool result too large",
                    detail: $"'result' and 'errorMessage' cannot exceed {ClientToolResultResolver.MaxResultLength} " +
                            "characters; an unbounded tool result would consume the model's context window.",
                    statusCode: StatusCodes.Status400BadRequest));
            }

            var toolResultsSession = await sessions
                .GetOrCreateSessionAsync(agent, request.SessionId!, cancellationToken)
                .ConfigureAwait(false);

            var chatHistory = httpContext.RequestServices.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>();

            var match = await ClientToolResultResolver
                .MatchAsync(
                    request.ToolResults,
                    agent,
                    toolResultsSession,
                    chatHistory,
                    httpContext.RequestServices.GetRequiredService<IToolRegistry>(),
                    cancellationToken)
                .ConfigureAwait(false);

            switch (match.Kind)
            {
                case ClientToolResultMatchKind.UnknownCallId:
                    return TurnPreparation.Refused(Results.Problem(
                        title: "Unknown tool call",
                        detail: $"There is no pending client-side tool call with id '{match.CallId}' in this session.",
                        statusCode: StatusCodes.Status400BadRequest));

                case ClientToolResultMatchKind.AlreadyAnswered:
                    return TurnPreparation.Refused(Results.Problem(
                        title: "Tool call already answered",
                        detail: $"The client-side tool call with id '{match.CallId}' already has a result.",
                        statusCode: StatusCodes.Status409Conflict));

                case ClientToolResultMatchKind.Success:
                default:
                    break;
            }
        }

        // 🚨 Answers to a tool's request for input are matched BEFORE the stream starts, for the same
        // reason as the client-side tool results above: a wrong answer is a 400/409 the caller can read
        // only while the response has not begun. Running the tool again under a wrong request would repeat
        // whatever the tool does, so no answer is skipped silently. BuildMessagesAsync matches again to
        // build the message; matching has no side effects.
        if (request.InputResponses.Count > 0)
        {
            var inputSession = await sessions
                .GetOrCreateSessionAsync(agent, request.SessionId!, cancellationToken)
                .ConfigureAwait(false);

            var inputMatch = await ToolInputResolver
                .MatchAsync(
                    request.InputResponses,
                    agent,
                    inputSession,
                    httpContext.RequestServices.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(),
                    cancellationToken)
                .ConfigureAwait(false);

            switch (inputMatch.Kind)
            {
                case ToolInputMatchKind.UnknownRequestId:
                    return TurnPreparation.Refused(Results.Problem(
                        title: "Unknown tool input request",
                        detail: $"There is no pending tool input request with id '{inputMatch.RequestId}' in this session.",
                        statusCode: StatusCodes.Status400BadRequest));

                case ToolInputMatchKind.DuplicateRequestId:
                    return TurnPreparation.Refused(Results.Problem(
                        title: "Duplicate tool input answer",
                        detail: $"The tool input request '{inputMatch.RequestId}' is answered more than once in this request.",
                        statusCode: StatusCodes.Status400BadRequest));

                case ToolInputMatchKind.InvalidContent:
                    return TurnPreparation.Refused(Results.Problem(
                        title: "Invalid tool input answer",
                        detail: $"The answer to the tool input request '{inputMatch.RequestId}' is not valid: {inputMatch.Detail}",
                        statusCode: StatusCodes.Status400BadRequest));

                case ToolInputMatchKind.AlreadyAnswered:
                    return TurnPreparation.Refused(Results.Problem(
                        title: "Tool input request already answered",
                        detail: $"The tool input request '{inputMatch.RequestId}' already has an answer.",
                        statusCode: StatusCodes.Status409Conflict));

                case ToolInputMatchKind.Success:
                default:
                    break;
            }
        }

        // 🚨 An approval that an earlier request already applied is refused BEFORE the stream starts, for the same reason as the
        // answers above: the run it started may have been cancelled before it saved the session, so the stored history still
        // says the call is pending, and running it again would repeat whatever the tool does. A request id the session
        // does not know is still ignored, as it always was.
        if (request.Approvals.Count > 0)
        {
            var approvalSession = await sessions
                .GetOrCreateSessionAsync(agent, request.SessionId!, cancellationToken)
                .ConfigureAwait(false);

            // A request whose call the pre-check refused was answered by the refusal: the history holds it without an
            // answer, and a decision on it would write an approval and a standing rule for a call that cannot run.
            IReadOnlySet<string> answered = AnsweredInterrupts.Read(approvalSession);

            if (request.Approvals.Any(decision => !answered.Contains(decision.RequestId)))
            {
                var approvalHistory = await ChatHistoryReader
                    .ReadAsync(agent, approvalSession, httpContext.RequestServices.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(), cancellationToken)
                    .ConfigureAwait(false);

                answered = PendingToolApprovals.AnsweredOutsideHistory(approvalHistory, approvalSession);
            }

            if (request.Approvals.FirstOrDefault(decision => answered.Contains(decision.RequestId)) is { } repeated)
            {
                return TurnPreparation.Refused(Results.Problem(
                    title: "Tool approval already answered",
                    detail: $"The tool approval request '{repeated.RequestId}' already has an answer.",
                    statusCode: StatusCodes.Status409Conflict));
            }
        }

        // The run records the values it was bound with, defaults
        // included, so a replay and a continuation repeat them. Only an agent
        // that declares a schema has anything to record.
        //
        // An agent the catalog compiled for the request's values carries the set it bound as a marker, and the run
        // recording wrapper writes it from there: the set comes from the catalog's own read of the definition. The gate's
        // read above only answers the early 400. Two reads that disagree (a source that changes its definition between
        // them) would otherwise record a set the run was never bound with.
        //
        // A value-less run's agent was compiled from the catalog's cached read, and the guard the compiler put on it carries
        // the defaults of that same read: the record takes them from there, not from the gate's read.
        // An agent compiled without values and without a guard was compiled from a definition with no schema: there is
        // nothing it was bound with, whatever the gate's own read said.
        var recordedValues = agent.GetService<BoundParameterValues>() is not null
            ? null
            : request.Parameters is not { Count: > 0 }
                ? agent.GetService<UnboundParameterGuard>()?.Defaults
                : parameterGate.Definition is { Parameters.Count: > 0 } declared
                    ? ParameterValueSet.Resolve(declared.Parameters, request.Parameters)
                    : null;

        return TurnPreparation.Ready(new PreparedTurn(agent, name, request, attachments, prefix, runId, assignment, recordedValues, surface, parameterSource));
    }

}
