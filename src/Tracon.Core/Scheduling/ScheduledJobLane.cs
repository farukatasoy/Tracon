namespace Tracon;

/// <summary>
/// The one rule for the lane a job made from a schedule is queued under, for the two ways a schedule makes a job: its cron
/// firing and <c>POST /api/schedules/{name}/trigger</c>.
/// </summary>
/// <remarks>
/// A lane the schedule names is an explicit choice and wins. The default lane is the "no choice" every schedule carries, so
/// it does not hide the host's map for a workflow (<c>Tracon:Workflows:LaneByWorkflow</c>): a schedule of the workflow key
/// left in the default lane takes the lane the host mapped its target to. Any other handler keeps the schedule's own lane.
/// </remarks>
internal static class ScheduledJobLane
{
    /// <summary>Whether the workflow map can change the lane of a job made from <paramref name="schedule"/>.</summary>
    /// <param name="schedule">The schedule.</param>
    /// <returns>
    /// <see langword="true"/> for a workflow schedule that names no lane of its own. A caller that has to build a scope to
    /// reach the map asks this first and builds none otherwise.
    /// </returns>
    public static bool UsesWorkflowMap(JobSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        return string.Equals(schedule.Lane, JobLanes.Default, StringComparison.Ordinal)
            && string.Equals(schedule.HandlerKey, JobHandlerKeys.Workflow, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(schedule.TargetName);
    }

    /// <summary>Decides the lane of a job made from <paramref name="schedule"/>.</summary>
    /// <param name="schedule">The schedule.</param>
    /// <param name="workflowLanes">The host's workflow-to-lane map; <see langword="null"/> when the workflow engine is not registered.</param>
    /// <returns>The lane to write on the job.</returns>
    public static string Of(JobSchedule schedule, IWorkflowLaneSource? workflowLanes)
        => UsesWorkflowMap(schedule) && workflowLanes?.LaneOf(schedule.TargetName) is { } mapped ? mapped : schedule.Lane;
}
