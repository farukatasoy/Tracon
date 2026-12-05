using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Decides the <c>code</c> and the <c>message</c> of a <c>RUN_ERROR</c>: Tracon's own values, or the host's resolver's
/// (<see cref="TraconAGUIOptions.ResolveRunError"/>).
/// </summary>
internal sealed class AGUIRunErrors(
    Func<AGUIRunErrorContext, CancellationToken, ValueTask<AGUIRunError?>>? resolve,
    string agentName,
    string threadId)
{
    /// <summary>The log category a failed resolver is written under.</summary>
    internal const string LoggerCategory = "Tracon.AGUI";

    /// <summary>Logs the failure and returns what the event carries.</summary>
    /// <param name="exception">The failure.</param>
    /// <param name="runId">The Tracon run.</param>
    /// <param name="httpContext">The request.</param>
    /// <returns>The event's code and message.</returns>
    public async ValueTask<(string Code, string Message)> DescribeAsync(Exception exception, Guid runId, HttpContext httpContext)
    {
        var (code, message, correlationId) = AgentTurnService.DescribeStreamFailureWithReference(exception, runId, httpContext);

        if (resolve is null)
        {
            return (code, message);
        }

        var context = new AGUIRunErrorContext
        {
            AgentName = agentName,
            ThreadId = threadId,
            RunId = runId,
            User = httpContext.User ?? new ClaimsPrincipal(new ClaimsIdentity()),
            Exception = exception,
            ErrorType = (exception as TraconException)?.ErrorType,
            CorrelationId = correlationId,
            Code = code,
            Message = message,
        };

        AGUIRunError? decided;

        try
        {
            decided = await resolve(context, httpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception resolverFailure) when (resolverFailure is not OperationCanceledException || !httpContext.RequestAborted.IsCancellationRequested)
        {
            // The front end is told about the failure either way; a resolver that cannot decide leaves Tracon's text.
            httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger(LoggerCategory)
                .LogError(
                    resolverFailure,
                    "The RUN_ERROR resolver of agent {AgentName} failed for run {RunId}; the event carries Tracon's own text. (ref: {CorrelationId})",
                    agentName,
                    runId,
                    correlationId);

            return (code, message);
        }
        catch (OperationCanceledException)
        {
            // The client went away while the resolver ran: nobody is left to read the event, and nothing failed.
            return (code, message);
        }

        return (
            string.IsNullOrWhiteSpace(decided?.Code) ? code : decided.Code,
            string.IsNullOrWhiteSpace(decided?.Message) ? message : decided.Message);
    }
}
