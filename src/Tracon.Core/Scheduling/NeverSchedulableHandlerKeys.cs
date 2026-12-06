namespace Tracon;

/// <summary>
/// The built-in handler keys no schedule may fire: each carries ONE run that was checked when it was queued.
/// </summary>
/// <remarks>
/// <para>
/// A queued workflow run (<see cref="JobHandlerKeys.WorkflowRun"/>) and a queued agent run
/// (<see cref="JobHandlerKeys.AgentRun"/>) name their run in the payload, and the gates ran when the request queued it. A
/// resumed approval (<see cref="JobHandlerKeys.ApprovalResume"/>) and a continued run
/// (<see cref="JobHandlerKeys.RunContinuation"/>) replay the identity of the run their payload names. A schedule would replay
/// a hand-written payload past every gate, run the same single run again on each firing, and spend under the identity of
/// whoever owned that run.
/// </para>
/// <para>
/// The scheduling endpoint refuses these keys before it reads the allow-list, so no
/// <see cref="TraconSchedulingOptions.HttpSchedulableHandlerKeys"/> entry opens them; a trigger by hand refuses a schedule
/// that names one; and the worker never queues a job from such a schedule, however the row was written. Code queues these
/// jobs through <see cref="IJobDispatcher"/>, which this list does not touch.
/// </para>
/// </remarks>
internal static class NeverSchedulableHandlerKeys
{
    /// <summary>Gets the keys, in the order the refusal text lists them.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        JobHandlerKeys.WorkflowRun,
        JobHandlerKeys.AgentRun,
        JobHandlerKeys.ApprovalResume,
        JobHandlerKeys.RunContinuation,
    ];

    /// <summary>Gets whether a schedule may never fire <paramref name="handlerKey"/>.</summary>
    /// <param name="handlerKey">The schedule's handler key.</param>
    /// <returns><see langword="true"/> for the four keys in <see cref="All"/>.</returns>
    public static bool Contains(string? handlerKey)
        => handlerKey is not null && All.Contains(handlerKey, StringComparer.Ordinal);

    /// <summary>Says why a key cannot be scheduled, and what to schedule instead.</summary>
    /// <param name="handlerKey">One of the keys in <see cref="All"/>.</param>
    /// <returns>The refusal text.</returns>
    public static string Refusal(string handlerKey) => handlerKey switch
    {
        JobHandlerKeys.WorkflowRun =>
            $"'{handlerKey}' cannot be scheduled: it carries one queued workflow run, which is " +
            "checked when it is queued. Schedule 'tracon.workflow' to run a workflow on a schedule.",
        JobHandlerKeys.AgentRun =>
            $"'{handlerKey}' cannot be scheduled: it carries one queued agent run, which is checked when it is queued. " +
            "Schedule 'tracon.agent-batch' to run an agent on a schedule.",
        _ =>
            $"'{handlerKey}' cannot be scheduled: it is queued by Tracon itself and continues one run.",
    };
}
