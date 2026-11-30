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
internal static class AgentTurnService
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

    /// <summary>Writes an assistant message that no run produced into a session's history and saves the session.</summary>
    /// <param name="sessions">The session manager.</param>
    /// <param name="agent">The agent the session belongs to.</param>
    /// <param name="session">The open session.</param>
    /// <param name="text">What the assistant said.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// The AG-UI package reaches the session manager's internal writer through here: the writer stays out of the public surface
    /// (a host that wants a message in a conversation has the opening request), and this package may not see Core's internals.
    /// </remarks>
    public static ValueTask RecordAssistantMessageAsync(
        AgentSessionManager sessions,
        Microsoft.Agents.AI.AIAgent agent,
        Microsoft.Agents.AI.AgentSession session,
        string text,
        CancellationToken cancellationToken)
        => sessions.RecordAssistantMessageAsync(agent, session, text, cancellationToken);

    /// <summary>
    /// Saves the session and, when that write loses a race, records the
    /// conflict on the run before letting the exception continue.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The run itself stays <see cref="RunStatus.Completed"/>, which is the
    /// truthful status: the model was called, tokens were spent, an answer
    /// was produced. What lost the race is the session write that happens
    /// AFTER the run, and the caller is told about that with a 409.
    /// </para>
    /// <para>
    /// Before this event the conflict left no trace in the
    /// record at all. The operator saw two successful runs for the same
    /// session, and the losing side existed only in a response the caller
    /// had already consumed - so "my message went missing" could not be
    /// answered from the control plane's own record.
    /// </para>
    /// <para>
    /// The write is best effort and never replaces the 409: observability
    /// does not break functionality. A store that cannot take the event
    /// leaves the caller's answer unchanged.
    /// </para>
    /// </remarks>
    public static async ValueTask SaveSessionRecordingConflictAsync(
        HttpContext httpContext,
        AgentSessionManager sessions,
        Microsoft.Agents.AI.AIAgent agent,
        Microsoft.Agents.AI.AgentSession session,
        Guid runId,
        CancellationToken cancellationToken)
    {
        try
        {
            await sessions.SaveSessionAsync(agent, session, cancellationToken).ConfigureAwait(false);
        }
        catch (TraconSessionConflictException conflict)
        {
            var runs = httpContext.RequestServices.GetRequiredService<IRunStore>();

            try
            {
                var lastSequence = await runs
                    .GetLastEventSequenceAsync(runId, cancellationToken)
                    .ConfigureAwait(false);

                await runs.AppendEventAsync(
                    new RunEvent
                    {
                        RunId = runId,
                        Sequence = (lastSequence ?? -1) + 1,
                        Type = RunEventType.SessionWriteConflicted,
                        Timestamp = (httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(),
                        Text = conflict.SessionId,
                        TenantId = httpContext.RequestServices.GetRequiredService<ITenantContext>().TenantId,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
            {
                httpContext.RequestServices
                    .GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(AgentEndpoints))
                    .LogWarning(ex, "The session conflict on run {RunId} could not be recorded.", runId);
            }

            throw;
        }
    }


    /// <summary>
    /// Refuses a new run while the application drains for shutdown.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <returns>The refusal to answer with, or <see langword="null"/> when the run may start.</returns>
    /// <remarks>
    /// Checked BEFORE anything else: a run refused here never opens a <c>runs</c> row, so there is nothing to clean up.
    /// See <c>TraconDrainService</c>.
    /// </remarks>
    public static IResult? CheckDrain(HttpContext httpContext)
        => DrainGate.Check(httpContext.RequestServices.GetRequiredService<ITraconDrainState>());

    /// <summary>
    /// Describes a failure of a run whose response has NOT begun, as the problem the caller is answered with.
    /// </summary>
    /// <param name="exception">What the run raised.</param>
    /// <param name="runId">The run, for the log line.</param>
    /// <param name="httpContext">The request, for the logger.</param>
    /// <returns>The problem to write.</returns>
    /// <remarks>
    /// <para>
    /// A client error is not a gateway error: a block, a refused session owner and a lost session race are the caller's
    /// to fix, and a 502 would say "upstream is broken" and steer the client toward retrying.
    /// </para>
    /// <para>
    /// Nothing goes uncaught here: a narrow filter would let real provider SDK exceptions
    /// leak into ASP.NET Core's generic handler and produce a bare 500. The exception's own message does not reach the
    /// caller unless it is one of the Tracon exceptions written for the caller; any other is logged with a correlation id
    /// and answered with the safe text.
    /// </para>
    /// </remarks>
    public static IResult DescribeFailure(Exception exception, Guid runId, HttpContext httpContext)
    {
        switch (exception)
        {
            case TraconContentBlockedException blocked:
                // 🚨 A block is a CLIENT error: the request was understood, but the policy did not let it through, and
                // retrying would not help. The ProblemDetails carries the guard and rule name; it does NOT carry the
                // blocked text (nor does the exception message).
                return Results.Problem(
                    title: "Content blocked",
                    detail: blocked.Message,
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["errorType"] = TraconContentBlockedException.ContentBlockedErrorType,
                        ["guard"] = blocked.GuardName,
                        ["rule"] = blocked.RuleName,
                        ["direction"] = blocked.Direction.ToString(),
                    });

            case TraconRunBudgetExceededException budget:
                // The run budget is Tracon's own policy: the request was understood and the run stopped at the
                // limit the deployment set. A 502 would say "upstream is broken" and steer the caller to the provider;
                // the message names the setting to raise.
                return Results.Problem(
                    title: "Run budget exhausted",
                    detail: budget.Message,
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["errorType"] = budget.ErrorType,
                    });

            case var stop when RunStopRefusal.Matches(stop):
                // The run ended at a stop of its own: the loop reached its ceiling with a criterion unsatisfied, the model's
                // answer was not the structured response the agent asked for, it was cut at the output limit, or the
                // provider's filter left nothing. The request was understood and the provider answered; a 502 would say
                // "upstream is broken" and send the caller to the wrong system. The run record holds the rest, so the
                // answer names the run.
                var unmet = (TraconException)exception;

                return Results.Problem(
                    title: RunStopRefusal.Title(exception),
                    detail: unmet.Message,
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["errorType"] = unmet.ErrorType,
                        ["runId"] = runId,
                    });

            case TraconSessionOwnerRequiredException ownerRequired:
                // 🚨 403, not 500: session ownership is on and the deployment asked for exactly this refusal, so it is a
                // policy decision and not a fault. Not 401 either - the caller cleared the endpoint's own role policy
                // and is authenticated as far as ASP.NET Core is concerned; what is missing is an identity the
                // attribution pipeline can name as the session's owner.
                return Results.Problem(
                    title: "Session owner required",
                    detail: ownerRequired.Message,
                    statusCode: StatusCodes.Status403Forbidden,
                    extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["errorType"] = TraconSessionOwnerRequiredException.SessionOwnerRequiredErrorType,
                    });

            case TraconSessionConflictException conflict:
                // When two concurrent initial requests arrive for the same NEW session, the loser lands
                // here. A 502 would say "upstream is broken"; the actual cause is a client-side race condition - a 409
                // and a short retry are the correct fix.
                return Results.Problem(
                    title: "Session conflict",
                    detail: conflict.Message,
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["errorType"] = TraconSessionConflictException.SessionConflictErrorType,
                    });

            default:
                var failure = LogFailure(exception, runId, httpContext, streaming: false);

                return Results.Problem(
                    title: "Agent run failed",
                    detail: failure.Message,
                    statusCode: StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// Logs the failure of a run whose response has already begun and returns what the caller may be told.
    /// </summary>
    /// <param name="exception">What the run raised.</param>
    /// <param name="runId">The run, for the log line.</param>
    /// <param name="httpContext">The request, for the logger.</param>
    /// <returns>The exception type name and the safe text carrying a correlation id.</returns>
    /// <remarks>
    /// The status line and the headers are on the wire already, so the failure can only be told inside the
    /// stream. Nothing goes uncaught: a provider SDK exception that derives straight from <see cref="Exception"/> would
    /// otherwise close the connection WITHOUT telling the client, which would take it for a silent success.
    /// </remarks>
    public static (string Type, string Message) DescribeStreamFailure(Exception exception, Guid runId, HttpContext httpContext)
        => LogFailure(exception, runId, httpContext, streaming: true);

    private static (string Type, string Message) LogFailure(Exception exception, Guid runId, HttpContext httpContext, bool streaming)
    {
        var correlationId = SafeErrorText.NewCorrelationId();
        var logger = httpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Tracon.AgentEndpoints");

        if (streaming)
        {
            logger.LogError(exception, "Streaming agent run {RunId} failed. (ref: {CorrelationId})", runId, correlationId);
        }
        else
        {
            logger.LogError(exception, "Agent run {RunId} failed. (ref: {CorrelationId})", runId, correlationId);
        }

        return (exception.GetType().Name, SafeErrorText.ForPersistence(exception, correlationId));
    }
}

