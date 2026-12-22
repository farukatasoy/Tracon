using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Tracon.Workflows.UnitTests.Fakes;
using FrameworkRunStatus = Microsoft.Agents.AI.Workflows.RunStatus;

namespace Tracon.Workflows.UnitTests;

/// <summary>
/// When a workflow event stream has ended: whether the run is read again on a new one.
/// </summary>
/// <remarks>
/// The runner sends a turn token while the framework's run loop runs on its own thread, so the loop can halt for the pass
/// before the token's. A resume of a run that waits meets this most: the loop republishes the open request and halts at
/// once. When that halt ends the stream before the pass of the token was read, the run used to be recorded as completed,
/// with no request to answer (seen once in CI, on Windows).
/// </remarks>
public sealed class StreamReopenRuleTests
{
    [Theory]
    [InlineData(FrameworkRunStatus.Running)]
    [InlineData(FrameworkRunStatus.PendingRequests)]
    [InlineData(FrameworkRunStatus.Idle)]
    public void A_turn_that_was_not_read_is_read_whatever_the_status_says(FrameworkRunStatus status)
        => StreamReopenRule.ReadAgain(status, turnUnread: true, responded: false, readSinceResponse: false).ShouldBeTrue();

    [Fact]
    public void A_run_the_framework_reports_as_running_is_read_although_no_answer_was_sent()
        => StreamReopenRule.ReadAgain(FrameworkRunStatus.Running, turnUnread: false, responded: false, readSinceResponse: false)
            .ShouldBeTrue();

    [Theory]
    [InlineData(FrameworkRunStatus.PendingRequests)]
    [InlineData(FrameworkRunStatus.Idle)]
    [InlineData(FrameworkRunStatus.Ended)]
    public void A_halted_run_that_owes_nothing_is_not_read_again(FrameworkRunStatus status)
        => StreamReopenRule.ReadAgain(status, turnUnread: false, responded: false, readSinceResponse: false).ShouldBeFalse();

    [Theory]
    [InlineData(FrameworkRunStatus.Running, true, true)]
    [InlineData(FrameworkRunStatus.PendingRequests, true, true)]
    [InlineData(FrameworkRunStatus.Idle, false, true)]
    [InlineData(FrameworkRunStatus.Idle, true, false)]
    [InlineData(FrameworkRunStatus.Ended, false, true)]
    [InlineData(FrameworkRunStatus.Ended, true, false)]
    public void After_an_answer_the_status_and_what_was_read_decide(
        FrameworkRunStatus status,
        bool readSinceResponse,
        bool readAgain)
        => StreamReopenRule.ReadAgain(status, turnUnread: false, responded: true, readSinceResponse).ShouldBe(readAgain);

    /// <summary>The two facts of the framework the rule for a turn token stands on, in the order of the race.</summary>
    /// <remarks>
    /// The race: the run loop halts for the republished request before the token is in. Made here without the race, by
    /// reading that pass to its halt before the token is sent. That stream carries no
    /// <see cref="WorkflowStartedEvent"/>, and the next one, for the token, does. When a framework release changes either,
    /// this test fails: look at <see cref="StreamReopenRule"/> again then.
    /// </remarks>
    [Fact]
    public async Task The_pass_of_a_turn_token_is_announced_and_the_pass_that_only_republishes_a_request_is_not()
    {
        var token = TestContext.Current.CancellationToken;
        var checkpoints = CheckpointManager.CreateInMemory();
        var input = new List<ChatMessage> { new(ChatRole.User, "go") };
        CheckpointInfo waiting;

        await using (var first = await InProcessExecution.RunStreamingAsync(BuildAskOnce(), input, checkpoints, "turn-pass", token))
        {
            (await first.TrySendMessageAsync(new TurnToken(emitEvents: true))).ShouldBeTrue();
            (await ReadToHaltAsync(first, token)).ShouldContain(static item => item is RequestInfoEvent);

            waiting = first.LastCheckpoint.ShouldNotBeNull();
        }

        await using var resumed = await InProcessExecution.ResumeStreamingAsync(BuildAskOnce(), waiting, checkpoints, token);

        var republished = await ReadToHaltAsync(resumed, token);

        republished.ShouldContain(static item => item is RequestInfoEvent);
        republished.ShouldNotContain(static item => item is WorkflowStartedEvent);
        (await resumed.GetStatusAsync(token)).ShouldBe(FrameworkRunStatus.PendingRequests);

        (await resumed.TrySendMessageAsync(new TurnToken(emitEvents: true))).ShouldBeTrue();

        (await ReadToHaltAsync(resumed, token))[0].ShouldBeOfType<WorkflowStartedEvent>();
    }

