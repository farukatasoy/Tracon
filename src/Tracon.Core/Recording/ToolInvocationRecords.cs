using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The one place a <see cref="ToolInvocationRecord"/> for a call that went through the tool chain is put together, and the
/// one place a call's arguments are formatted for a record.
/// </summary>
/// <remarks>
/// Two paths write the row of such a call: the run recorder, from the messages of the model's answer or from the ledger when
/// the run closes (<see cref="ToolInvocationTracker"/>), and the outermost layer of the tool chain, the moment a call that
/// reported a measurement ends (<see cref="CallRecordingAIFunction"/>). Each field is assigned here once, so a field added to
/// the record is assigned on both paths or on neither; a field one path forgot would be its default, and the row of the same
/// call would read differently depending on which path wrote it.
/// </remarks>
internal static class ToolInvocationRecords
{
    /// <summary>Builds the row of a call that ended.</summary>
    /// <param name="runId">The run the call belongs to.</param>
    /// <param name="toolName">The tool's name, as the model called it.</param>
    /// <param name="callId">The call identity.</param>
    /// <param name="source">The tool's source; <see langword="null"/> when it is defined in code.</param>
    /// <param name="arguments">The formatted arguments (<see cref="FormatArguments"/>).</param>
    /// <param name="result">The result the tool-call loop read.</param>
    /// <param name="exception">The exception the call ended with, if it ended with one.</param>
    /// <param name="duration">How long the call took, when it is known.</param>
    /// <param name="createdAt">When the call ended.</param>
    /// <param name="tenantId">The expected tenant of the run.</param>
    /// <param name="usage">What the tools of the run measured; this call's measurement is taken from it.</param>
    /// <param name="authorization">The authorization decisions of the run; this call's denial is taken from it.</param>
    /// <param name="explainedFailures">The failures that became results; this call's failure is taken from it.</param>
    /// <returns>The row.</returns>
    /// <remarks>
    /// The three accumulators are TAKEN from, by call identity: the measurement, the denial and the explained failure of a
    /// call belong to its one row, and a second row built for the same call would find them gone.
    /// </remarks>
    internal static ToolInvocationRecord Create(
        Guid runId,
        string toolName,
        string callId,
        string? source,
        string? arguments,
        object? result,
        Exception? exception,
        TimeSpan? duration,
        DateTimeOffset createdAt,
        string? tenantId,
        ToolUsageAccumulator? usage,
        ToolAuthorizationAccumulator? authorization,
        ToolExplainedFailureAccumulator? explainedFailures)
    {
        // A call whose explanation became its RESULT carries no exception here:
        // that is the price of letting the model read why it failed. The record
        // must not read it as a success, so the failure travels beside the
        // result and is taken exactly once, by call identity.
        var failure = exception ?? explainedFailures?.TakeFailure(callId);

        return new ToolInvocationRecord
        {
            Id = TraconId.NewId(),
            RunId = runId,
            ToolName = toolName,
            ToolCallId = callId,
            Source = source,
            Arguments = arguments,
            Result = failure is null && ToolResultText.TryGetText(result, out var text) ? text : null,
            Duration = duration,
            Error = ToolFailureText.Get(failure),
            CreatedAt = createdAt,

            // The tool may have reported its own metric under the call
            // identity. The vast majority of calls carry no metric and the
            // field stays empty.
            Usage = usage?.Take(callId),

            // A denial returns a normal (non-exceptional) result, so it can
            // only be told apart from an ordinary success through this marker.
            AuthorizationDenied = authorization?.TakeDenied(callId) ?? false,

            // A timeout is an exception with a stable, known identity.
            TimedOut = failure is TraconToolTimeoutException,

            // Expected tenant stamp.
            TenantId = tenantId,
        };
    }

    /// <summary>Formats a call's arguments for its row and its start event.</summary>
    /// <param name="call">The call.</param>
    /// <returns>The arguments as <c>name=value</c> pairs, or <see langword="null"/> when the call has none.</returns>
    internal static string? FormatArguments(FunctionCallContent call)
    {
        ArgumentNullException.ThrowIfNull(call);

        if (call.Arguments is null || call.Arguments.Count == 0)
        {
            return null;
        }

        // The arguments are formatted by hand to stay AOT compatible; JSON serialization
        // that relies on reflection is not used.
        return string.Join(", ", call.Arguments.Select(static pair => $"{pair.Key}={pair.Value}"));
    }
}
