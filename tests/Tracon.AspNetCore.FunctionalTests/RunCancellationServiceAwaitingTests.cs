using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A run that waits for a person is cancelled by host code: what it waits on closes, the run closes, an answer that comes
/// later is refused, and an answer that crosses the cancel leaves no run behind that goes on.
/// </summary>
/// <remarks>
/// <para>
/// Two kinds of run wait for a person. A workflow run waits on its open requests, and an agent run waits on the pending tool
/// approvals of its session. Both are closed by the call, because no process holds them and nothing else would.
/// </para>
/// <para>
/// The crossing of a cancel and an answer is proved in both orders. One order is the answer that was accepted and is still in
/// flight when the cancel comes; the other is the answer that arrives after the run is closed. The third case runs the two at
/// the same time, many times, with no wait between them, and asks only what must hold whichever of them reads second: the run
/// is cancelled, and no run is left going.
/// </para>
/// </remarks>
public sealed class RunCancellationServiceAwaitingTests
{
    private const string AgentName = "approval-agent";

    // --- A workflow run that waits on its requests ---

    [Fact]
    public async Task A_waiting_workflow_run_is_cancelled_its_requests_close_and_a_later_answer_is_refused()
    {
        var sink = new RecordingRunEventSink();
        await using var host = await WorkflowInboxHarness.StartAsync(configureServices: services => services.AddSingleton<IRunEventSink>(sink));

        var (runId, requestId) = await RunToAwaitAsync(host, WorkflowInboxHarness.Open);
        var runsBefore = (await WorkflowRunsAsync(host)).Count;

        sink.ClosingOf(runId).ShouldBeEmpty();

        var result = await RunCancellationServiceTests.CancelAsync(host, runId, "the user gave up");

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);

        var run = await WorkflowInboxHarness.RunAsync(host, runId);

        run.GetProperty("status").GetString().ShouldBe("Canceled");

        // The request left the tenant's list, as an expired one does: nobody is asked for an answer to a run that is over.
        (await WorkflowInboxHarness.ListAsync(host, "state=all")).ShouldBeEmpty();

        // The sink was told the run ended, after what the runner told it, and the store holds the same one event.
        var closing = sink.ClosingOf(runId).ShouldHaveSingleItem();

        closing.Type.ShouldBe(RunEventType.RunFailed);
        closing.Text.ShouldBe("The run was canceled.");
        sink.Of(runId)[^1].ShouldBe(closing);
        (await host.Services.GetRequiredService<IRunStore>().ReadEventsAsync(runId, 0).ToListAsync())
            .Count(static runEvent => runEvent.Type == RunEventType.RunFailed)
            .ShouldBe(1);

