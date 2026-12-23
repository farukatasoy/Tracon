using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The finish reason each streamed agent answer of the super step in progress ended with.
/// </summary>
/// <remarks>
/// A ready-made pattern streams its agents, so a step's reason arrives on one of its updates, after its text. An agent can
/// report more than one reason in a step (a tool turn, then the answer); the last one is the answer's. The step is over
/// when its super step is, so the reasons are read out there, and once more when the stream ends without closing its last
/// super step. A step that asks its agent for the whole answer (<see cref="WorkflowAgentStepExecutor"/>) streams
/// nothing and raises <see cref="WorkflowStepIncompleteEvent"/> itself.
/// <para>
/// A step that fails has no notice: a cut or filtered answer that fails the step's run (a JSON answer that cannot be
/// parsed) streamed its reason first, and the failure says more. The step that asks for the whole answer throws before it
/// raises anything, so both say the same.
/// </para>
/// </remarks>
internal sealed class WorkflowStepReasons
{
    private readonly Dictionary<string, ChatFinishReason> _last = new(StringComparer.Ordinal);

    /// <summary>Keeps the reason a streamed update of an agent step reports, and drops a step that failed.</summary>
    /// <param name="workflowEvent">The event the engine raised.</param>
    public void Observe(WorkflowEvent workflowEvent)
    {
        if (workflowEvent is AgentResponseUpdateEvent { Update.FinishReason: { } reason } update &&
            WorkflowEventMapper.ResolveExecutorId(update) is { } executorId)
        {
            _last[executorId] = reason;
        }
        else if (workflowEvent is ExecutorFailedEvent failed)
        {
            _last.Remove(failed.ExecutorId);
        }
    }

    /// <summary>Returns the notice of every step whose answer is incomplete, and forgets what it held.</summary>
    /// <returns>The drafts, each for the writer's reserved path; empty when every answer is whole.</returns>
    public IReadOnlyList<RunEventDraft> TakeNotices()
    {
        if (_last.Count == 0)
        {
            return [];
        }

        var notices = new List<RunEventDraft>();

        foreach (var (executorId, reason) in _last)
        {
            if (FinishReasonDetectingChatClient.IsIncomplete(reason))
            {
                notices.Add(WorkflowEventMapper.DescribeIncompleteStep(executorId, reason));
            }
        }

        _last.Clear();

        return notices;
    }
}

/// <summary>
/// Raised by an agent step that asked its agent for the whole answer and got one that is cut off or filtered.
/// </summary>
/// <param name="executorId">The step.</param>
/// <param name="reason">The finish reason of the answer.</param>
internal sealed class WorkflowStepIncompleteEvent(string executorId, ChatFinishReason reason)
    : ExecutorEvent(executorId, reason.Value)
{
    /// <summary>Gets the finish reason of the answer.</summary>
    public ChatFinishReason Reason { get; } = reason;
}
