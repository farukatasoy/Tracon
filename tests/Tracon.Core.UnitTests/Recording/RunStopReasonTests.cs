using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// An agent run that its worker stopping or a lost job lease cut short closes <see cref="RunStatus.Canceled"/> and says so:
/// its error type is <see cref="TraconErrorTypes.Interrupted"/>, the mark that lets the job's next attempt open the row again
/// under the same id. A job that was cancelled, and a run that no job carries, is a stop somebody asked for: no mark, and the
/// row stays closed. A run whose row was cancelled before it began does not begin at all.
/// </summary>
/// <remarks>
/// The job attempt is opened in the test's own body, the way the worker opens it around its handler. The worker's source
/// fires first, then the caller's token: the order the worker cancels in.
/// </remarks>
public sealed class RunStopReasonTests
{
    public static TheoryData<string, bool> Stops => new()
    {
        { "worker-stopping", false },
        { "worker-stopping", true },
        { "lease-lost", false },
        { "lease-lost", true },
        { "job-cancelled", false },
        { "job-cancelled", true },
        { "no-job", false },
        { "no-job", true },
    };

    [Theory]
    [MemberData(nameof(Stops))]
    public async Task A_run_its_job_stopped_carries_the_mark_only_when_nobody_asked(string stop, bool streaming)
    {
        var store = new InMemoryRunStore();
        var agent = CreateAgent(store, new BlockingChatClient());

        using var stopping = new CancellationTokenSource();
        using var cancelled = new CancellationTokenSource();
        using var leaseLost = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();

        Task running;

        if (string.Equals(stop, "no-job", StringComparison.Ordinal))
        {
            running = RunAsync(agent, streaming, caller.Token);
        }
        else
        {
            // Opened in this method's own body, as the worker opens it around the handler it calls.
            using (AmbientJobAttempt.Begin(new JobAttemptSignals(
                       maxDuration: null,
                       workerStopping: stopping.Token,
                       cancelled: cancelled.Token,
                       deadline: CancellationToken.None,
                       leaseLost: leaseLost.Token)))
            {
                running = RunAsync(agent, streaming, caller.Token);
            }
        }

        await WaitUntil.TrueAsync(async () => (await store.QueryRunsAsync(new RunQuery())).Count == 1, "the run to open its row");

        var source = stop switch
        {
            "worker-stopping" => stopping,
            "lease-lost" => leaseLost,
            "job-cancelled" => cancelled,
            _ => null,
        };

        if (source is not null)
        {
            await source.CancelAsync();
        }

        await caller.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => running);

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();

        run.Status.ShouldBe(RunStatus.Canceled, "a stop does not fault a run");

        if (stop is "worker-stopping" or "lease-lost")
        {
            run.Error.ShouldNotBeNull().Type.ShouldBe(TraconErrorTypes.Interrupted);
            (await store.StartRunAsync(new RunStartInfo { RunId = run.Id, AgentName = run.AgentName, StartedAt = DateTimeOffset.UtcNow }))
                .Status.ShouldBe(RunStatus.Running, "the job's next attempt opens the row again");
        }
        else
        {
            run.Error.ShouldBeNull("a stop somebody asked for carries no reason");
            (await store.StartRunAsync(new RunStartInfo { RunId = run.Id, AgentName = run.AgentName, StartedAt = DateTimeOffset.UtcNow }))
                .Status.ShouldBe(RunStatus.Canceled, "a cancelled row stays cancelled");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_whose_row_was_cancelled_before_it_began_does_not_call_the_model_and_is_not_failed(bool streaming)
    {
        var store = new InMemoryRunStore();
        var client = new FakeChatClient();
        var agent = CreateAgent(store, client);
        var runId = TraconId.NewId();

        // The run was queued, then cancelled before a worker opened it.
        await store.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "test-agent", StartedAt = DateTimeOffset.UtcNow, Status = RunStatus.Queued });
        (await store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = RunStatus.Canceled, CompletedAt = DateTimeOffset.UtcNow }))
            .ShouldBeTrue();

        var options = new TraconRunOptions { RunId = runId };

        // The refusal reaches the caller as a cancellation: the run did not begin and has no answer.
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            if (streaming)
            {
                await foreach (var _ in agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "do the work")], session: null, options))
                {
                }
            }
            else
            {
                await agent.RunAsync([new ChatMessage(ChatRole.User, "do the work")], session: null, options);
            }
        });

        client.CallCount.ShouldBe(0, "the cancelled run reached the model");

        var row = (await store.GetRunAsync(runId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Canceled, "a refused start is not a failed run");
        row.Error.ShouldBeNull();
        (await store.GetLastEventSequenceAsync(runId)).ShouldBeNull("a run that did not begin writes no event");
    }

    private static Task RunAsync(RunRecordingAgent agent, bool streaming, CancellationToken cancellationToken)
        => streaming
            ? Task.Run(
                async () =>
                {
                    await foreach (var _ in agent.RunStreamingAsync("write a long piece of text", cancellationToken: cancellationToken))
                    {
                    }
                },
                CancellationToken.None)
            : agent.RunAsync("write a long piece of text", cancellationToken: cancellationToken);

    private static RunRecordingAgent CreateAgent(InMemoryRunStore store, IChatClient client)
    {
        var compiler = new AgentDefinitionCompiler(
            TestData.Providers(new FakeModelProvider(client)),
            TestData.Registry());

        return TestRunRecording.Agent(
            compiler.Compile(TestData.Definition()),
            store,
            FixedTenantContext.Default,
            new TraconRunRecordingOptions(),
            NullLogger<RunRecordingAgent>.Instance);
    }
}
