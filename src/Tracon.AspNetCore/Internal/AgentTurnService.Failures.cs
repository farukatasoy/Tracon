using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// AgentTurnService: session recording, drain checks, and failure formatting.
internal static partial class AgentTurnService
{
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
                        ["reason"] = blocked.Reason,
                        ["direction"] = blocked.Direction.ToString(),
                    });

            case TraconContentGuardException guard:
                // The content could not be inspected, so nothing went further. 503, not 502: the model provider is not
                // the broken part, and the same request can succeed once the guard's service answers again.
                return Results.Problem(
                    title: "Content guard failed",
                    detail: guard.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["errorType"] = guard.ErrorType,
                        ["guard"] = guard.GuardName,
                        ["runId"] = runId,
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
    /// <returns>
    /// The error code (the Tracon exception's <see cref="TraconException.ErrorType"/>, otherwise
    /// <see cref="TraconErrorTypes.InternalError"/>) and the safe text carrying a correlation id.
    /// </returns>
    /// <remarks>
    /// The status line and the headers are on the wire already, so the failure can only be told inside the
    /// stream. Nothing goes uncaught: a provider SDK exception that derives straight from <see cref="Exception"/> would
    /// otherwise close the connection WITHOUT telling the client, which would take it for a silent success.
    /// </remarks>
    public static (string Type, string Message) DescribeStreamFailure(Exception exception, Guid runId, HttpContext httpContext)
    {
        var (type, message, _) = DescribeStreamFailureWithReference(exception, runId, httpContext);

        return (type, message);
    }

    /// <summary>
    /// The same as <see cref="DescribeStreamFailure"/>, with the correlation reference the log line carries.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="runId">The run that failed.</param>
    /// <param name="httpContext">The request, for the logger.</param>
    /// <returns>The error code, the safe message and the correlation reference.</returns>
    public static (string Type, string Message, string CorrelationId) DescribeStreamFailureWithReference(
        Exception exception,
        Guid runId,
        HttpContext httpContext)
        => LogFailure(exception, runId, httpContext, streaming: true);

    private static (string Type, string Message, string CorrelationId) LogFailure(
        Exception exception,
        Guid runId,
        HttpContext httpContext,
        bool streaming)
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

        // The type a caller reads is a code. The .NET type name stays in the log line above: a driver's exception name
        // would tell the caller which database runs here.
        return (SafeErrorText.CodeOf(exception), SafeErrorText.ForPersistence(exception, correlationId), correlationId);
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
