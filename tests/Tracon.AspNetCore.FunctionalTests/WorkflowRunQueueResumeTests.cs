using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A resume queued from host code takes the decisions the queued HTTP resume takes: the source run must be this tenant's,
/// idle and checkpointed, and the new run continues its session.
/// </summary>
public sealed class WorkflowRunQueueResumeTests
{
    [Fact]
    public async Task A_resume_queued_from_host_code_opens_a_new_run_in_the_source_session_and_the_worker_completes_it()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Message = "episode 7", SessionId = "production-7" });
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        var resumed = await WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId }));

        resumed.RunId.ShouldNotBe(source.RunId, "a resume opens a new run; the source is never rewritten");
        resumed.JobId.ShouldBe(resumed.RunId);
        resumed.SessionId.ShouldBe("production-7");

        var finished = await WaitForStatusAsync(host, resumed.RunId, RunStatus.Completed);

        finished.SessionId.ShouldBe("production-7");
        finished.WorkflowName.ShouldBe(Recoverable);
        finished.ContinuedFromRunId.ShouldBe(source.RunId);
        (await RunAsync(host, source.RunId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Completed);

        var job = (await JobAsync(host, resumed.RunId)).ShouldNotBeNull();

        job.HandlerKey.ShouldBe(JobHandlerKeys.WorkflowRun);
        job.Payload.GetProperty("operation").GetString().ShouldBe("resume");
        job.Payload.GetProperty("sourceRunId").GetGuid().ShouldBe(source.RunId);
    }

    [Fact]
    public async Task A_run_of_another_tenant_cannot_be_resumed_and_nothing_is_written()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host, "acme");

        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable }, tenant: "acme");
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed, "acme");
        await WaitForJobAsync(host, source.RunId, "acme");

        var jobsBefore = (await JobsOfAsync(host, "globex")).Count;

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => WithQueueAsync(
                host,
                async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId }),
                tenant: "globex"));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.NotFound, "another tenant's run is not found: its existence is not confirmed");
        (await JobsOfAsync(host, "globex")).Count.ShouldBe(jobsBefore);
        (await WorkflowRunsOfAsync(host, "globex")).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_run_that_is_still_queued_cannot_be_resumed()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId })));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict, "a resume now would do the queued run's work twice");
        (await JobsOfAsync(host)).ShouldHaveSingleItem().Id.ShouldBe(source.RunId);
        (await WorkflowRunsOfAsync(host)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_run_that_does_not_exist_is_not_found_and_a_run_that_is_not_a_workflow_run_is_invalid()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;

        var unknown = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = Guid.NewGuid() })));

        unknown.Reason.ShouldBe(WorkflowQueueRefusal.NotFound);

        var agentRun = Guid.NewGuid();

        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(
            new RunStartInfo
            {
                RunId = agentRun,
                AgentName = "writer",
                Status = RunStatus.Completed,
                StartedAt = DateTimeOffset.UtcNow,
                TenantId = TenantOf(host),
                SessionId = "chat-1",
            });

        var notWorkflow = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = agentRun })));

        notWorkflow.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);
        (await JobsOfAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_checkpoint_the_run_does_not_have_and_a_run_that_wrote_none_are_both_invalid()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);
        await WaitForJobAsync(host, source.RunId);

        var named = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => WithQueueAsync(
                host,
                async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId, CheckpointId = "no-such-checkpoint" })));

        named.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);
        named.Message.ShouldContain("no-such-checkpoint", Case.Sensitive);

        // A run that wrote no checkpoint: the checkpoint store is emptied, as retention or a disabled setting leaves it.
        var checkpoints = host.Services.GetRequiredService<IWorkflowCheckpointStore>();
        var session = (await RunAsync(host, source.RunId))!.SessionId!;

        await checkpoints.DeleteAsync(TenantOf(host), session);

        var none = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId })));

        none.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);
        (await JobsOfAsync(host)).ShouldHaveSingleItem("only the source's job: the refused resumes wrote none");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(99)]
    public async Task A_definition_version_the_workflow_does_not_have_is_invalid_and_queues_nothing(int version)
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);
        await WaitForJobAsync(host, source.RunId);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => WithQueueAsync(
                host,
                async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId, DefinitionVersion = version })));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);
        (await JobsOfAsync(host)).ShouldHaveSingleItem();
    }

    /// <summary>Resuming under a run id the caller chose is idempotent: the second call writes nothing.</summary>
    [Fact]
    public async Task A_second_resume_under_the_same_new_run_id_queues_nothing()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        var request = new WorkflowEnqueueResumeRequest { RunId = source.RunId, NewRunId = Guid.NewGuid() };
        var first = await WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(request));

        await WaitForStatusAsync(host, first.RunId, RunStatus.Completed);
        await WaitForJobAsync(host, first.RunId);

        var repeat = await WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(request));

        repeat.ShouldBe(first);
        (await WorkflowRunsOfAsync(host)).Count.ShouldBe(2, "the source and one resume");
    }

    [Fact]
    public async Task A_resume_takes_the_labels_of_the_run_it_continues_when_the_caller_has_none()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest
            {
                WorkflowName = Recoverable,
                Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["episode"] = "7" },
            });

        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        var resumed = await WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId }));

        var row = await WaitForStatusAsync(host, resumed.RunId, RunStatus.Completed);

        row.Labels.ShouldNotBeNull().ShouldContainKeyAndValue("episode", "7");
    }

    [Fact]
    public async Task A_resume_takes_the_callers_own_labels_when_the_caller_has_them()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest
            {
                WorkflowName = Recoverable,
                Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["episode"] = "7" },
            });

        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        WorkflowQueuedRun resumed;

        using (AmbientRunAttributionScope.Begin("grace", new Dictionary<string, string>(StringComparer.Ordinal) { ["operator"] = "grace" }))
        {
            resumed = await WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId }));
        }

        var row = await WaitForStatusAsync(host, resumed.RunId, RunStatus.Completed);

        row.UserId.ShouldBe("grace");
        row.Labels.ShouldNotBeNull().ShouldContainKeyAndValue("operator", "grace");
        row.Labels.ShouldNotContainKey("episode");
    }

    [Fact]
    public async Task A_resumes_time_limit_comes_from_the_request()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        var resumed = await WithQueueAsync(
            host,
            async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId, MaxDuration = TimeSpan.FromMinutes(3) }));

        (await JobAsync(host, resumed.RunId)).ShouldNotBeNull().MaxDuration.ShouldBe(TimeSpan.FromMinutes(3));
    }
}
