namespace Tracon;

/// <summary>
/// Names the lane the host maps a workflow's queued jobs to.
/// </summary>
/// <remarks>
/// <c>internal</c> for the reason <see cref="IJobTenantCapSource"/> is: the map is a setting of the workflow engine
/// (<c>Tracon:Workflows:LaneByWorkflow</c>, in <c>Tracon.Workflows</c>), and the code that writes a queued workflow job
/// (<c>Tracon.Core</c>) cannot see that package. A host without the engine registers no source, and every queued job
/// takes the lane the scheduling settings give its handler key.
/// </remarks>
internal interface IWorkflowLaneSource
{
    /// <summary>Gets the lane the host maps a workflow to.</summary>
    /// <param name="workflowName">The workflow's name, as the host wrote it in the map.</param>
    /// <returns>The lane; <see langword="null"/> when the host maps the workflow to none.</returns>
    string? LaneOf(string workflowName);
}
