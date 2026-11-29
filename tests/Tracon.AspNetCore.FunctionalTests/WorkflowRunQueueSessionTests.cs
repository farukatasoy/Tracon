using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <see cref="WorkflowEnqueueRunRequest.RejectIfSessionActive"/>: an opt-in, soft check that a session has no open
/// workflow run, so an event handler that fires twice does not start two runs in one session.
/// </summary>
/// <remarks>
/// The check reads the open runs and then writes; two calls that read at the same moment both pass. These cases prove
/// the ordinary refusal and its boundaries (which statuses count, whose session it is, what a refusal writes), and they
/// do not claim a guarantee the check does not give.
/// </remarks>
public sealed class WorkflowRunQueueSessionTests
{
    private const string Session = "production-7";

    [Fact]
    public async Task A_run_is_refused_while_the_session_has_a_queued_run_and_nothing_is_written_for_it()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var first = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session });

        var busy = await Should.ThrowAsync<TraconWorkflowSessionBusyException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session, RejectIfSessionActive = true }));

        busy.ActiveRunId.ShouldBe(first.RunId);
        busy.ErrorType.ShouldBe(TraconErrorTypes.WorkflowSessionBusy);
        busy.Message.ShouldContain(Session, Case.Sensitive);
        busy.Message.ShouldContain(first.RunId.ToString(), Case.Insensitive);

        (await WorkflowRunsOfAsync(host)).ShouldHaveSingleItem("the refused call opened no row");
        (await JobsOfAsync(host)).ShouldHaveSingleItem("the refused call queued no job");
    }

    [Fact]
    public async Task A_run_is_refused_while_the_sessions_run_is_running()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var reached = probe.ArmHang(StepBehavior.HangUntilCancelled);
        var first = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session });

        await reached.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForStatusAsync(host, first.RunId, RunStatus.Running);

        var busy = await Should.ThrowAsync<TraconWorkflowSessionBusyException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session, RejectIfSessionActive = true }));

        busy.ActiveRunId.ShouldBe(first.RunId);
    }

    [Fact]
    public async Task A_run_is_refused_while_the_sessions_run_waits_for_a_person()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();

        var waiting = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = WorkflowResponseHarness.BranchFlow, SessionId = Session });

        await WaitForStatusAsync(host, waiting.RunId, RunStatus.AwaitingInput);

        var busy = await Should.ThrowAsync<TraconWorkflowSessionBusyException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest
                {
                    WorkflowName = WorkflowResponseHarness.BranchFlow,
                    SessionId = Session,
                    RejectIfSessionActive = true,
                }));

        busy.ActiveRunId.ShouldBe(waiting.RunId);
    }

    /// <summary>
    /// The engine leaves an answered run in <see cref="RunStatus.AwaitingInput"/> for ever and continues the work on the
    /// answer's own run. Once that run has ended nothing is open, and the answered head must not hold the session shut.
    /// </summary>
    [Fact]
    public async Task A_run_that_waits_with_every_request_answered_does_not_hold_the_session()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();

        var waiting = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = WorkflowResponseHarness.BranchFlow, SessionId = Session });

        await WaitForStatusAsync(host, waiting.RunId, RunStatus.AwaitingInput);

        var pending = await host.Services.GetRequiredService<IWorkflowRunner>().ListPendingRequestsAsync(waiting.RunId);
        var requestId = pending.ShouldHaveSingleItem().RequestId;

        // Open, with a request nobody answered: the session is held.
        await Should.ThrowAsync<TraconWorkflowSessionBusyException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest { WorkflowName = WorkflowResponseHarness.BranchFlow, SessionId = Session, RejectIfSessionActive = true }));

        var answered = await WithQueueAsync(
            host,
            async queue => await queue.EnqueueRespondAsync(new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true }));

        await WaitForStatusAsync(host, answered.RunId, RunStatus.Completed);

        (await RunAsync(host, waiting.RunId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.AwaitingInput, "the answered run keeps its status; that is the case");

        var next = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = WorkflowResponseHarness.BranchFlow, SessionId = Session, RejectIfSessionActive = true });

        next.SessionId.ShouldBe(Session);
        next.RunId.ShouldNotBe(waiting.RunId);
    }

    /// <summary>The answer's own run holds the session while it works: the session is open until that run ends.</summary>
    [Fact]
    public async Task The_run_an_answer_started_holds_the_session_while_it_is_queued()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);

        var waiting = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = WorkflowResponseHarness.BranchFlow, SessionId = Session });
        var job = await LeaseAsync(host, "worker", TimeSpan.FromMinutes(5));

        await RunAttemptAsync(host, job, "worker");
        await WaitForStatusAsync(host, waiting.RunId, RunStatus.AwaitingInput);

        var requestId = (await host.Services.GetRequiredService<IWorkflowRunner>().ListPendingRequestsAsync(waiting.RunId)).ShouldHaveSingleItem().RequestId;

        var answered = await WithQueueAsync(
            host,
            async queue => await queue.EnqueueRespondAsync(new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true }));

        var busy = await Should.ThrowAsync<TraconWorkflowSessionBusyException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest { WorkflowName = WorkflowResponseHarness.BranchFlow, SessionId = Session, RejectIfSessionActive = true }));

        busy.ActiveRunId.ShouldBe(answered.RunId, "the answer's run is the open one; the answered head is not");
    }

    /// <summary>A run that ended never blocks, whatever its status: the session is free again.</summary>
    [Fact]
    public async Task A_session_whose_run_has_ended_is_free_again()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var first = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session });

        await WaitForStatusAsync(host, first.RunId, RunStatus.Completed);

        var second = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session, RejectIfSessionActive = true });

        second.RunId.ShouldNotBe(first.RunId);
        second.SessionId.ShouldBe(Session);

        await WaitForStatusAsync(host, second.RunId, RunStatus.Completed);
    }

    [Theory]
    [InlineData(RunStatus.Failed)]
    [InlineData(RunStatus.Canceled)]
    public async Task A_run_that_failed_or_was_cancelled_does_not_block_the_session(RunStatus ended)
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var first = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session });

        await host.Services.GetRequiredService<IRunStore>().CompleteRunAsync(
            new RunCompletion { RunId = first.RunId, Status = ended, CompletedAt = DateTimeOffset.UtcNow, TenantId = TenantOf(host) });

        var second = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session, RejectIfSessionActive = true });

        second.RunId.ShouldNotBe(first.RunId);
    }

    /// <summary>The check is a read of the caller's tenant: another tenant's session of the same name is not this session.</summary>
    [Fact]
    public async Task Another_tenants_run_in_a_session_of_the_same_name_does_not_block()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host, "acme");
        await SaveRecoverableInStoreAsync(host, "globex");

        var acme = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session }, tenant: "acme");

        var globex = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session, RejectIfSessionActive = true },
            tenant: "globex");

        globex.RunId.ShouldNotBe(acme.RunId);

        // And the same tenant is still refused: the check is not off.
        await Should.ThrowAsync<TraconWorkflowSessionBusyException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session, RejectIfSessionActive = true },
                tenant: "acme"));
    }

    [Fact]
    public async Task Without_the_option_a_second_run_is_queued_in_the_same_session()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session });
        await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session });

        (await WorkflowRunsOfAsync(host)).Count.ShouldBe(2, "the check is opt-in; the default keeps the behavior every host has had");
    }

    /// <summary>A queued resume is a run of the session too: it holds the session while it waits for its worker.</summary>
    [Fact]
    public async Task A_queued_resume_holds_the_session_too()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var source = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session });
        var job = await LeaseAsync(host, "worker", TimeSpan.FromMinutes(5));

        await RunAttemptAsync(host, job, "worker");
        await WaitForStatusAsync(host, source.RunId, RunStatus.Completed);

        var resumed = await WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = source.RunId }));

        var busy = await Should.ThrowAsync<TraconWorkflowSessionBusyException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, SessionId = Session, RejectIfSessionActive = true }));

        busy.ActiveRunId.ShouldBe(resumed.RunId);
    }

    /// <summary>Asked about a session it has not named, the call has nothing to check: the session it makes is new.</summary>
    [Fact]
    public async Task A_run_with_no_session_of_its_own_is_never_refused_for_the_option()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, RejectIfSessionActive = true });
        await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, RejectIfSessionActive = true });

        (await WorkflowRunsOfAsync(host)).Count.ShouldBe(2);
    }
}
