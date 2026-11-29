using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Reports, once while the host starts, the workflows that <see cref="TraconWorkflowOptions.LaneByWorkflow"/> sends to a
/// lane the job worker of this process does not lease.
/// </summary>
/// <remarks>
/// <para>
/// A job waits in its lane until a worker that serves the lane leases it. A mapping to a lane nobody serves makes every run
/// of the workflow wait for a worker that may not exist, and nothing else says so: the run is <c>Queued</c>, the queue is
/// healthy and no error is written.
/// </para>
/// <para>
/// It speaks only for the process it runs in, and only while that process leases jobs: an API process that runs no worker
/// (<see cref="TraconSchedulingOptions.RunWorker"/> off) hands its jobs to workers in another process, whose settings it
/// cannot read. It never throws and never stops the host: a split deployment is a legitimate shape, so this is a warning
/// and not a rejection.
/// </para>
/// </remarks>
/// <param name="workflowOptions">The workflow settings, which carry the map.</param>
/// <param name="schedulingOptions">The scheduling settings, which say which lanes the worker leases.</param>
/// <param name="logger">The logger the warning is written to.</param>
internal sealed partial class WorkflowLaneCoverageWarningService(
    IOptions<TraconWorkflowOptions> workflowOptions,
    IOptions<TraconSchedulingOptions> schedulingOptions,
    ILogger<WorkflowLaneCoverageWarningService> logger) : ITraconStartupCheck
{
    /// <inheritdoc />
    public StartupCheckKind Kind => StartupCheckKind.Advisory;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!logger.IsEnabled(LogLevel.Warning))
        {
            return Task.CompletedTask;
        }

        var workflows = workflowOptions.Value;
        var scheduling = schedulingOptions.Value;

        // Nothing is queued while the engine is off, and a process with no worker leases nothing: another process's
        // settings decide there.
        if (!workflows.Enabled || !scheduling.Enabled || !scheduling.RunWorker)
        {
            return Task.CompletedTask;
        }

        var unserved = workflows.LaneByWorkflow
            .Where(pair => JobLanes.IsValidName(pair.Value) && !JobWorkerLaneCoverage.Serves(scheduling, pair.Value))
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => $"{pair.Key} -> {pair.Value}")
            .ToList();

        if (unserved.Count > 0)
        {
            UnservedLane(logger, unserved.Count, string.Join(", ", unserved));
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "{Count} workflow(s) of Tracon:Workflows:LaneByWorkflow are sent to a lane this process's job worker does not lease " +
                  "(Tracon:Scheduling:Lanes, Tracon:Scheduling:MaxConcurrentJobsPerLane): {Mappings}. A job waits in its lane " +
                  "until a worker that serves the lane runs; with no such worker the workflow is never run. Ignore this if " +
                  "another process serves the lane.")]
    private static partial void UnservedLane(ILogger logger, int count, string mappings);
}
