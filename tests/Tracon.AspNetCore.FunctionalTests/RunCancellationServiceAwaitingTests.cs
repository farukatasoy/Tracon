using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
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
        const int Rounds = 15;

        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var accepted = 0;

        for (var round = 0; round < Rounds; round++)
        {
            var (runId, requestId) = await RunToAwaitAsync(host, SingleFlow);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Both start together and nothing waits between them: whichever reads second sees the other.
            var answering = Task.Run(async () =>
            {
                await start.Task;

                using var response = await RespondAsync(host, runId, new { requestId, approved = true });

                return response.StatusCode == HttpStatusCode.OK ? RunIdOf(await FramesAsync(response)) : (Guid?)null;
            });

            var cancelling = Task.Run(async () =>
            {
                await start.Task;

                return await RunCancellationServiceTests.CancelAsync(host, runId);
            });

            start.SetResult();

            var answerRun = await answering;
            var cancelled = await cancelling;

            cancelled.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
            (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);

            if (answerRun is { } started)
            {
                accepted++;

                // The answer that was accepted either finished before the cancel read it or was stopped by it; it is not left going.
                // A stop that reaches the engine before its first event ends the streamed run as the engine's own cancellation.
                var ended = await host.WaitForTerminalRunAsync(started);

                (ended.Status == RunStatus.Completed
                    || ended.Status == RunStatus.Canceled
                    || (ended.Status == RunStatus.Failed && string.Equals(ended.Error?.Type, nameof(OperationCanceledException), StringComparison.Ordinal)))
                    .ShouldBeTrue($"the answer's run ended {ended.Status} ({ended.Error?.Type})");
            }
        }

        // Nothing is left going: every workflow run of the host is over, and the answers it took are the ones that started a run.
        var runs = await WorkflowRunsAsync(host);

        // An answer the cancel refused after it was recorded has opened a run and closed it cancelled; it is over like the rest.
        runs.ShouldAllBe(static run => run.Status == RunStatus.Completed || run.Status == RunStatus.Canceled || run.Status == RunStatus.Failed);
        runs.Count.ShouldBeGreaterThanOrEqualTo(Rounds + accepted);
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
    public async Task A_decision_made_before_the_cancel_does_not_resume_a_cancelled_run()
    {
        // The host's clock stands still, so the worker does not poll until the test moves it: the decision is made, its resume
        // is queued, and the cancel comes before any worker looks at the job.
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

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);

        // The worker takes the job now. The person asked for the work to stop, so the approved call does not run.
        await clock.AdvanceUntilAsync(host.WaitForRunStatusAsync(resumeRun, nameof(RunStatus.Canceled)));

        calls.Count.ShouldBe(0);
        sink.ClosingOf(resumeRun).ShouldHaveSingleItem().Text.ShouldBe("The run was canceled.");
        (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
    }

    [Fact]
    public async Task A_cancel_and_a_decision_that_cross_leave_one_of_them_the_winner_of_the_approval()
    {
        const int Rounds = 15;

        await using var host = await StartApprovalHostAsync(new RecordingRunEventSink(), new ToolCalls(), runWorker: false);

        for (var round = 0; round < Rounds; round++)
        {
            var (runId, approvalId) = await SeedWaitingRunAsync(host, $"session-{round}");
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var deciding = Task.Run(async () =>
            {
                await start.Task;

                using var response = await host.Client.PostAsJsonAsync(
                    new Uri($"/tracon/api/approvals/{approvalId}/decide", UriKind.Relative),
                    new ApprovalDecisionRequest { Approved = true });

                return response.StatusCode;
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

            if (decision == HttpStatusCode.OK)
            {
                status.ShouldBe("Approved");
            }
            else
            {
                decision.ShouldBe(HttpStatusCode.Conflict);
                status.ShouldBe("Expired");
            }
        }
    }

    // --- Hosts and seeds ---

    private static Task<TraconTestHost> StartApprovalHostAsync(
        RecordingRunEventSink sink,
        ToolCalls calls,
        ManualClock? clock = null,
        bool runWorker = true)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                    .AddModelProvider(new FakeModelProvider("approval-model")
                        .CallsTool("cancel_order", new { orderId = "ORD-7" })
                        .EchoesLastToolResult())
                    .AddTool(
                        (Func<string, string>)(orderId =>
                        {
                            calls.Increment();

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

        public int Count => Volatile.Read(ref _count);

        public void Increment() => Interlocked.Increment(ref _count);
    }
}