    /// <summary>The fact of the framework the rule for an ended run stands on.</summary>
    /// <remarks>
    /// The race: the step that follows an answer fails before the runner reads the status. Made here without the race, by
    /// reading nothing after the answer until the run loop has ended.
    /// </remarks>
    [Fact]
    public async Task A_step_that_fails_after_an_answer_ends_the_run_and_a_new_stream_still_carries_the_failure()
    {
        var token = TestContext.Current.CancellationToken;
        var input = new List<ChatMessage> { new(ChatRole.User, "go") };
        var workflow = BuildAskOnce(static _ => throw new InvalidOperationException("the step after the answer failed"));

        await using var run = await InProcessExecution.RunStreamingAsync(
            workflow, input, CheckpointManager.CreateInMemory(), "failed-answer", token);

        (await run.TrySendMessageAsync(new TurnToken(emitEvents: true))).ShouldBeTrue();
        var asked = (await ReadToHaltAsync(run, token)).OfType<RequestInfoEvent>().ShouldHaveSingleItem();

        await run.SendResponseAsync(asked.Request.CreateResponse(true));
        await WaitUntil.TrueAsync(
            async () => await run.GetStatusAsync(token) == FrameworkRunStatus.Ended,
            "the run loop to end on the failed step",
            cancellationToken: token);

        (await ReadToHaltAsync(run, token)).ShouldContain(static item => item is WorkflowErrorEvent);
    }

    [Fact]
    public async Task A_run_that_a_step_asks_to_halt_is_not_read_past_the_halt()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualClock();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new WorkflowTestHost().CreateRunnerWithTimeProvider(
            clock,
            configure: null,
            services: null,
            new CodeWorkflowRegistration("halting", "Halts from its first step.", _ => BuildHalting(release.Task)));

        var reading = ReadRunAsync(runner, "halting", token);

        // The halt ends the first stream while its step still runs, so the runner waits on a new one.
        await WaitUntil.TrueAsync(
            () => reading.IsCompleted || clock.Pending.Contains(StalledStreamGuard.Grace),
            "the runner to end the run or to wait on a new stream");

        release.SetResult();

        var events = await reading.WaitAsync(WaitUntil.DefaultTimeout, token);

        events.ShouldNotContain(static item => item.Type == RunEventType.WorkflowOutput);
        events[^1].Type.ShouldBe(RunEventType.RunCompleted);
    }

    private static async Task<List<RunEvent>> ReadRunAsync(WorkflowRunner runner, string name, CancellationToken cancellationToken)
    {
        var events = new List<RunEvent>();
        var request = new WorkflowRunRequest { WorkflowName = name, Message = "go" };

        await foreach (var runEvent in runner.RunStreamingAsync(request, cancellationToken))
        {
            events.Add(runEvent);
        }

        return events;
    }

    private static Workflow BuildHalting(Task released)
    {
        var halt = ExecutorBindingExtensions.BindAsExecutor<List<ChatMessage>, string>(
            async (_, context, _) =>
            {
                await context.RequestHaltAsync();
                await released;

                return "halted";
            },
            id: "halt");

        var after = ExecutorBindingExtensions.BindAsExecutor<string, string>(static text => text, id: "after");

        return new WorkflowBuilder(halt)
            .AddEdge(halt, after)
            .WithOutputFrom(after)
            .Build();
    }

    private static async Task<List<WorkflowEvent>> ReadToHaltAsync(StreamingRun run, CancellationToken cancellationToken)
    {
        var events = new List<WorkflowEvent>();

        await foreach (var item in run.WatchStreamAsync(blockOnPendingRequest: false, cancellationToken))
        {
            events.Add(item);
        }

        return events;
    }

    private static Workflow BuildAskOnce() => BuildAskOnce(static approved => approved ? "yes" : "no");

    private static Workflow BuildAskOnce(Func<bool, string> answer)
    {
        var start = new AskOnTurnExecutor();
        var port = RequestPort.Create<string, bool>("answer-port").BindAsExecutor(allowWrappedRequests: false);
        var end = ExecutorBindingExtensions.BindAsExecutor(answer, id: "end");

        return new WorkflowBuilder(start)
            .AddEdge(start, port)
            .AddEdge(port, end)
            .WithOutputFrom(end)
            .Build();
    }

    /// <summary>A start step that takes turn tokens, as an agent step does, and asks when the turn has messages.</summary>
    private sealed class AskOnTurnExecutor() : ChatProtocolExecutor("start", new ChatProtocolExecutorOptions { AutoSendTurnToken = false })
    {
        protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocolBuilder)
            => base.ConfigureProtocol(protocolBuilder).SendsMessage<string>();

        protected override ValueTask TakeTurnAsync(
            List<ChatMessage> messages,
            IWorkflowContext context,
            bool? emitEvents,
            CancellationToken cancellationToken = default)
            => messages.Count == 0 ? default : context.SendMessageAsync("approve?", cancellationToken);
    }
}
