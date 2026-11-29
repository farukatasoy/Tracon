using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A host that maps a workflow to a lane keeps its heavy workflow from queueing its light one behind it: the lane a queued
/// job is written under, the order that decides it, what a resume and an answer keep, and the one thing HTTP cannot do.
/// </summary>
/// <remarks>
/// The cases run through the real container, the real queue service and the real job worker: the boundary is the job store
/// (the lane the job is written under) and the worker's lane budget (which job it leases first).
/// </remarks>
public sealed class WorkflowLaneTests
{
    private const string Media = "media-generation";
    private const string Pipeline = "pipeline";

    [Fact]
    public async Task A_workflow_mapped_to_a_lane_is_queued_in_it_and_an_unmapped_one_keeps_the_default_lane()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false, configureServices: services => MapWorkflows(services, (Recoverable, Media)));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var mapped = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });
        var unmapped = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Approval });

        (await JobAsync(host, mapped.RunId)).ShouldNotBeNull().Lane.ShouldBe(Media);
        (await JobAsync(host, unmapped.RunId)).ShouldNotBeNull().Lane.ShouldBe(JobLanes.Default);
    }

    [Fact]
    public async Task The_lane_of_the_call_beats_the_map_and_the_map_beats_the_handler_key_mapping()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureServices: services =>
            {
                MapWorkflows(services, (Recoverable, Media));
                services.Configure<TraconSchedulingOptions>(options => options.LaneByHandlerKey[JobHandlerKeys.WorkflowRun] = Pipeline);
            });
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var named = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Lane = "batch" });
        var mapped = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });
        var onlyKey = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Approval });

        (await JobAsync(host, named.RunId)).ShouldNotBeNull().Lane.ShouldBe("batch", "the host's own call is the most specific choice");
        (await JobAsync(host, mapped.RunId)).ShouldNotBeNull().Lane.ShouldBe(Media, "the workflow's map is more specific than its handler key's");
        (await JobAsync(host, onlyKey.RunId)).ShouldNotBeNull().Lane.ShouldBe(Pipeline, "a workflow the map does not name falls to the handler key mapping");
    }

    [Fact]
    public async Task A_call_that_names_the_default_lane_is_a_call_that_names_none()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false, configureServices: services => MapWorkflows(services, (Recoverable, Media)));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Lane = JobLanes.Default });

        (await JobAsync(host, queued.RunId)).ShouldNotBeNull().Lane.ShouldBe(Media);
    }

    [Fact]
    public async Task A_second_call_with_the_same_run_id_and_another_lane_keeps_the_lane_the_first_call_wrote()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var runId = Guid.NewGuid();

        await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, RunId = runId, Lane = "batch" });
        await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, RunId = runId, Lane = "other" });

        // The job is the first call's, whatever the repeat asked for: the id is the key.
        (await JobsOfAsync(host)).ShouldHaveSingleItem().Lane.ShouldBe("batch");
    }

    [Fact]
    public async Task A_lane_that_is_not_a_valid_name_is_refused_before_anything_is_written()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var refused = await Should.ThrowAsync<ArgumentException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Lane = "Media Generation" }));

        refused.Message.ShouldContain("Media Generation");
        (await JobsOfAsync(host)).ShouldBeEmpty("a refusal comes before the job");
        (await WorkflowRunsOfAsync(host)).ShouldBeEmpty("and before the run's row");
    }

    [Fact]
    public async Task A_resume_keeps_the_lane_of_the_run_it_continues_unless_the_call_names_another()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        // Queued into a lane the host's call named: no map would put it there, so only the source job can say where it was.
        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Lane = "batch" });
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        var kept = await WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId }));
        var moved = await WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId, Lane = "other" }));

        (await JobAsync(host, kept.RunId)).ShouldNotBeNull().Lane.ShouldBe("batch", "work the host placed stays where it was placed");
        (await JobAsync(host, moved.RunId)).ShouldNotBeNull().Lane.ShouldBe("other", "the call's own lane wins over the source's");
    }

    [Fact]
    public async Task A_resume_of_a_run_whose_job_sat_in_the_default_lane_takes_the_map()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, configureServices: services => MapWorkflows(services, (Recoverable, Media)));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        // The source was queued before the host mapped the workflow: its job is in the default lane, which is not a choice.
        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Lane = JobLanes.Default });
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        var resumed = await WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId }));

        (await JobAsync(host, resumed.RunId)).ShouldNotBeNull().Lane.ShouldBe(Media);
    }

    [Fact]
    public async Task An_answer_keeps_the_lane_of_the_waiting_runs_job_unless_the_call_names_another()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();

        var waiting = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = BranchFlow, Lane = "batch" });
        await WaitForStatusAsync(host, waiting.RunId, RunStatus.AwaitingInput);

        var requestId = (await RequestsAsync(host, waiting.RunId)).ShouldHaveSingleItem();

        var kept = await WithQueueAsync(
            host,
            async queue => await queue.EnqueueRespondAsync(new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true }));
        var moved = await WithQueueAsync(
            host,
            async queue => await queue.EnqueueRespondAsync(new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = false, Lane = "other" }));

        (await JobAsync(host, kept.RunId)).ShouldNotBeNull().Lane.ShouldBe("batch");
        (await JobAsync(host, moved.RunId)).ShouldNotBeNull().Lane.ShouldBe("other");
    }

    /// <summary>
    /// A run a restart cut off is continued by the job that started it, when the job is leased again: the job is the same
    /// row, so it is still in its lane, and a worker that serves only that lane is the one that takes it.
    /// </summary>
    [Fact]
    public async Task An_interrupted_runs_job_is_leased_again_from_the_lane_it_was_queued_in()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false, configureServices: services => MapWorkflows(services, (Recoverable, Media)));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });
        var jobs = host.Services.GetRequiredService<IJobStore>();
        var lease = JobLease.Of((await jobs.LeaseAsync(new JobLeaseRequest { Owner = "worker-a", LeaseDuration = TimeSpan.FromMinutes(5), Lanes = [Media] })).ShouldNotBeNull());

        // The process stops: the job goes back to the queue with its lease given up.
        (await jobs.ReleaseInterruptedAsync(lease)).ShouldBeTrue();

        (await JobAsync(host, queued.RunId)).ShouldNotBeNull().Lane.ShouldBe(Media);
        (await jobs.LeaseAsync(new JobLeaseRequest { Owner = "worker-b", LeaseDuration = TimeSpan.FromMinutes(5), Lanes = [JobLanes.Default] }))
            .ShouldBeNull("a worker that serves another lane does not take it");
        (await jobs.LeaseAsync(new JobLeaseRequest { Owner = "worker-b", LeaseDuration = TimeSpan.FromMinutes(5), Lanes = [Media] }))
            .ShouldNotBeNull().Id.ShouldBe(queued.RunId);
    }

    /// <summary>
    /// The point of the map: a lane with a budget of one holds the heavy workflow to one run at a time, and the light
    /// workflow in the other lane does not wait for it.
    /// </summary>
    [Fact]
    public async Task A_narrow_lane_budget_holds_the_heavy_workflow_and_the_light_one_does_not_wait()
    {
        var probe = new RecoveryProbe();
        var reached = probe.ArmHang(StepBehavior.Hang);

        await using var host = await StartAsync(
            probe,
            configureServices: services =>
            {
                MapWorkflows(services, (Recoverable, Media), (Approval, Pipeline));
                services.Configure<TraconSchedulingOptions>(options =>
                {
                    options.MaxConcurrentJobsPerLane[Media] = 1;
                    options.MaxConcurrentJobsPerLane[Pipeline] = 2;
                });
            });
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        // Two heavy runs: the second step of the first hangs and holds the lane's one slot.
        var firstHeavy = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });
        await reached.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var secondHeavy = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });

        // The light workflow is queued after both and runs at once: its lane has room.
        var light = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Approval });
        await WaitForStatusAsync(host, light.RunId, RunStatus.AwaitingInput);

        (await JobAsync(host, secondHeavy.RunId)).ShouldNotBeNull().Status.ShouldBe(JobStatus.Pending, "the heavy lane has one slot and it is taken");
        (await RunAsync(host, secondHeavy.RunId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Queued);
    }

    /// <summary>The one thing HTTP cannot do: a caller does not choose the lane its run waits in.</summary>
    [Fact]
    public async Task An_http_request_cannot_name_a_lane_and_gets_the_lane_the_host_mapped()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false, configureServices: services => MapWorkflows(services, (Recoverable, Media)));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        // A body that names a lane is read as a body that does not: the field is not part of the contract.
        using var response = await PostAsync(host, $"/api/workflows/{Recoverable}/run", new { message = "episode 7", lane = "batch" });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());

        var runId = await AcceptedRunIdAsync(response);

        (await JobAsync(host, runId)).ShouldNotBeNull().Lane.ShouldBe(Media, "the caller's lane is ignored; the host's map decides");
    }

    [Fact]
    public async Task An_http_resume_keeps_the_lane_of_the_source_job_and_takes_none_from_the_caller()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Lane = "batch" });
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        using var response = await PostAsync(host, $"/api/workflows/runs/{source.RunId}/resume", new { lane = "other" });

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());

        var resumedId = await AcceptedRunIdAsync(response);

        (await JobAsync(host, resumedId)).ShouldNotBeNull().Lane.ShouldBe("batch");
    }

    private static void MapWorkflows(IServiceCollection services, params (string Workflow, string Lane)[] map)
        => services.Configure<TraconWorkflowOptions>(options =>
        {
            foreach (var (workflow, lane) in map)
            {
                options.LaneByWorkflow[workflow] = lane;
            }
        });
}
