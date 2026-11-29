using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// The job a due schedule queues takes the lane the host mapped the workflow to, unless the schedule names a lane of its
/// own.
/// </summary>
/// <remarks>
/// A schedule's lane is a lane the schedule's author chose; the default lane is the value every schedule carries when
/// nobody chose, so it does not hide the host's map for the workflow. The worker reaches the map through its container
/// and not through its constructor, so a host with no workflow engine registers none and the schedule's own lane stands.
/// </remarks>
public sealed class JobWorkerScheduledWorkflowLaneTests
{
    [Fact]
    public async Task A_workflow_schedule_left_in_the_default_lane_queues_its_job_in_the_lane_the_host_mapped_the_workflow_to()
    {
        var job = await DispatchAsync(
            new FixedLanes(("render-episode", "media-generation")),
            schedule => schedule with { HandlerKey = JobHandlerKeys.Workflow, TargetName = "render-episode" });

        job.Lane.ShouldBe("media-generation");
    }

    [Fact]
    public async Task A_lane_the_schedule_names_wins_over_the_hosts_map()
    {
        var job = await DispatchAsync(
            new FixedLanes(("render-episode", "media-generation")),
            schedule => schedule with { HandlerKey = JobHandlerKeys.Workflow, TargetName = "render-episode", Lane = "batch" });

        job.Lane.ShouldBe("batch");
    }

    [Fact]
    public async Task A_workflow_the_host_did_not_map_and_a_schedule_of_another_handler_keep_the_default_lane()
    {
        var unmapped = await DispatchAsync(
            new FixedLanes(("render-episode", "media-generation")),
            schedule => schedule with { HandlerKey = JobHandlerKeys.Workflow, TargetName = "check-session" });
        var otherHandler = await DispatchAsync(
            new FixedLanes(("summarizer", "media-generation")),
            schedule => schedule with { HandlerKey = JobHandlerKeys.AgentBatch, TargetName = "summarizer" });

        unmapped.Lane.ShouldBe(JobLanes.Default);
        otherHandler.Lane.ShouldBe(JobLanes.Default, "a map of workflows reaches workflow schedules and no other");
    }

    [Fact]
    public async Task A_host_with_no_workflow_engine_leaves_the_schedules_lane_as_it_is()
    {
        var job = await DispatchAsync(
            workflowLanes: null,
            schedule => schedule with { HandlerKey = JobHandlerKeys.Workflow, TargetName = "render-episode" });

        job.Lane.ShouldBe(JobLanes.Default);
    }

    private static async Task<JobRecord> DispatchAsync(IWorkflowLaneSource? workflowLanes, Func<JobSchedule, JobSchedule> shape)
    {
        var jobs = new InMemoryJobStore();
        var schedules = new InMemoryJobScheduleStore();
        var now = DateTimeOffset.UtcNow;

        await schedules.SaveAsync(
            shape(new JobSchedule
            {
                TenantId = "tenant-a",
                Name = "nightly",
                HandlerKey = JobHandlerKeys.Workflow,
                TargetName = "render-episode",
                Cron = "*/5 * * * *",
                Enabled = true,
                NextRunAt = now.AddMinutes(-1),
                CreatedAt = now,
                UpdatedAt = now,
            }),
            TestContext.Current.CancellationToken);

        // A key the schedule's handler is registered under; the worker never leases the job, it is read as it was queued.
        using var host = TestJobHandlerHost.With(
            services =>
            {
                if (workflowLanes is not null)
                {
                    services.AddSingleton(workflowLanes);
                }
            },
            (JobHandlerKeys.Workflow, typeof(IdleHandler)),
            (JobHandlerKeys.AgentBatch, typeof(IdleHandler)));

        using var worker = new JobWorkerBackgroundService(
            jobs,
            schedules,
            host.Registry,
            host.Scopes,
            new StaticOptionsMonitor<TraconSchedulingOptions>(new TraconSchedulingOptions
            {
                MaxConcurrentJobs = 1,
                PollInterval = TimeSpan.FromMilliseconds(5),

                // Serves a lane nothing is queued in, so the queued job stays as the schedule wrote it.
                Lanes = ["not-used"],
            }),
            new SchemaReadyGate([]),
            new NotDraining(),
            logger: NullLogger<JobWorkerBackgroundService>.Instance);

        await worker.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var queued = await WaitUntil.ValueAsync(
                () => jobs.QueryAsync(new JobQuery { TenantId = "tenant-a" }, TestContext.Current.CancellationToken).AsTask(),
                static found => found.Count > 0,
                "the due schedule to queue its job");

            return queued[0];
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private sealed class FixedLanes(params (string Workflow, string Lane)[] map) : IWorkflowLaneSource
    {
        public string? LaneOf(string workflowName) => map.FirstOrDefault(pair => string.Equals(pair.Workflow, workflowName, StringComparison.Ordinal)).Lane;
    }

    private sealed class IdleHandler : IJobHandler
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default) => default;
    }

    private sealed class NotDraining : ITraconDrainState
    {
        public bool IsDraining => false;
    }
}