        // An answer that comes later is refused like an answer to any run that does not wait, and starts nothing.
        using var refused = await RespondAsync(host, runId, new { requestId, approved = true });

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).ShouldContain("AwaitingInput");
        (await WorkflowRunsAsync(host)).Count.ShouldBe(runsBefore);

        (await RunCancellationServiceTests.AuditAsync(host, runId)).ShouldHaveSingleItem().After.ShouldNotBeNull().ShouldContain("the user gave up");
    }

    [Fact]
    public async Task An_answer_still_in_flight_is_cancelled_with_the_run_it_answered()
    {
        var harness = new WorkflowResponseHarness();
        var sink = new RecordingRunEventSink();
        await using var host = await harness.StartAsync(configureServices: services => services.AddSingleton<IRunEventSink>(sink));

        var (runId, requestId) = await RunToAwaitAsync(host, SlowFlow);

        // The answer is accepted and its run starts; the last step of the graph waits for the gate.
        using var answer = await RespondAsync(host, runId, new { requestId, approved = true });

        answer.StatusCode.ShouldBe(HttpStatusCode.OK);

        var reading = FramesAsync(answer);

        await harness.Parked.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var answerRun = (await WorkflowRunsAsync(host)).Single(run => run.Id != runId).Id;

        (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(answerRun)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Running);

        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);

        (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);

        // The run the answer started was told to stop too: it would have gone on with work nobody asked for any more. The step
        // it waits in does not read its token, so the run stops when the step returns, and it ends cancelled, not completed.
        harness.Gate.TrySetResult();
        await reading.WaitAsync(TimeSpan.FromSeconds(30));
        await host.WaitForRunStatusAsync(answerRun, nameof(RunStatus.Canceled));

        sink.ClosingOf(runId).ShouldHaveSingleItem();
        sink.ClosingOf(answerRun).ShouldHaveSingleItem().Type.ShouldBe(RunEventType.RunFailed);
    }

    [Fact]
    public async Task An_answer_recorded_while_the_cancel_closes_the_run_is_refused_and_closes_the_run_it_opened()
    {
        // The cancel comes at the one point the answer cannot see: after the answer read the run as waiting, and before its
        // record is written. The answer reads the run once more after the record, and finds it cancelled.
        var cancelled = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelWhen = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new RecordingRunEventSink();
        TraconTestHost? started = null;

        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(
            configureTracon: builder => builder.Services.RunBefore<IWorkflowResponseStore>(
                nameof(IWorkflowResponseStore.AddAsync),
                async () =>
                {
                    var result = await RunCancellationServiceTests.CancelAsync(started!, await cancelWhen.Task);

                    result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
                    cancelled.TrySetResult(result.Run!.Id);
                }),
            configureServices: services => services.AddSingleton<IRunEventSink>(sink));

        started = host;

        var (runId, requestId) = await RunToAwaitAsync(host, SingleFlow);

        cancelWhen.SetResult(runId);

        using var refused = await RespondAsync(host, runId, new { requestId, approved = true });

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await cancelled.Task).ShouldBe(runId);

        // The run the answer opened is closed cancelled, never started, and the sink was told; the cancelled run is over too.
        var opened = (await WorkflowRunsAsync(host)).Single(run => run.Id != runId);

        opened.Status.ShouldBe(RunStatus.Canceled);
        opened.Error.ShouldNotBeNull().Message.ShouldContain("was cancelled while the answer");
        sink.ClosingOf(opened.Id).ShouldHaveSingleItem();
        sink.ClosingOf(runId).ShouldHaveSingleItem();
        (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
    }

    [Fact]
    public async Task A_cancel_and_an_answer_that_cross_leave_the_run_cancelled_and_no_run_going_on()
    {
        const int Rounds = 12;

        // The last step of the answer's run waits on a gate that opens when every round is over. An answer that the cancel
        // accepted is therefore still in flight when the cancel sweeps for it, whichever of the two read second, and the run it
        // started can only end cancelled: a run that completes is a run the cancel did not stop.
        var harness = new WorkflowResponseHarness();
        var logs = new RecordingLoggerProvider();
        await using var host = await harness.StartAsync(
            configureServices: services =>
            {
                services.AddLogging(logging => logging.AddProvider(logs));
                services.Configure<TraconWorkflowOptions>(static options => options.MaxConcurrentRuns = 64);
            });
        var kept = new List<HttpResponseMessage>();
        var readers = new List<Task>();
        var sources = new List<Guid>();
        var accepted = 0;

        try
        {
            for (var round = 0; round < Rounds; round++)
            {
                var (runId, requestId) = await RunToAwaitAsync(host, SlowFlow);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                sources.Add(runId);

                // Both start together and nothing waits between them: whichever reads second sees the other.
                var answering = Task.Run(async () =>
                {
                    await start.Task;

                    var response = await RespondAsync(host, runId, new { requestId, approved = true });

                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        response.Dispose();

                        return false;
                    }

                    lock (kept)
                    {
                        kept.Add(response);
                        readers.Add(FramesAsync(response));
                    }

                    return true;
                });

                var cancelling = Task.Run(async () =>
                {
                    await start.Task;

                    return await RunCancellationServiceTests.CancelAsync(host, runId);
                });

                start.SetResult();

                var took = await answering;
                var cancelled = await cancelling;

                cancelled.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
                (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);

                if (took)
                {
                    accepted++;
                }
            }
        }
        finally
        {
            harness.Gate.TrySetResult();
        }

        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(60));

        foreach (var response in kept)
        {
            response.Dispose();
        }

        // Nothing is left going, and nothing the cancel was meant to stop was let finish: the runs the answers started end
        // cancelled, a stop that reaches the engine before its first event ends the streamed run Canceled too,
        // and a run an answer opened and the cancel refused was closed cancelled before it started.
        var answerRuns = (await WorkflowRunsAsync(host)).Where(run => !sources.Contains(run.Id)).ToList();

        answerRuns.Count.ShouldBeGreaterThanOrEqualTo(accepted);

        foreach (var run in answerRuns)
        {
            var ended = await host.WaitForTerminalRunAsync(run.Id);

            var stopped = ended.Status == RunStatus.Canceled;

            // The one way a run the cancel meant to stop may finish is the limit the call documents: the run's row said it
            // was running before the process that runs it had registered it, and the call said so in its log.
            var admitted = logs.Entries.Any(entry =>
                entry.Contains(run.Id.ToString(), StringComparison.Ordinal)
                && entry.Contains("held by no process that this one can reach", StringComparison.Ordinal));

            (stopped || admitted).ShouldBeTrue($"the answer's run {run.Id} ended {ended.Status} ({ended.Error?.Type}), and the cancel did not say it could not reach it");
        }
    }

    // --- An agent run that waits on a tool approval ---

    [Fact]
    public async Task A_run_waiting_for_a_tool_approval_is_cancelled_the_approval_closes_and_a_later_decision_is_refused()
    {
        var sink = new RecordingRunEventSink();
        var calls = new ToolCalls();
        await using var host = await StartApprovalHostAsync(sink, calls);

        var runId = await QueueApprovalRunAsync(host, "session-cancel");

        await host.WaitForRunStatusAsync(runId, "AwaitingApproval");

        var approval = (await PendingAsync(host)).ShouldHaveSingleItem();

        var result = await RunCancellationServiceTests.CancelAsync(host, runId, "the order was withdrawn");

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        (await host.WaitForRunStatusAsync(runId, nameof(RunStatus.Canceled))).ShouldBe(nameof(RunStatus.Canceled));

        // The approval is closed without a decision, leaves the inbox, and refuses a decision whichever way it is made.
        (await PendingAsync(host)).ShouldBeEmpty();

        using var stored = await host.Client.GetAsync(new Uri($"/tracon/api/approvals/{approval}", UriKind.Relative));

        (await TraconTestHost.ReadJsonAsync(stored)).GetProperty("status").GetString().ShouldBe("Expired");

        foreach (var approved in new[] { true, false })
        {
            using var late = await host.Client.PostAsJsonAsync(
                new Uri($"/tracon/api/approvals/{approval}/decide", UriKind.Relative),
                new ApprovalDecisionRequest { Approved = approved });

            late.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        }

        // No resume run was queued and the tool never ran.
        (await RunsOfSessionAsync(host, "session-cancel")).ShouldHaveSingleItem().ShouldBe(runId);
        calls.Count.ShouldBe(0);

        sink.ClosingOf(runId).Count(static runEvent => string.Equals(runEvent.Text, "The run was canceled.", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task A_decision_made_before_the_cancel_moves_the_cancel_to_the_run_that_carries_it_out()
    {
        // The host's clock stands still, so the worker does not poll until the test moves it: the decision is made, its run
        // is queued with its job, and the cancel comes before any worker looks at the job.
        var clock = new ManualClock(TimeProvider.System.GetUtcNow());
        var sink = new RecordingRunEventSink();
        var calls = new ToolCalls();
        await using var host = await StartApprovalHostAsync(sink, calls, clock);

        var (runId, approvalId) = await SeedWaitingRunAsync(host, "session-race");

        using var decided = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/approvals/{approvalId}/decide", UriKind.Relative),
            new ApprovalDecisionRequest { Approved = true });

        decided.StatusCode.ShouldBe(HttpStatusCode.OK);

        var resumeRun = (await RunsOfSessionAsync(host, "session-race")).Single(id => id != runId);

        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        // The run that asked is not the run to cancel: the one that carries the approved call out is, and it is still in the
        // queue, so it is closed before a worker takes it and the approved call does not run.
        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Id.ShouldBe(resumeRun);

        var runs = host.Services.GetRequiredService<IRunStore>();

        (await runs.GetRunAsync(resumeRun)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
        (await runs.GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.AwaitingApproval, "the run that asked is not rewritten");

        // The job was cancelled with the run, so no worker can take it: nothing starts, whenever the worker polls.
        (await host.Services.GetRequiredService<IJobStore>().GetAsync("default", resumeRun)).ShouldNotBeNull().Status.ShouldBe(JobStatus.Cancelled);
        calls.Count.ShouldBe(0);
        sink.ClosingOf(resumeRun).ShouldHaveSingleItem().Text.ShouldBe("The run was canceled.");
        (await RunCancellationServiceTests.AuditAsync(host, resumeRun)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_decision_whose_run_is_not_queued_yet_is_refused_by_the_resume_that_follows()
    {
        // The decision was written and its run never was: the process stopped between the two writes. Nothing carries the
        // decision out yet, so the run that asked is closed, and repeating the decision re-drives its hand-off.
        var sink = new RecordingRunEventSink();
        var calls = new ToolCalls();
        await using var host = await StartApprovalHostAsync(sink, calls);

        var (runId, approvalId) = await SeedWaitingRunAsync(host, "session-gap");

        (await host.Services.GetRequiredService<IPendingApprovalStore>().DecideAsync(approvalId, approved: true, "operator@example", DateTimeOffset.UtcNow))
            .ShouldBeTrue();

        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Id.ShouldBe(runId);
        (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);

        using var repeated = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/approvals/{approvalId}/decide", UriKind.Relative),
            new ApprovalDecisionRequest { Approved = true });

        repeated.StatusCode.ShouldBe(HttpStatusCode.OK);

        var resumeRun = (await RunsOfSessionAsync(host, "session-gap")).Single(id => id != runId);

        await host.WaitForRunStatusAsync(resumeRun, nameof(RunStatus.Canceled));

        calls.Count.ShouldBe(0);
        sink.ClosingOf(resumeRun).ShouldHaveSingleItem().Text.ShouldBe("The run was canceled.");
    }

    [Fact]
    public async Task A_decision_whose_hand_off_stopped_before_its_job_is_cancelled_and_the_repeat_of_the_decision_runs_nothing()
    {
        // The decision is written and its run is written; the process stops before the job is. The run that asked stays
        // AwaitingApproval and the decision's run stays Queued with no job: nothing would ever close either.
        var armed = false;
        var sink = new RecordingRunEventSink();
        var calls = new ToolCalls();
        await using var host = await StartApprovalHostAsync(
            sink,
            calls,
            configure: builder => builder.Services.RunBefore<IJobStore>(
                nameof(IJobStore.EnqueueAsync),
                () =>
                {
                    if (!armed)
                    {
                        return Task.CompletedTask;
                    }

                    armed = false;

                    throw new InvalidOperationException("the process stopped between the run and its job");
                },
                times: int.MaxValue));

        var runId = await QueueApprovalRunAsync(host, "session-handoff");

        await host.WaitForRunStatusAsync(runId, "AwaitingApproval");

        var approval = (await PendingAsync(host)).ShouldHaveSingleItem();
        var decide = new Uri($"/tracon/api/approvals/{approval}/decide", UriKind.Relative);

        armed = true;

        // The test server hands the exception of the request to the caller, as a process that stops hands nothing to anyone.
        await Should.ThrowAsync<InvalidOperationException>(
            () => host.Client.PostAsJsonAsync(decide, new ApprovalDecisionRequest { Approved = true }));

        var resumeRun = (await RunsOfSessionAsync(host, "session-handoff")).Single(id => id != runId);

        (await host.Services.GetRequiredService<IJobStore>().GetAsync("default", resumeRun)).ShouldBeNull();

        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        // Both runs are closed: the one that carries the decision, and the one that asked, because the repeat of the decision
        // is what writes the missing job and the resume has to find the run that asked cancelled.
        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Id.ShouldBe(resumeRun);

        var runs = host.Services.GetRequiredService<IRunStore>();

        (await runs.GetRunAsync(resumeRun)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
        (await runs.GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);

        // Both rows say somebody asked: the stop is not one nobody asked for.
        (await runs.GetRunAsync(resumeRun)).ShouldNotBeNull().CancelRequestedAt.ShouldNotBeNull();
        (await runs.GetRunAsync(runId)).ShouldNotBeNull().CancelRequestedAt.ShouldNotBeNull();
        result.Run.CancelRequestedAt.ShouldNotBeNull();

        // The client repeats the decision, as it was told to; the job is written and a worker takes it.
        using (var repeated = await host.Client.PostAsJsonAsync(decide, new ApprovalDecisionRequest { Approved = true }))
        {
            repeated.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await WaitUntil.TrueAsync(
            async () => (await host.Services.GetRequiredService<IJobStore>().GetAsync("default", resumeRun))?.Status is JobStatus.Completed or JobStatus.Failed,
            "the worker to take the job the repeat wrote");

        calls.Count.ShouldBe(0, "the approved tool must not run after the cancel");
        (await runs.GetRunAsync(resumeRun)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
        sink.ClosingOf(resumeRun).ShouldHaveSingleItem();
        sink.ClosingOf(runId).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_resume_that_closes_the_decisions_run_while_the_cancel_closes_it_leaves_one_end_and_the_cancel_says_it_ended()
    {
        // The hand-off stopped before the job was written, and the cancel closes the run that asked. Just before the cancel
        // closes the run that carries the decision, the client repeats the decision: its job is written, a worker takes it,
        // finds the run that asked cancelled and closes the decision's run itself. Then the cancel's close goes on. The store
        // closes the row for one of the two: the cancel's close comes second, writes no closing event, tells no sink and
        // records no audit entry, and the cancel says the run had ended.
        var failEnqueue = false;
        var closes = 0;
        TraconTestHost? started = null;
        Uri? decide = null;
        Guid resumeRun = default;
        var sink = new RecordingRunEventSink();
        var calls = new ToolCalls();
        await using var host = await StartApprovalHostAsync(
            sink,
            calls,
            configure: builder =>
            {
                builder.Services.RunBefore<IJobStore>(
                    nameof(IJobStore.EnqueueAsync),
                    () =>
                    {
                        if (!failEnqueue)
                        {
                            return Task.CompletedTask;
                        }

                        failEnqueue = false;

                        throw new InvalidOperationException("the process stopped between the run and its job");
                    },
                    times: int.MaxValue);

                // Counted from the cancel: its first close is the run that asked, its second the decision's run. The worker's
                // own close, made inside the hook, is the third and goes through untouched.
                builder.Services.RunBefore<IRunStore>(
                    nameof(IRunStore.CompleteRunAsync),
                    async () =>
                    {
                        if (Interlocked.Increment(ref closes) != 2)
                        {
                            return;
                        }

                        using (var repeated = await started!.Client.PostAsJsonAsync(decide!, new ApprovalDecisionRequest { Approved = true }))
                        {
                            repeated.StatusCode.ShouldBe(HttpStatusCode.OK);
                        }

                        await started.WaitForRunStatusAsync(resumeRun, nameof(RunStatus.Canceled));
                    },
                    times: int.MaxValue);
            });
        started = host;

        var runId = await QueueApprovalRunAsync(host, "session-crossed-close");

        await host.WaitForRunStatusAsync(runId, "AwaitingApproval");

        var approval = (await PendingAsync(host)).ShouldHaveSingleItem();
        decide = new Uri($"/tracon/api/approvals/{approval}/decide", UriKind.Relative);

        failEnqueue = true;

        await Should.ThrowAsync<InvalidOperationException>(
            () => host.Client.PostAsJsonAsync(decide, new ApprovalDecisionRequest { Approved = true }));

        resumeRun = (await RunsOfSessionAsync(host, "session-crossed-close")).Single(id => id != runId);

        // Only the closes the cancel makes are counted from here.
        Volatile.Write(ref closes, 0);

        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        result.Outcome.ShouldBe(RunCancellationOutcome.AlreadyEnded, "the resume closed the decision's run first");
        result.Run.ShouldNotBeNull().Id.ShouldBe(resumeRun);
        result.Run.Status.ShouldBe(RunStatus.Canceled);

        var runs = host.Services.GetRequiredService<IRunStore>();

        (await runs.GetRunAsync(resumeRun)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
        (await runs.GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
        calls.Count.ShouldBe(0, "the approved tool must not run after the cancel");

        // One end for each run, and the cancel records only the close it made.
        sink.ClosingOf(resumeRun).ShouldHaveSingleItem();
        sink.ClosingOf(runId).ShouldHaveSingleItem();
        (await RunCancellationServiceTests.AuditAsync(host, resumeRun)).ShouldBeEmpty();
        (await RunCancellationServiceTests.AuditAsync(host, runId)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_cancel_reaches_the_run_a_worker_runs_for_a_decision_and_stops_a_tool_that_waits_on_its_token()
    {
        var sink = new RecordingRunEventSink();
        var calls = new ToolCalls { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = await StartApprovalHostAsync(sink, calls);

        var runId = await QueueApprovalRunAsync(host, "session-running");

        await host.WaitForRunStatusAsync(runId, "AwaitingApproval");

        var approval = (await PendingAsync(host)).ShouldHaveSingleItem();

        using var decided = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/approvals/{approval}/decide", UriKind.Relative),
            new ApprovalDecisionRequest { Approved = true });

        decided.StatusCode.ShouldBe(HttpStatusCode.OK);

        // A worker took the job: the approved tool body is running and holds on its token.
        await calls.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var resumeRun = (await RunsOfSessionAsync(host, "session-running")).Single(id => id != runId);
        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        // The request reaches the run, not the tool that began: the tool is asked to stop through its token, and the call
        // does not say the run is over.
        result.Outcome.ShouldBe(RunCancellationOutcome.Requested);
        result.Run.ShouldNotBeNull().Id.ShouldBe(resumeRun);

        (await host.WaitForRunStatusAsync(resumeRun, nameof(RunStatus.Canceled))).ShouldBe(nameof(RunStatus.Canceled));

        calls.Count.ShouldBe(1, "the tool body had begun; only its token reached it");
        (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.AwaitingApproval);
        sink.ClosingOf(resumeRun).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_cancel_of_a_run_whose_decision_was_carried_out_already_says_it_ended_and_names_the_run_that_ended()
    {
        var calls = new ToolCalls();
        await using var host = await StartApprovalHostAsync(new RecordingRunEventSink(), calls);

        var runId = await QueueApprovalRunAsync(host, "session-done");

        await host.WaitForRunStatusAsync(runId, "AwaitingApproval");

        var approval = (await PendingAsync(host)).ShouldHaveSingleItem();

        using var decided = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/approvals/{approval}/decide", UriKind.Relative),
            new ApprovalDecisionRequest { Approved = true });

        decided.StatusCode.ShouldBe(HttpStatusCode.OK);

        await WaitUntil.TrueAsync(async () => (await RunsOfSessionAsync(host, "session-done")).Count == 2, "the decision to queue its run");

        var resumeRun = (await RunsOfSessionAsync(host, "session-done")).Single(id => id != runId);

        (await host.WaitForTerminalRunAsync(resumeRun)).Status.ShouldBe(RunStatus.Completed);

        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        result.Outcome.ShouldBe(RunCancellationOutcome.AlreadyEnded);
        result.Run.ShouldNotBeNull().Id.ShouldBe(resumeRun);
        result.Run.Status.ShouldBe(RunStatus.Completed);

        // Over HTTP the answer is 409, and it says which run ended.
        using var response = await host.Client.PostAsync(new Uri($"/tracon/api/runs/{runId}/cancel", UriKind.Relative), content: null);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await TraconTestHost.ReadJsonAsync(response)).GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain(resumeRun.ToString());
        calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_cancel_and_a_decision_that_cross_leave_one_of_them_the_winner_of_the_approval()
    {
        const int Rounds = 15;

        await using var host = await StartApprovalHostAsync(new RecordingRunEventSink(), new ToolCalls(), runWorker: false);
        var approvals = host.Services.GetRequiredService<IPendingApprovalStore>();

        for (var round = 0; round < Rounds; round++)
        {
            var (runId, approvalId) = await SeedWaitingRunAsync(host, $"session-{round}");
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // The decision is written to the store alone: what is raced is the claim on the approval, and a hand-off that
            // follows it is the case of its own above.
            var deciding = Task.Run(async () =>
            {
                await start.Task;

                return await approvals.DecideAsync(approvalId, approved: true, "operator@example", DateTimeOffset.UtcNow);
            });

            var cancelling = Task.Run(async () =>
            {
                await start.Task;

                return await RunCancellationServiceTests.CancelAsync(host, runId);
            });

            start.SetResult();

            var decision = await deciding;
            var cancelled = await cancelling;

            cancelled.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
            (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);

            // Of the decision and the cancel, exactly one changed the approval, and the decision's own answer says which.
            using var stored = await host.Client.GetAsync(new Uri($"/tracon/api/approvals/{approvalId}", UriKind.Relative));
            var status = (await TraconTestHost.ReadJsonAsync(stored)).GetProperty("status").GetString();

            status.ShouldBe(decision ? "Approved" : "Expired");
        }
    }

    // --- Hosts and seeds ---

    private static Task<TraconTestHost> StartApprovalHostAsync(
        RecordingRunEventSink sink,
        ToolCalls calls,
        ManualClock? clock = null,
        bool runWorker = true,
        Action<ITraconBuilder>? configure = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                configure?.Invoke(builder);

                builder
                    .AddModelProvider(new FakeModelProvider("approval-model")
                        .CallsTool("cancel_order", new { orderId = "ORD-7" })
                        .EchoesLastToolResult())
                    .AddTool(
                        (Func<string, CancellationToken, Task<string>>)(async (orderId, token) =>
                        {
                            calls.Increment();
                            calls.Entered.TrySetResult();

                            if (calls.Hold is { } hold)
                            {
                                await hold.Task.WaitAsync(token).ConfigureAwait(false);
                            }

                            return $"{orderId} canceled.";
                        }),
                        name: "cancel_order",
                        description: "Cancels an order.",
                        configure: options => options.RequiresApproval = true)
                    .AddAgent(new AgentDefinition
                    {
                        Name = AgentName,
                        Instructions = "Give a short answer.",
                        Model = new ModelBinding { Provider = "approval-model", Model = "approval-1" },
                        ToolNames = ["cancel_order"],
                    })
                    .UseScheduling(options =>
                    {
                        options.PollInterval = TimeSpan.FromMilliseconds(20);
                        options.RunWorker = runWorker;
                    });
            },
            configureServices: services =>
            {
                services.AddSingleton<IRunEventSink>(sink);

                if (clock is not null)
                {
                    services.AddSingleton<TimeProvider>(clock);
                }
            });

    private static async Task<Guid> QueueApprovalRunAsync(TraconTestHost host, string sessionId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "cancel the order", SessionId = sessionId }),
        };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }

    /// <summary>A run that closed as waiting for a tool approval, and the approval it waits for, written as the worker writes them.</summary>
    private static async Task<(Guid RunId, Guid ApprovalId)> SeedWaitingRunAsync(TraconTestHost host, string sessionId)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var runId = TraconId.NewId();
        var now = DateTimeOffset.UtcNow;

        await runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = AgentName, StartedAt = now, TenantId = "default", SessionId = sessionId });
        await runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 0, Type = RunEventType.RunStarted, Timestamp = now, TenantId = "default" });
        await runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 1, Type = RunEventType.RunAwaitingInput, Timestamp = now, TenantId = "default" });
        await runs.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.AwaitingApproval,
            CompletedAt = now,
            EventCount = 2,
            TenantId = "default",
        });

        var approvalId = Guid.NewGuid();

        await host.Services.GetRequiredService<IPendingApprovalStore>().CreateAsync(new PendingApproval
        {
            Id = approvalId,
            TenantId = "default",
            RunId = runId,
            SessionId = sessionId,
            RequestId = $"request-{approvalId:N}",
            ToolName = "cancel_order",
            Status = ApprovalStatus.Pending,
            ExpiresAt = now.AddHours(1),
            CreatedAt = now,
        });

        return (runId, approvalId);
    }

    private static async Task<List<Guid>> PendingAsync(TraconTestHost host)
    {
        using var response = await host.Client.GetAsync(new Uri("/tracon/api/approvals/pending", UriKind.Relative));

        return [.. (await TraconTestHost.ReadJsonAsync(response)).EnumerateArray().Select(static item => item.GetProperty("id").GetGuid())];
    }

    private static async Task<List<Guid>> RunsOfSessionAsync(TraconTestHost host, string sessionId)
    {
        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/runs?sessionId={sessionId}", UriKind.Relative));

        return [.. (await TraconTestHost.ReadJsonAsync(response)).EnumerateArray().Select(static item => item.GetProperty("id").GetGuid())];
    }

    private sealed class ToolCalls
    {
        private int _count;

        /// <summary>Gets what the tool body waits on, on its token; <see langword="null"/> for a tool that returns at once.</summary>
        public TaskCompletionSource? Hold { get; init; }

        /// <summary>Gets the signal that the tool body began.</summary>
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count => Volatile.Read(ref _count);

        public void Increment() => Interlocked.Increment(ref _count);
    }
}
