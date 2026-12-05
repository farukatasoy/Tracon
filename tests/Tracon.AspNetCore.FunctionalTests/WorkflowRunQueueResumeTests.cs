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

    [Fact]
    public async Task A_queued_resume_row_names_its_source_before_a_worker_takes_it()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);
        var source = await CompletedSourceAsync(host);

        var resumed = await ResumeAsync(host, source.RunId);

        var row = (await RunAsync(host, resumed.RunId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Queued, "no worker has taken it");
        row.ContinuedFromRunId.ShouldBe(source.RunId, "the row says it is a resume, and of which run, from the start");
    }

    [Fact]
    public async Task A_row_a_resume_left_is_not_adopted_by_a_run_under_its_id()
    {
        var stop = new StopBeforeTheJob();
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false, configureTracon: builder => stop.Register(builder.Services));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);
        var source = await CompletedSourceAsync(host);
        var chosen = Guid.NewGuid();

        stop.Arm();
        await LeaveWithoutJobAsync(() => ResumeAsync(host, source.RunId, chosen));
        (await RunAsync(host, chosen)).ShouldNotBeNull().ContinuedFromRunId.ShouldBe(source.RunId);

        // The same workflow and the same session as the resume's row: only the link tells the row is a resume's.
        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = source.SessionId, RunId = chosen }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        (await JobAsync(host, chosen)).ShouldBeNull("the run wrote no job for the resume's row");
        (await RunAsync(host, chosen)).ShouldNotBeNull().SessionId.ShouldBe(source.SessionId);
    }

    [Fact]
    public async Task A_row_a_run_left_is_not_adopted_by_a_resume_under_its_id()
    {
        var stop = new StopBeforeTheJob();
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false, configureTracon: builder => stop.Register(builder.Services));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);
        var source = await CompletedSourceAsync(host);
        var chosen = Guid.NewGuid();

        stop.Arm();
        await LeaveWithoutJobAsync(() => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = source.SessionId, RunId = chosen }));
        (await RunAsync(host, chosen)).ShouldNotBeNull().ContinuedFromRunId.ShouldBeNull();

        // The run's row is in the source's workflow and session, so before the link the resume took it for its own.
        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(() => ResumeAsync(host, source.RunId, chosen));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        (await JobAsync(host, chosen)).ShouldBeNull();
        (await RunAsync(host, chosen)).ShouldNotBeNull().ContinuedFromRunId.ShouldBeNull("the refused resume did not link the run's row to its source");
    }

    /// <summary>A job of one operation under the chosen id is not returned to a call of the other.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_queued_job_of_another_operation_is_not_returned_under_its_id(bool runFirst)
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);
        var source = await CompletedSourceAsync(host);
        var chosen = Guid.NewGuid();
        var run = new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = source.SessionId, RunId = chosen };

        _ = runFirst ? await EnqueueRunAsync(host, run) : await ResumeAsync(host, source.RunId, chosen);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => runFirst ? ResumeAsync(host, source.RunId, chosen) : EnqueueRunAsync(host, run));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        (await JobAsync(host, chosen)).ShouldNotBeNull().Payload.GetProperty("operation").GetString().ShouldBe(runFirst ? "run" : "resume");
    }

    /// <summary>
    /// The resume's row is the newest link of its source's chain and is Queued; the check that refuses a resume while a
    /// link is queued must not refuse the repeat that writes that row's job.
    /// </summary>
    [Fact]
    public async Task A_resume_left_without_its_job_is_finished_by_its_own_repeat()
    {
        var stop = new StopBeforeTheJob();
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false, configureTracon: builder => stop.Register(builder.Services));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);
        var source = await CompletedSourceAsync(host);
        var chosen = Guid.NewGuid();

        stop.Arm();
        await LeaveWithoutJobAsync(() => ResumeAsync(host, source.RunId, chosen));

        var repeat = await ResumeAsync(host, source.RunId, chosen);

        repeat.RunId.ShouldBe(chosen);
        (await JobAsync(host, chosen)).ShouldNotBeNull().Payload.GetProperty("operation").GetString().ShouldBe("resume");
        (await QueuedWorkflowHarness.FinishWithWorkerAsync(host, chosen)).Status.ShouldBe(JobStatus.Completed);

        var finished = await WaitForStatusAsync(host, chosen, RunStatus.Completed);

        finished.ContinuedFromRunId.ShouldBe(source.RunId);
    }

    /// <summary>
    /// A resume that stopped between its row and its job, under an id nobody chose, can never be repeated by its caller and
    /// nothing closes its row. It must not keep the source from being resumed again.
    /// </summary>
    [Fact]
    public async Task A_resume_left_without_its_job_does_not_block_the_next_resume_of_its_source()
    {
        var stop = new StopBeforeTheJob();
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false, configureTracon: builder => stop.Register(builder.Services));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);
        var source = await CompletedSourceAsync(host);

        stop.Arm();
        await LeaveWithoutJobAsync(() => ResumeAsync(host, source.RunId));

        var left = (await WorkflowRunsOfAsync(host)).Single(run => run.Status == RunStatus.Queued);

        left.ContinuedFromRunId.ShouldBe(source.RunId);

        var next = await ResumeAsync(host, source.RunId);

        next.RunId.ShouldNotBe(left.Id);
        (await JobAsync(host, next.RunId)).ShouldNotBeNull().Payload.GetProperty("operation").GetString().ShouldBe("resume");
    }

    [Fact]
    public async Task A_second_resume_while_the_first_is_queued_is_refused()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);
        var source = await CompletedSourceAsync(host);

        var first = await ResumeAsync(host, source.RunId);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(() => ResumeAsync(host, source.RunId));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict, "the first resume is the newest link and still queued; a second would do its work twice");
        refused.Message.ShouldContain(first.RunId.ToString(), Case.Insensitive);
        (await WorkflowRunsOfAsync(host)).Count.ShouldBe(2, "the source and the first resume");
    }

    private static Task<WorkflowQueuedRun> ResumeAsync(TraconTestHost host, Guid sourceRunId, Guid? newRunId = null)
        => WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = sourceRunId, NewRunId = newRunId }));

    /// <summary>
    /// Queues a run of <see cref="Recoverable"/> and lets a worker finish its job, so the run completes with a checkpoint
    /// and its job is over; the host's own worker stays off for what the case queues next.
    /// </summary>
    private static async Task<WorkflowQueuedRun> CompletedSourceAsync(TraconTestHost host)
    {
        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Message = "episode 7" });

        (await QueuedWorkflowHarness.FinishWithWorkerAsync(host, source.RunId)).Status.ShouldBe(JobStatus.Completed);
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        return source;
    }

    /// <summary>Runs a call that "stops" between its row and its job, as a process that dies there does.</summary>
    private static async Task LeaveWithoutJobAsync(Func<Task<WorkflowQueuedRun>> call)
    {
        var stopped = await Should.ThrowAsync<Exception>(call);

        stopped.ShouldBeOfType<ProcessStoppedException>();
    }

    /// <summary>
    /// Once armed, makes the next queued workflow call leave what a process that stopped between its row and its job
    /// leaves: the queue refuses the job, and the run store cannot close the Queued row.
    /// </summary>
    private sealed class StopBeforeTheJob
    {
        private volatile bool _armed;

        public void Arm() => _armed = true;

        public void Register(IServiceCollection services)
        {
            services.ThrowFrom<IJobStore>(
                nameof(IJobStore.EnqueueAsync),
                static () => new ProcessStoppedException(),
                times: 1,
                when: arguments => _armed && arguments[0] is JobRecord { HandlerKey: JobHandlerKeys.WorkflowRun });
            services.ThrowFrom<IRunStore>(
                nameof(IRunStore.CompleteRunAsync),
                static () => new ProcessStoppedException(),
                times: 1,
                when: arguments => _armed && arguments[0] is RunCompletion { Error: { } error }
                    && string.Equals(error.Type, typeof(ProcessStoppedException).FullName, StringComparison.Ordinal));
        }
    }

    /// <summary>A fault that stands for a process that stopped in the middle of a call.</summary>
    private sealed class ProcessStoppedException() : Exception("The process stopped.");
}
