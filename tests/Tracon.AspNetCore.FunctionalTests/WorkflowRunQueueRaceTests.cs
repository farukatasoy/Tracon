using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Calls that meet: two callers that name one run id and read "no such run" together, and a caller that arrives late.
/// </summary>
/// <remarks>
/// The callers are held at an exact point after the real store has answered (<see cref="CallGate"/>), so the state they see is
/// the state two real callers see when they read at the same moment. The stores are the real ones; the test decides only
/// who is released and when.
/// </remarks>
public sealed class WorkflowRunQueueRaceTests
{
    /// <summary>
    /// Two calls read "no such run" together and ask for different sessions: one run, one job, and both calls answer with the
    /// run and session the queue kept, the row says the same.
    /// </summary>
    [Fact]
    public async Task Two_calls_that_read_no_such_run_together_answer_with_the_one_run_the_queue_kept()
    {
        var runId = Guid.NewGuid();
        var meeting = CallGate.MeetingOf(2);
        var probe = new RecoveryProbe();

        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureTracon: builder => builder.Services.HoldAfter<IRunStore>(
                nameof(IRunStore.GetRunAsync),
                _ => meeting.ArriveAsync(),
                when: arguments => (Guid)arguments[0]! == runId));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var calls = await Task.WhenAll(
            Task.Run(() => EnqueueRunAsync(host, Request(runId, "session-a"))),
            Task.Run(() => EnqueueRunAsync(host, Request(runId, "session-b"))));

        meeting.Arrived.ShouldBeGreaterThanOrEqualTo(2, "both calls read the row before either wrote it");
        calls[1].ShouldBe(calls[0], "a call that lost answers with the run the queue kept, not with the one it asked for");

        var job = (await JobsOfAsync(host)).ShouldHaveSingleItem();
        var row = (await WorkflowRunsOfAsync(host)).ShouldHaveSingleItem();

