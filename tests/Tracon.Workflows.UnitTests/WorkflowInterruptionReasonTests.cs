using Microsoft.Extensions.AI;
using Tracon.Workflows.UnitTests.Fakes;

namespace Tracon.Workflows.UnitTests;

/// <summary>
/// A queued workflow run that its worker stopping or a lost job lease cut short closes <see cref="RunStatus.Canceled"/> and
/// says so: its error type is <see cref="TraconErrorTypes.Interrupted"/> and its closing event names the stop. A job that was
/// cancelled is a stop somebody asked for and carries no reason.
/// </summary>
/// <remarks>
/// Before, all three closed with the same row: <c>Canceled</c>, no error, the fixed sentence. A host that keeps its own
/// record in step with the run from a sink could not tell a deploy from an operator's cancel. The job attempt is opened in
/// the test's own body, the way the worker opens it around its handler; the run's token is cancelled from inside the graph,
/// where a worker's cancel lands.
/// </remarks>
public sealed class WorkflowInterruptionReasonTests
{
    public static TheoryData<string, bool, string?> Stops => new()
    {
        { "worker-stopping", true, "The host stopped while this workflow run was executing; its job will continue it from the latest checkpoint." },
        { "worker-stopping", false, "The host stopped while this workflow run was executing." },
        { "lease-lost", true, "The worker lost the lease on this workflow run's job." },
        { "job-cancelled", true, null },
    };

    [Theory]
    [MemberData(nameof(Stops))]
    public async Task A_run_its_job_stopped_says_whether_somebody_asked(string stop, bool resumeInterruptedRuns, string? expected)
    {
        var host = new WorkflowTestHost("one");

        using var stopping = new CancellationTokenSource();
        using var cancelled = new CancellationTokenSource();
        using var leaseLost = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();

        var source = stop switch
        {
            "worker-stopping" => stopping,
            "lease-lost" => leaseLost,
            _ => cancelled,
        };

        host.AddFunction<List<ChatMessage>, List<ChatMessage>>(
            "slow",
            async (messages, _, cancellationToken) =>
            {
                // The worker's source fires first, then the handler's token: the order the worker cancels in.
                await source.CancelAsync().ConfigureAwait(false);
                await caller.CancelAsync().ConfigureAwait(false);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false); // delay: simulated

                return messages;
            });

        await SaveChainAsync(host);

        var runner = host.CreateRunner(options =>
        {
            options.RunTimeout = TimeSpan.FromMinutes(5);
            options.ResumeInterruptedRuns = resumeInterruptedRuns;
        });

        // Opened in this method's own body, as the worker opens it around the handler it calls.
        using (AmbientJobAttempt.Begin(new JobAttemptSignals(
                   maxDuration: null,
                   workerStopping: stopping.Token,
                   cancelled: cancelled.Token,
                   deadline: CancellationToken.None,
                   leaseLost: leaseLost.Token)))
        {
            // Whether the stream ends quietly or surfaces the cancellation depends on an append in flight; the row and the
            // stored closing event are written on both paths.
            try
            {
                await foreach (var _ in runner.RunStreamingAsync(
                                   new WorkflowRunRequest { WorkflowName = "chain", Message = "hello" },
                                   caller.Token))
                {
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        var run = (await host.RunStore.QueryRunsAsync(new RunQuery { OnlyRootRuns = false, Take = 100 }))
            .Single(static candidate => candidate.Kind == RunKind.Workflow);
        var closing = (await host.RunStore.ReadEventsAsync(run.Id).ToListAsync())[^1];

        run.Status.ShouldBe(RunStatus.Canceled, "an interruption stops a run, it does not fault one; its job may continue it");
        run.CancelRequestedAt.ShouldBeNull("nobody called the cancellation service");
        closing.Type.ShouldBe(RunEventType.RunFailed);

        if (expected is null)
        {
            run.Error.ShouldBeNull("a cancelled job is a stop somebody asked for");
            closing.Text.ShouldBe("The run was canceled.");

            return;
        }

        run.Error.ShouldNotBeNull();
        run.Error.Type.ShouldBe(TraconErrorTypes.Interrupted);
        run.Error.Message.ShouldBe(expected);
        closing.Text.ShouldBe(expected, "the stored closing event and the sinks carry the reason, not the fixed sentence");
    }

    private static async Task SaveChainAsync(WorkflowTestHost host)
        => await host.SaveAsync(new WorkflowDefinition
        {
            Name = "chain",
            Kind = WorkflowKind.Sequential,
            Nodes =
            [
                new WorkflowNodeReference { Name = "one", Kind = WorkflowNodeKind.Agent },
                new WorkflowNodeReference { Name = "slow", Kind = WorkflowNodeKind.Function },
            ],
        });
}
