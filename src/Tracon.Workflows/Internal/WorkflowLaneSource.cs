using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Gives the code that queues a workflow job the lane the host mapped the workflow to.
/// </summary>
/// <remarks>
/// The map is <see cref="TraconWorkflowOptions.LaneByWorkflow"/>. It is read when the host starts, like every setting of
/// the engine, so the lookup is a dictionary read and nothing else.
/// </remarks>
/// <param name="options">The workflow settings.</param>
internal sealed class WorkflowLaneSource(IOptions<TraconWorkflowOptions> options) : IWorkflowLaneSource
{
    /// <inheritdoc />
    public string? LaneOf(string workflowName)
        => options.Value.LaneByWorkflow.TryGetValue(workflowName, out var lane) ? lane : null;
}
