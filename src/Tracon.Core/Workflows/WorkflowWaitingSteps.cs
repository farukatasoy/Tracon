using System.Text;
using System.Text.Json;

namespace Tracon;

/// <summary>
/// Closes the steps of a workflow run that wait for a tool approval nobody answered, when the run that holds them is
/// closed by something other than its own engine.
/// </summary>
/// <remarks>
/// <para>
/// A step that waits for a tool approval is a run of its own, <see cref="RunStatus.AwaitingApproval"/>, under the workflow
/// run. It would stay that way for good though the workflow that waited for it ended: the expiry of a request closes
/// the workflow <see cref="RunStatus.Failed"/>, and the cancel of a waiting workflow closes it
/// <see cref="RunStatus.Canceled"/>. Both close the steps with the status and the error they close the workflow with.
/// </para>
/// <para>
/// A step whose approval WAS answered is left as it is: the answer continued on a new run, and an answered run stays in the
/// state it closed with. A run can hold both - two agents of a concurrent workflow ask at once and one of them is answered -
/// so each step is matched to its own request: the step's closing event names the tool call's request id, and the
/// workflow's request id ends with it. A step that cannot be matched is left alone. The event names that id with
/// <c>RecordToolPayloads</c> off too.
/// </para>
/// <para>
/// The steps are read through the ambient tenant: the caller opens the run's tenant first
/// (<see cref="AmbientTenantScope"/>), as both callers do for every other read of the run.
/// </para>
/// </remarks>
internal static class WorkflowWaitingSteps
{
    /// <summary>The most steps of one run that are closed in a call; a run holds a step for each agent of a pattern.</summary>
    private const int StepLimit = 100;

    /// <summary>Closes the waiting steps of the workflow run whose approval nobody answered.</summary>
    /// <param name="runs">The run store the steps are read from.</param>
    /// <param name="closure">Closes each step and tells the sinks.</param>
    /// <param name="tenantId">The tenant of the workflow run.</param>
    /// <param name="runId">The workflow run.</param>
    /// <param name="rows">The request rows of the workflow run, answered or not.</param>
    /// <param name="status">How the steps end: the status the workflow run closes with.</param>
    /// <param name="error">The error the steps carry: the one the workflow run closes with; <see langword="null"/> when it closes with none.</param>
    /// <param name="cancelRequestedAt">
    /// When somebody asked for the cancellation that closes the steps: written on each step's row before it closes, as on the
    /// workflow run's own. <see langword="null"/> for a close nobody asked for (an expiry).
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task. A store that refuses fails the call, and the caller tries again.</returns>
    public static async ValueTask CloseAsync(
        IRunStore runs,
        RunClosure closure,
        string tenantId,
        Guid runId,
        IReadOnlyList<WorkflowRequestRecord> rows,
        RunStatus status,
        RunError? error,
        DateTimeOffset? cancelRequestedAt,
        CancellationToken cancellationToken)
    {
        var steps = await runs
            .QueryRunsAsync(
                new RunQuery { ParentRunId = runId, Statuses = [RunStatus.AwaitingApproval], Take = StepLimit },
                cancellationToken)
            .ConfigureAwait(false);

        var unanswered = rows.Where(static row => row.AnsweredAt is null).Select(static row => row.RequestId).ToList();

        foreach (var step in steps)
        {
            if (!await WaitsOnAsync(runs, step.Id, unanswered, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            // A record of who asked, not the close: the store keeps the first time, and a step that ended meanwhile is left
            // to the close below, which finds that out itself.
            if (cancelRequestedAt is { } requestedAt)
            {
                await runs.RequestCancellationAsync(step.Id, tenantId, requestedAt, cancellationToken).ConfigureAwait(false);
            }

            // The closer writes the step's usage and cost back from the row: the closing write replaces them.
            await closure.CloseAsync(
                new RunClosureRequest
                {
                    RunId = step.Id,
                    TenantId = tenantId,
                    Status = status,
                    Error = error,
                    Row = step,
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reports whether the step waits on one of the workflow requests nobody answered: the request id its closing
    /// event names ends the workflow request's id.
    /// </summary>
    private static async ValueTask<bool> WaitsOnAsync(
        IRunStore runs,
        Guid stepId,
        List<string> unansweredRequestIds,
        CancellationToken cancellationToken)
    {
        await foreach (var runEvent in runs.ReadEventsAsync(stepId, 0, cancellationToken).ConfigureAwait(false))
        {
            if (runEvent.Type == RunEventType.RunAwaitingInput &&
                runEvent.Payload is { Length: > 0 } payload &&
                Names(payload, unansweredRequestIds))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reports whether a closing payload names one of the requests.</summary>
    /// <remarks>
    /// The payload is cut at <c>MaxPayloadLength</c> like any other, and what a presenter resolved can take it past
    /// that, so it is not read as one document: it is read token by token up to the cut. Each entry writes its
    /// <c>requestId</c> first, and an id the cut split is not read.
    /// </remarks>
    private static bool Names(string payload, List<string> unansweredRequestIds)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(payload), isFinalBlock: false, state: default);
        var atRequestId = false;

        try
        {
            while (reader.Read())
            {
                if (atRequestId &&
                    reader.TokenType == JsonTokenType.String &&
                    reader.GetString() is { Length: > 0 } toolRequestId &&
                    unansweredRequestIds.Exists(unanswered => unanswered.EndsWith(":" + toolRequestId, StringComparison.Ordinal)))
                {
                    return true;
                }

                atRequestId = reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("requestId"u8);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // The cut can land between tokens. What cannot be read names no request: the step is left as it is.
        }

        return false;
    }
}