/// <summary>The outcome of <see cref="AgentTurnService.PrepareAsync"/>.</summary>
internal readonly struct TurnPreparation
{
    private TurnPreparation(PreparedTurn? turn, IResult? problem)
    {
        Turn = turn;
        Problem = problem;
    }

    /// <summary>Gets the turn that is ready to run; <see langword="null"/> when the request was refused.</summary>
    public PreparedTurn? Turn { get; }

    /// <summary>Gets the refusal to answer with; <see langword="null"/> when the turn is ready.</summary>
    public IResult? Problem { get; }

    /// <summary>Creates the outcome of a turn that is ready to run.</summary>
    /// <param name="turn">The turn.</param>
    /// <returns>The outcome.</returns>
    public static TurnPreparation Ready(PreparedTurn turn) => new(turn, null);

    /// <summary>Creates the outcome of a refused request.</summary>
    /// <param name="problem">The refusal.</param>
    /// <returns>The outcome.</returns>
    public static TurnPreparation Refused(IResult problem) => new(null, problem);
}

/// <summary>
/// A pending tool approval, as the <c>approvals</c> SSE frame announces it: the request and how to show it.
/// </summary>
/// <param name="RequestId">The approval request's identity.</param>
/// <param name="ToolName">The tool the call waits to run.</param>
/// <param name="EntityType">The kind of entity the call acts on, when the tool names one.</param>
/// <param name="EntityId">The entity's identity.</param>
/// <param name="EntityName">The entity's display name.</param>
/// <param name="Message">The text the approval is shown with.</param>
internal sealed record PendingApprovalAnnouncement(
    string RequestId,
    string ToolName,
    string? EntityType,
    string? EntityId,
    string? EntityName,
    string? Message);

