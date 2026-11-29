namespace Tracon;

/// <summary>
/// Answers whether the job worker of a process leases a lane, from the scheduling settings alone.
/// </summary>
/// <remarks>
/// The worker narrows what it leases by two settings: <see cref="TraconSchedulingOptions.Lanes"/> names the lanes it
/// serves, and a lane listed in <see cref="TraconSchedulingOptions.MaxConcurrentJobsPerLane"/> gets a budget of its own.
/// With the first absent and the second empty it leases every lane; with the first absent and the second not empty it
/// leases <see cref="JobLanes.Default"/> and the listed lanes only, because a plain include list cannot say "every lane
/// but these" (see <see cref="TraconSchedulingOptions.MaxConcurrentJobsPerLane"/>). A lane in <see cref="TraconSchedulingOptions.Lanes"/>
/// is served; a lane listed with a budget but outside <see cref="TraconSchedulingOptions.Lanes"/> is not.
/// </remarks>
internal static class JobWorkerLaneCoverage
{
    /// <summary>Whether the worker configured by <paramref name="options"/> leases jobs of <paramref name="lane"/>.</summary>
    /// <param name="options">The scheduling settings.</param>
    /// <param name="lane">The lane.</param>
    /// <returns><see langword="true"/> when a job in the lane is leased by this worker.</returns>
    /// <remarks>
    /// <see langword="false"/> is also the answer for a process that runs no worker at all: ask
    /// <see cref="TraconSchedulingOptions.RunWorker"/> first.
    /// </remarks>
    public static bool Serves(TraconSchedulingOptions options, string lane)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Lanes is { } subscribed)
        {
            return subscribed.Contains(lane, StringComparer.Ordinal);
        }

        if (options.MaxConcurrentJobsPerLane.Count == 0)
        {
            return true;
        }

        return string.Equals(lane, JobLanes.Default, StringComparison.Ordinal)
            || options.MaxConcurrentJobsPerLane.ContainsKey(lane);
    }
}
