namespace Tracon;

/// <summary>What a run's own history can prove about an answer it may have given a workflow.</summary>
internal static class WorkflowAnswerEvidence
{
    /// <summary>
    /// Whether the history of a run proves that its engine never started it, so the run cannot have given the workflow an
    /// answer.
    /// </summary>
    /// <param name="runs">The run store.</param>
    /// <param name="runId">The run.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> only when the history proves it.</returns>
    /// <remarks>
    /// <para>
    /// The proof is positive. The history is there from its first event on, and it holds neither
    /// <see cref="RunEventType.RunStarted"/>, which the engine writes first, nor
    /// <see cref="RunEventType.WorkflowResponseApplied"/>, which it writes before it delivers an answer. A run closed before
    /// it started holds its closing event alone.
    /// </para>
    /// <para>
    /// A run with no history, or one whose first events were removed, proves nothing: recording is best-effort, a run whose
    /// recording failed goes on and can deliver, and retention removes events by their age.
    /// </para>
    /// </remarks>
    public static async ValueTask<bool> ProvesNeverStartedAsync(IRunStore runs, Guid runId, CancellationToken cancellationToken)
    {
        var seen = false;

        await foreach (var runEvent in runs.ReadEventsAsync(runId, 0, cancellationToken).ConfigureAwait(false))
        {
            if ((!seen && runEvent.Sequence != 0) ||
                runEvent.Type is RunEventType.RunStarted or RunEventType.WorkflowResponseApplied)
            {
                return false;
            }

            seen = true;
        }

        return seen;
    }
}
