using Microsoft.Extensions.Logging;

namespace Tracon;

// Records the tool invocations and the non-token usage of the run.
public sealed partial class RunEventWriter
{
    /// <summary>
    /// Records a completed tool invocation.
    /// </summary>
    /// <param name="invocation">The invocation summary.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// Separate from the event stream: events <em>narrate</em> the
    /// invocation, this record <em>measures</em> it. Its failure is swallowed
    /// the same way as an event write.
    /// </remarks>
    internal async ValueTask RecordToolInvocationAsync(
        ToolInvocationRecord invocation,
        CancellationToken cancellationToken = default)
    {
        if (IsDisabled)
        {
            return;
        }

        try
        {
            await _store.RecordToolInvocationAsync(invocation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            Disable(ex, RunRecordingStages.ToolInvocation);
        }
    }

    /// <summary>
    /// Records one non-token item a workflow function node reported.
    /// </summary>
    /// <param name="record">The item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// Written the moment the node reports it and not cancelled with the run: the work
    /// was done and the provider billed it, so a run that is cancelled one line later
    /// keeps the item. Its failure is swallowed the same way as an event write.
    /// </remarks>
    internal async ValueTask RecordNonTokenUsageAsync(
        NonTokenUsageRecord record,
        CancellationToken cancellationToken = default)
    {
        if (IsDisabled)
        {
            return;
        }

        try
        {
            await _store.RecordNonTokenUsageAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            Disable(ex, RunRecordingStages.NonTokenUsage);
        }
    }

    /// <summary>Logs an item a function node reported that cannot be recorded.</summary>
    /// <param name="nodeName">The reporting node, or <see langword="null"/> when unknown.</param>
    /// <param name="reason">Why the item was refused.</param>
    internal void LogNonTokenUsageRefused(string? nodeName, string reason)
        => _logger.LogWarning(
            "Run {RunId} refused a non-token usage item reported by node {Node}: {Reason} The item is not recorded and not counted.",
            RunId,
            nodeName ?? "(none)",
            reason);

    /// <summary>Logs an item a function node reported after its run's total was already read.</summary>
    /// <param name="nodeName">The reporting node, or <see langword="null"/> when unknown.</param>
    internal void LogNonTokenUsageLate(string? nodeName)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Node {Node} of run {RunId} reported a non-token usage item after the run's total was written. " +
                "The item is kept in the run's detail; the run's total, its quota entry and its budget do not include it.",
                nodeName ?? "(none)",
                RunId);
        }
    }

    /// <summary>
    /// Writes the settled outcome of a call whose timeout had already been
    /// reported onto that call's existing record.
    /// </summary>
    /// <param name="completion">The settled outcome.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when a record was updated.</returns>
    /// <remarks>
    /// This runs AFTER the run has been completed, on the continuation of a
    /// call the timeout stopped waiting for. It takes no cancellation from the
    /// run: the run's own token is already cancelled by the time a late call
    /// settles, and honouring it would throw the measurement away exactly when
    /// it matters. Its failure is swallowed like every other recording write.
    /// </remarks>
    internal async ValueTask<bool> CompleteLateToolInvocationAsync(
        LateToolCompletion completion,
        CancellationToken cancellationToken = default)
    {
        if (IsDisabled)
        {
            return false;
        }

        try
        {
            return await _store
                .CompleteLateToolInvocationAsync(completion, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            Disable(ex, RunRecordingStages.ToolInvocation);

            return false;
        }
    }
}