/// <summary>
/// The <c>inputs</c> SSE frame (and the <c>inputs</c> member of the non-streaming body): one request for user input that
/// suspended a tool call, sent right before <c>done</c>.
/// </summary>
/// <param name="RequestId">The request's identity.</param>
/// <param name="ToolName">The tool whose call is suspended.</param>
/// <param name="ServerName">The MCP server that asked.</param>
/// <param name="Message">What the server asks the user.</param>
/// <param name="RequestedSchema">The flat schema of the fields the server asked for.</param>
internal sealed record PendingToolInputAnnouncement(
    string RequestId,
    string ToolName,
    string ServerName,
    string Message,
    JsonElement RequestedSchema)
{
    /// <summary>Converts the pending requests of a run.</summary>
    /// <param name="pending">The requests.</param>
    /// <returns>The announcements, in order.</returns>
    public static PendingToolInputAnnouncement[] From(IReadOnlyList<PendingToolInput> pending)
        => [.. pending.Select(static input => new PendingToolInputAnnouncement(
            input.RequestId,
            input.ToolName,
            input.ServerName,
            input.Message,
            input.RequestedSchema))];
}

/// <summary>
/// A run request whose agent is resolved and whose answers are matched: everything needed to open the session, build the
/// messages and start the run.
/// </summary>
/// <param name="agent">The resolved agent.</param>
/// <param name="agentName">The agent name.</param>
/// <param name="request">The run request.</param>
/// <param name="attachments">The request's attachments, ownership checked.</param>
/// <param name="prefix">The path prefix attachment references are built with.</param>
/// <param name="runId">The identity the run is recorded under.</param>
/// <param name="assignment">The experiment arm the run was assigned to, if any.</param>
/// <param name="parameterValues">The agent parameter values the run records, defaults included.</param>
/// <param name="surface">The surface the request came in on, when it is not the management API's run endpoint.</param>
/// <param name="parameterSource">Who supplied the parameter values; a tool of the run reads it with them.</param>
internal sealed class PreparedTurn(
    Microsoft.Agents.AI.AIAgent agent,
    string agentName,
    AgentRunRequest request,
    IReadOnlyList<AttachmentDescriptor> attachments,
    string prefix,
    Guid runId,
    ExperimentAssignment? assignment,
    IReadOnlyDictionary<string, string>? parameterValues,
    string? surface,
    ParameterValueSource parameterSource)
{
    /// <summary>Gets the resolved agent.</summary>
    public Microsoft.Agents.AI.AIAgent Agent => agent;

    /// <summary>Gets the agent name.</summary>
    public string AgentName => agentName;

    /// <summary>Gets the run request.</summary>
    public AgentRunRequest Request => request;

    /// <summary>Gets the identity the run is recorded under.</summary>
    public Guid RunId => runId;

    /// <summary>
    /// Opens the session the request names and builds the messages the run starts with.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The turn, ready to run.</returns>
    /// <exception cref="TraconSessionOwnerRequiredException">Session ownership is on and no identity could own a new session.</exception>
    /// <exception cref="TraconSessionConflictException">A concurrent request created the same new session first.</exception>
    /// <exception cref="TraconException">An audit row of an answer could not be written; no answer was applied.</exception>
    /// <remarks>
    /// A request without a <c>sessionId</c> opens no session: the run is sessionless and carries no history.
    /// </remarks>
    public async ValueTask<OpenedTurn> OpenAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        Microsoft.Agents.AI.AgentSession? session = null;

        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            session = await httpContext.RequestServices.GetRequiredService<AgentSessionManager>()
                .GetOrCreateSessionAsync(agent, request.SessionId, cancellationToken)
                .ConfigureAwait(false);
        }

        var (messages, inputAnswers) = await BuildMessagesAsync(httpContext, session, cancellationToken).ConfigureAwait(false);

        return new OpenedTurn(this, session, messages, inputAnswers);
    }

    /// <summary>
    /// Creates the options the run starts with: the run's identity, its experiment arm, its parameter values, and the
    /// hooks that publish what the run waits for.
    /// </summary>
    /// <param name="session">The open session; a run without one cannot be answered later, so it offers no tool input.</param>
    /// <param name="inputAnswers">The answers the replayed tool calls read, from <see cref="BuildMessagesAsync"/>.</param>
    /// <param name="onPendingApprovals">
    /// Called right before the run publishes the tool approvals it waits for; <see langword="null"/> when the surface does
    /// not announce them. A run without a session has nothing to announce: nobody can answer it.
    /// </param>
    /// <param name="onPendingInputs">Called right before the run publishes the tool inputs it waits for.</param>
    /// <param name="onLoopIteration">
    /// Called with each loop iteration event right after the run recorded it; <see langword="null"/> when the surface does
    /// not mirror them.
    /// </param>
    /// <param name="onClientCallWithheld">
    /// Called with each <see cref="RunEventCustomTypes.ClientCallWithheld"/> event right after the run recorded it;
    /// <see langword="null"/> when the surface does not mirror them.
    /// </param>
    /// <returns>The run options.</returns>
    internal TraconRunOptions CreateRunOptions(
        Microsoft.Agents.AI.AgentSession? session,
        IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? inputAnswers,
        Func<IReadOnlyList<PendingApprovalAnnouncement>, CancellationToken, ValueTask>? onPendingApprovals,
        Func<IReadOnlyList<PendingToolInputAnnouncement>, CancellationToken, ValueTask>? onPendingInputs,
        Func<RunEvent, CancellationToken, ValueTask>? onLoopIteration,
        Func<RunEvent, CancellationToken, ValueTask>? onClientCallWithheld)
        => new()
        {
            RunId = runId,
            AgentVersion = assignment?.Version,
            ExperimentId = assignment?.ExperimentId,
            Variant = assignment?.Variant,
            ParameterValues = parameterValues,

            // Always said, whatever carried the values to the agent: an agent the catalog compiled for them keeps them in a
            // marker, and a marker alone reads as the embedding code's own call.
            ParameterSource = parameterSource,

            // The agent was resolved with this culture; the sub-agents it calls resolve with it too.
            Culture = request.Culture,

            // This is the ONLY delivery path for a synchronous run's tool-approval presentation - the queue
            // path's mailbox (GET /api/approvals/pending) does not exist for a run started without 'Prefer: respond-async',
            // and the updates carry MAF's own ToolApprovalRequestContent verbatim, which has no field to carry a
            // presentation. The hook runs right before the stream's own end, which is how the console's approval card
            // learns an entity's name.
            BeforePendingApprovalIsPublished = onPendingApprovals is null
                ? null
                : async (producedMessages, presentations, hookCancellation) =>
                {
                    var requests = ChildRunApproval.CollectRequests(producedMessages);

                    // Without a session nobody can answer the approval; the run ends with an error instead of an
                    // approval card.
                    if (requests.Count == 0 || session is null)
                    {
                        return;
                    }

                    var announcements = requests
                        .Select(approval =>
                        {
                            var presentation = presentations.GetValueOrDefault(approval.RequestId);

                            return new PendingApprovalAnnouncement(
                                approval.RequestId,
                                approval.ToolCall is FunctionCallContent call ? call.Name : approval.ToolCall.CallId,
                                presentation?.EntityType,
                                presentation?.EntityId,
                                presentation?.EntityName,
                                presentation?.Message);
                        })
                        .ToArray();

                    await onPendingApprovals(announcements, hookCancellation).ConfigureAwait(false);
                },

            // A tool's MCP server asked the user for input. Only a run with a session can be answered (the
            // answer is the next turn of that session), so only such a run offers it; every other run's request is declined.
            AcceptsToolInput = session is not null,
            ToolInputAnswers = inputAnswers,
            BeforePendingToolInputIsPublished = onPendingInputs is null
                ? null
                : async (pendingInputs, hookCancellation) =>
                {
                    await onPendingInputs(PendingToolInputAnnouncement.From(pendingInputs), hookCancellation)
                        .ConfigureAwait(false);
                },

            // The loop's iteration events go to the surface that streams the run, between two iterations.
            AfterLoopIterationRecorded = onLoopIteration,

            // A client call the model's answer lost goes to the surface that streams the run, as the model call ends.
            AfterClientCallWithheldRecorded = onClientCallWithheld,
        };
    /// <summary>
    /// Writes the identities of the answers just built (<see cref="AnsweredInterrupts"/>) into the session and saves it, so that a
    /// request that repeats an answer a cancelled run had applied is refused instead of running the tool again.
    /// </summary>
    /// <remarks>
    /// The marker leaves the set when the stored history holds the answer, so the history is read once here to find those.
    /// A conflict (another request wrote the session after the claim) is the same <c>409</c> the claim reports.
    /// </remarks>
    private static async ValueTask MarkAnswersAsync(
        IServiceProvider services,
        Microsoft.Agents.AI.AIAgent agent,
        Microsoft.Agents.AI.AgentSession session,
        List<ChatMessage> messages,
        CancellationToken cancellationToken)
    {
        var applied = messages
            .SelectMany(static message => message.Contents)
            .OfType<ToolApprovalResponseContent>()
            .Select(static response => response.RequestId)
            .ToList();

        if (applied.Count == 0)
        {
            return;
        }

        var history = await ChatHistoryReader
            .ReadAsync(agent, session, services.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(), cancellationToken)
            .ConfigureAwait(false);

        var answeredInHistory = history
            .SelectMany(static message => message.Contents)
            .OfType<ToolApprovalResponseContent>()
            .Select(static response => response.RequestId)
            .ToHashSet(StringComparer.Ordinal);

        if (AnsweredInterrupts.Write(session, applied, answeredInHistory))
        {
            await services.GetRequiredService<AgentSessionManager>()
                .SaveSessionAsync(agent, session, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Builds the messages to send: approval responses, then client-side
    /// tool results, then the user message — whichever of these apply.
    /// </summary>
    /// <remarks>
    /// Both approval responses and tool results come BEFORE the user
    /// message. Microsoft Agent Framework cannot process a new user
    /// message without answering a pending call first; the reverse order
    /// would leave the model facing an unanswered call.
    /// </remarks>
    private async ValueTask<(List<ChatMessage> Messages, IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? InputAnswers)> BuildMessagesAsync(
        HttpContext httpContext,
        Microsoft.Agents.AI.AgentSession? session,
        CancellationToken cancellationToken)
    {
        var messages = new List<ChatMessage>(2);
        var services = httpContext.RequestServices;
        IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? inputAnswers = null;

        // 🚨 An answer to an interruption (an approval, a tool input, a client tool result) resumes a call that the session
        // history says is pending, and the session is written only when a run ends. Two requests that answer the same call
        // while both hold the same generation would both resume it: the tool runs twice and the later save reports a
        // conflict after the fact. The request that takes the generation first goes on; the other one is refused here,
        // before it applies a decision, writes an audit row or runs anything.
        if (session is not null && (request.Approvals.Count > 0 || request.ToolResults.Count > 0 || request.InputResponses.Count > 0))
        {
            await services.GetRequiredService<AgentSessionManager>()
                .ClaimSessionAsync(agent, session, cancellationToken)
                .ConfigureAwait(false);
        }

        if (request.Approvals.Count > 0 && session is not null)
        {
            var loggerFactory = services.GetRequiredService<ILoggerFactory>();

            var approvalMessage = await ToolApprovalResolver.BuildResponseMessageAsync(
                request.Approvals,
                agent,
                agentName,
                session,
                services.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(),
                services.GetRequiredService<IToolApprovalRuleStore>(),
                services.GetRequiredService<ITenantContext>(),
                services.GetRequiredService<IToolRegistry>(),
                services.GetRequiredService<IAuditLog>(),
                services.GetRequiredService<IAuditActorResolver>(),
                loggerFactory.CreateLogger(typeof(ToolApprovalResolver).FullName!),
                services.GetRequiredService<TraconMetrics>(),
                services.GetService<TimeProvider>(),
                cancellationToken,
                surface).ConfigureAwait(false);

            if (approvalMessage is not null)
            {
                messages.Add(approvalMessage);
            }
        }

        // Re-matches results against pending calls (RunAsync already
        // validated this before the stream started — see the comment
        // there). A mismatch here means the pending call was answered or
        // removed between the two matches (a rare concurrent request);
        // the result is silently dropped rather than failing a run whose
        // headers may already be on the wire.
        if (request.ToolResults.Count > 0 && session is not null)
        {
            var loggerFactory = services.GetRequiredService<ILoggerFactory>();

            var match = await ClientToolResultResolver
                .MatchAsync(
                    request.ToolResults,
                    agent,
                    session,
                    services.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(),
                    services.GetRequiredService<IToolRegistry>(),
                    cancellationToken)
                .ConfigureAwait(false);

            if (match.Kind == ClientToolResultMatchKind.Success)
            {
                var toolResultsMessage = await ClientToolResultResolver.BuildResponseMessageAsync(
                    match.Matched,
                    services.GetRequiredService<ITenantContext>(),
                    services.GetRequiredService<IAuditLog>(),
                    services.GetRequiredService<IAuditActorResolver>(),
                    loggerFactory.CreateLogger(typeof(ClientToolResultResolver).FullName!),
                    services.GetRequiredService<TraconMetrics>(),
                    cancellationToken).ConfigureAwait(false);

                if (toolResultsMessage is not null)
                {
                    messages.Add(toolResultsMessage);
                }
            }
        }

        // Answers to a tool's request for input run the suspended tool call again; like
        // the two blocks above they come BEFORE the user message. Matching again here, after the
        // endpoint did, is side-effect free; a request answered in between is dropped like a tool
        // result is, because the headers may already be on the wire.
        if (request.InputResponses.Count > 0 && session is not null)
        {
            var loggerFactory = services.GetRequiredService<ILoggerFactory>();

            var inputMatch = await ToolInputResolver
                .MatchAsync(
                    request.InputResponses,
                    agent,
                    session,
                    services.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>(),
                    cancellationToken)
                .ConfigureAwait(false);

            if (inputMatch.Kind == ToolInputMatchKind.Success)
            {
                var continuation = await ToolInputResolver.BuildContinuationAsync(
                    inputMatch.Matched,
                    services.GetRequiredService<ITenantContext>(),
                    services.GetRequiredService<IAuditLog>(),
                    services.GetRequiredService<IAuditActorResolver>(),
                    loggerFactory.CreateLogger(typeof(ToolInputResolver).FullName!),
                    services.GetRequiredService<TraconMetrics>(),
                    services.GetService<TimeProvider>(),
                    cancellationToken).ConfigureAwait(false);

                messages.AddRange(continuation.Messages);

                if (continuation.Answers.Count > 0)
                {
                    inputAnswers = continuation.Answers;
                }
            }
        }

        // 🚨 What this request answered is written into the session NOW, before the run starts, and not only when the run ends:
        // a run whose client leaves is cancelled and saves nothing, and the stored history would still say the call is pending,
        // so the same answer sent again would run the tool a second time. Approvals and tool inputs only: a client tool
        // result answers a call that ran in the browser, and there is nothing on the server to protect.
        if (session is not null && (request.Approvals.Count > 0 || request.InputResponses.Count > 0))
        {
            await MarkAnswersAsync(services, agent, session, messages, cancellationToken).ConfigureAwait(false);
        }

        // 🚨 Documents are their own messages, added BEFORE the user's
        // message: each is wrapped in a delimiter and marked through
        // AIContent.AdditionalProperties (DocumentChannelMessageBuilder)
        // so the model - and the run record - can tell reference text
        // apart from the instructions and from the actual request.
        foreach (var document in request.Documents)
        {
            messages.Add(DocumentChannelMessageBuilder.Build(document));
        }

        var contents = new List<AIContent>();

        if (!string.IsNullOrWhiteSpace(request.Message))
        {
            contents.Add(new TextContent(request.Message));
        }

        // Binary content is NOT carried here: only a small UriContent reference
        // is added. The actual bytes are resolved right before the model
        // call, BEFORE being sent to the provider (see AttachmentResolvingChatClient).
        foreach (var attachment in attachments)
        {
            // The file's name travels with the reference; resolution hands it
            // to the model as DataContent.Name.
            contents.Add(new UriContent(AttachmentUriReference.Create(prefix, attachment.Id), attachment.MediaType)
            {
                AdditionalProperties = new() { [AttachmentUriReference.NameProperty] = attachment.FileName },
            });
        }

        if (contents.Count > 0)
        {
            messages.Add(new ChatMessage(ChatRole.User, contents));
        }

        return (messages, inputAnswers);
    }
}

/// <summary>
/// A <see cref="PreparedTurn"/> whose session is open and whose messages are built: what is left is to run it.
/// </summary>
internal sealed class OpenedTurn
{
    private readonly PreparedTurn _turn;
    private readonly Microsoft.Agents.AI.AgentSession? _session;
    private readonly List<ChatMessage> _messages;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? _inputAnswers;

    internal OpenedTurn(
        PreparedTurn turn,
        Microsoft.Agents.AI.AgentSession? session,
        List<ChatMessage> messages,
        IReadOnlyDictionary<string, IReadOnlyList<ToolInputAnswer>>? inputAnswers)
    {
        _turn = turn;
        _session = session;
        _messages = messages;
        _inputAnswers = inputAnswers;
    }

    /// <summary>Gets whether the run has a session. A run without one can never be answered later.</summary>
    public bool HasSession => _session is not null;

    /// <summary>Runs the turn and streams the agent's updates.</summary>
    /// <param name="onPendingApprovals">Called right before the run publishes the tool approvals it waits for; <see langword="null"/> when the surface does not announce them.</param>
    /// <param name="onPendingInputs">Called right before the run publishes the tool inputs it waits for.</param>
    /// <param name="onLoopIteration">Called with each loop iteration event right after the run recorded it; <see langword="null"/> when the surface does not mirror them.</param>
    /// <param name="onClientCallWithheld">Called with each event that records a client call the model's answer lost; <see langword="null"/> when the surface does not mirror them.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updates.</returns>
    public IAsyncEnumerable<Microsoft.Agents.AI.AgentResponseUpdate> RunStreamingAsync(
        Func<IReadOnlyList<PendingApprovalAnnouncement>, CancellationToken, ValueTask>? onPendingApprovals,
        Func<IReadOnlyList<PendingToolInputAnnouncement>, CancellationToken, ValueTask>? onPendingInputs,
        Func<RunEvent, CancellationToken, ValueTask>? onLoopIteration,
        Func<RunEvent, CancellationToken, ValueTask>? onClientCallWithheld,
        CancellationToken cancellationToken)
        => _turn.Agent.RunStreamingAsync(
            _messages,
            _session,
            _turn.CreateRunOptions(_session, _inputAnswers, onPendingApprovals, onPendingInputs, onLoopIteration, onClientCallWithheld),
            cancellationToken);

    /// <summary>Runs the turn to its end.</summary>
    /// <param name="onPendingInputs">Called right before the run publishes the tool inputs it waits for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The agent's response.</returns>
    public Task<Microsoft.Agents.AI.AgentResponse> RunAsync(
        Func<IReadOnlyList<PendingToolInputAnnouncement>, CancellationToken, ValueTask>? onPendingInputs,
        CancellationToken cancellationToken)
        => _turn.Agent.RunAsync(
            _messages,
            _session,
            _turn.CreateRunOptions(_session, _inputAnswers, onPendingApprovals: null, onPendingInputs, onLoopIteration: null, onClientCallWithheld: null),
            cancellationToken);

    /// <summary>
    /// Keeps a turn the client canceled after the model began to answer, when the host asked for it
    /// (<c>Tracon:Sessions:KeepCanceledTurns</c>): the user's message and the text that had streamed.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="partialAnswer">The text that had streamed when the client went away.</param>
    /// <returns>The completion task. A failure to write is logged, never thrown: the turn is already over.</returns>
    public async ValueTask RecordCanceledTurnAsync(HttpContext httpContext, string? partialAnswer)
    {
        if (_session is null ||
            httpContext.RequestServices.GetService<Microsoft.Extensions.Options.IOptionsMonitor<TraconSessionOptions>>()
                is not { CurrentValue.KeepCanceledTurns: true })
        {
            return;
        }

        // Only what the user typed. An approval answer, a tool input answer and a tool result are sent as user messages too,
        // but they answer a call of an earlier turn: written alone they would hand the next turn an answer without the call
        // and result it belongs to.
        var asked = _messages
            .Where(static message => message.Role == ChatRole.User
                && message.Contents.Count > 0
                && message.Contents.All(static content => content is TextContent or DataContent or UriContent))
            .ToList();

        if (asked.Count == 0)
        {
            return;
        }

        try
        {
            await httpContext.RequestServices.GetRequiredService<AgentSessionManager>()
                .RecordCanceledTurnAsync(_turn.Agent, _session, asked, partialAnswer, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Every exception: no token governs this write (it runs after the request's own token was canceled, with
            // CancellationToken.None), so a timeout inside the store is a failure like any other, and a store that
            // fails (a database error is not one of Tracon's own exceptions) must not turn the end of a disconnected
            // request into a fault. Observability does not break functionality.
            AuthorizationGateDiagnostics.CreateLogger(httpContext, "Tracon.Sessions").LogWarning(
                exception,
                "The canceled turn of run '{RunId}' could not be written to the session history.",
                _turn.RunId);
        }
    }

    /// <summary>Saves the session after the run, recording a lost write race on the run before the exception goes on.</summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the session is saved; nothing happens for a run without a session.</returns>
    /// <exception cref="TraconSessionConflictException">The write lost a race.</exception>
    public ValueTask SaveSessionAsync(HttpContext httpContext, CancellationToken cancellationToken)
        => _session is null
            ? ValueTask.CompletedTask
            : AgentTurnService.SaveSessionRecordingConflictAsync(
                httpContext,
                httpContext.RequestServices.GetRequiredService<AgentSessionManager>(),
                _turn.Agent,
                _session,
                _turn.RunId,
                cancellationToken);
}
