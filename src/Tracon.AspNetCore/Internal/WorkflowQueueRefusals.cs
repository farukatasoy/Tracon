using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Tracon;

/// <summary>
/// Turns a refusal of the workflow queue (<see cref="TraconWorkflowQueueException"/>) into the problem the HTTP API
/// has always answered it with.
/// </summary>
/// <remarks>
/// The one place a refusal's kind becomes a status code. The service decides; the endpoints only say it: the title and
/// the detail are the refusal's own, and the status follows its <see cref="TraconWorkflowQueueException.Reason"/>.
/// </remarks>
internal static class WorkflowQueueRefusals
{
    /// <summary>Gets the HTTP status a kind of refusal is answered with.</summary>
    /// <param name="reason">The kind of refusal.</param>
    /// <returns>The status code.</returns>
    public static int StatusFor(WorkflowQueueRefusal reason)
        => reason switch
        {
            WorkflowQueueRefusal.NotFound => StatusCodes.Status404NotFound,
            WorkflowQueueRefusal.Invalid => StatusCodes.Status400BadRequest,
            WorkflowQueueRefusal.Conflict => StatusCodes.Status409Conflict,
            WorkflowQueueRefusal.NotSupported => StatusCodes.Status501NotImplemented,
            WorkflowQueueRefusal.Draining => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError,
        };

    /// <summary>Builds the problem response of a refusal.</summary>
    /// <param name="refusal">The refusal.</param>
    /// <returns>The problem.</returns>
    public static ProblemHttpResult ToProblem(this TraconWorkflowQueueException refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);

        return TypedResults.Problem(
            title: refusal.Title,
            detail: refusal.Message,
            statusCode: StatusFor(refusal.Reason));
    }
}