        job.Id.ShouldBe(runId);
        job.Payload.GetProperty("sessionId").GetString().ShouldBe(calls[0].SessionId);
        row.SessionId.ShouldBe(calls[0].SessionId, "the row names the session the job runs in");
        row.Status.ShouldBe(RunStatus.Queued);
    }

    /// <summary>
    /// Two calls that read "no such run" together and ask for different workflows: the row names the workflow of the job the
    /// queue kept, not the one a call that lost wrote.
    /// </summary>
    [Fact]
    public async Task Two_calls_for_different_workflows_under_one_run_id_leave_the_row_of_the_workflow_the_job_names()
    {
        var runId = Guid.NewGuid();
        var meeting = CallGate.MeetingOf(2);
        var probe = new RecoveryProbe();

        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureTracon: builder => builder.Services.HoldAfter<IRunStore>(
                nameof(IRunStore.GetRunAsync),
                _ => meeting.ArriveAsync(),
                when: arguments => (Guid)arguments[0]! == runId));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var calls = await Task.WhenAll(
            Task.Run(() => EnqueueRunAsync(host, Request(runId, "session-a"))),
            Task.Run(() => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Approval, RunId = runId, SessionId = "session-b" })));

        meeting.Arrived.ShouldBeGreaterThanOrEqualTo(2);
        calls[1].ShouldBe(calls[0]);

        var job = (await JobsOfAsync(host)).ShouldHaveSingleItem();
        var row = (await WorkflowRunsOfAsync(host)).ShouldHaveSingleItem();

        row.WorkflowName.ShouldBe(job.TargetName, "the row names the workflow the job will run");
        row.AgentName.ShouldBe(job.TargetName);
        row.SessionId.ShouldBe(calls[0].SessionId);
    }

    /// <summary>
    /// A store that fails while the row opens is not "an identifier in use": the caller is refused as for a taken id only when
    /// it chose the id, the cause travels with the refusal, and the log says what the store did.
    /// </summary>
    [Fact]
    public async Task A_store_failure_while_the_row_opens_is_reported_with_its_cause_and_logged_when_the_id_was_chosen()
    {
        var probe = new RecoveryProbe();
        using var logs = new RecordingLoggerProvider();

        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureTracon: builder => builder.Services.ThrowFrom<IRunStore>(
                nameof(IRunStore.PromoteQueuedRunAsync),
                static () => new TraconException("the store broke")),
            configureServices: services => services.AddSingleton<ILoggerProvider>(logs));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(() => EnqueueRunAsync(host, Request(Guid.NewGuid(), "session-a")));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        refused.Message.ShouldNotContain("store broke", Case.Insensitive, "the caller is told the id is taken and nothing about the store");
        refused.InnerException.ShouldNotBeNull().Message.ShouldBe("the store broke");
        logs.AllText.ShouldContain("refused to open the queued row", Case.Sensitive);

        // A generated id cannot collide: the store's failure is the caller's failure, not an identifier in use.
        var failed = await Should.ThrowAsync<TraconException>(() => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable }));

        failed.GetType().ShouldBe(typeof(TraconException));
        failed.Message.ShouldBe("the store broke");
    }

    /// <summary>
    /// A call that read "no such run" and arrives after the run has been queued, started and finished must not put the run
    /// back in the queue.
    /// </summary>
    [Fact]
    public async Task A_call_that_arrives_late_does_not_put_a_finished_run_back_in_the_queue()
    {
        var runId = Guid.NewGuid();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var probe = new RecoveryProbe();

        await using var host = await StartAsync(
            probe,
            configureTracon: builder => builder.Services.HoldAfter<IRunStore>(
                nameof(IRunStore.GetRunAsync),
                async _ =>
                {
                    // The first read of the run id is the late caller's: it holds its answer, "no such run", until the test lets it go.
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        held.TrySetResult();
                        await release.Task.WaitAsync(TimeSpan.FromSeconds(60));
                    }
                },
                when: arguments => (Guid)arguments[0]! == runId));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var late = Task.Run(() => EnqueueRunAsync(host, Request(runId, "session-b")));

        await held.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var first = await EnqueueRunAsync(host, Request(runId, "session-a"));

        await WaitForStatusAsync(host, runId, RunStatus.Completed);

        release.SetResult();

        var lateResult = await late;

        lateResult.ShouldBe(first);

        var row = (await RunAsync(host, runId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Completed, "the late call did not write Queued over the finished run");
        row.SessionId.ShouldBe("session-a");
        (await JobsOfAsync(host)).ShouldHaveSingleItem();
        probe.SecondCalls.ShouldBe(1, "the work ran once");
    }

    /// <summary>
    /// A caller that goes away after the row is open still leaves a run that has its job: the call's token ends at the row.
    /// </summary>
    [Fact]
    public async Task A_caller_cancelled_after_the_row_opened_still_leaves_a_run_with_its_job()
    {
        using var caller = new CancellationTokenSource();
        var probe = new RecoveryProbe();

        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureTracon: builder => builder.Services.HoldAfter<IRunStore>(
                nameof(IRunStore.PromoteQueuedRunAsync),
                _ =>
                {
                    // The row is open; the caller's token is cancelled before the job is written.
                    caller.Cancel();

                    return Task.CompletedTask;
                }));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await WithQueueAsync(
            host,
            async queue => await queue.EnqueueRunAsync(new WorkflowEnqueueRunRequest { WorkflowName = Recoverable }, caller.Token));

        caller.IsCancellationRequested.ShouldBeTrue("the gate cancelled the caller between the row and the job");
        (await RunAsync(host, queued.RunId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Queued);
        (await JobAsync(host, queued.RunId)).ShouldNotBeNull().Id.ShouldBe(queued.RunId);
    }

    /// <summary>
    /// Another tenant holds the run id: the caller is told the id is taken, with no word about whose it is.
    /// </summary>
    [Fact]
    public async Task A_run_id_that_another_tenants_run_holds_is_a_conflict()
    {
        var runId = Guid.NewGuid();
        var probe = new RecoveryProbe();

        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host, "acme");
        await SaveRecoverableInStoreAsync(host, "globex");

        await EnqueueRunAsync(host, Request(runId, "session-a"), tenant: "acme");

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => EnqueueRunAsync(host, Request(runId, "session-a"), tenant: "globex"));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        refused.Message.ShouldNotContain("acme", Case.Insensitive);
        (await JobsOfAsync(host, "globex")).ShouldBeEmpty();
    }

    /// <summary>A queued row nobody started belongs to the call that opened it, not to a different workflow or session.</summary>
    [Fact]
    public async Task A_row_nobody_started_is_not_adopted_by_a_call_for_another_workflow_or_session()
    {
        var runId = Guid.NewGuid();
        var probe = new RecoveryProbe();

        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(
            new RunStartInfo
            {
                RunId = runId,
                AgentName = Recoverable,
                Kind = RunKind.Workflow,
                WorkflowName = Recoverable,
                Status = RunStatus.Queued,
                StartedAt = DateTimeOffset.UtcNow,
                TenantId = TenantOf(host),
                SessionId = "session-a",
                IsStreaming = true,
            });

        var otherSession = await Should.ThrowAsync<TraconWorkflowQueueException>(() => EnqueueRunAsync(host, Request(runId, "session-b")));

        otherSession.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);

        var otherWorkflow = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Approval, RunId = runId }));

        otherWorkflow.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        (await JobsOfAsync(host)).ShouldBeEmpty();

        // The same call, repeated, is the one the row belongs to.
        (await EnqueueRunAsync(host, Request(runId, "session-a"))).SessionId.ShouldBe("session-a");
    }

    private static WorkflowEnqueueRunRequest Request(Guid runId, string sessionId)
        => new() { WorkflowName = Recoverable, Message = "episode 7", RunId = runId, SessionId = sessionId };
}
