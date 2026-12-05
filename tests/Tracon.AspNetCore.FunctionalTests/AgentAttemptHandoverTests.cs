using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A queued agent run whose host stops while it runs is cancelled where it ran, and its job, which has an attempt left, runs
/// it again on the next host under the same run id: the second attempt opens the row the first one closed, finishes it, and
/// the row says it completed.
/// </summary>
/// <remarks>
/// <para>
/// The first attempt's row is closed <see cref="RunStatus.Canceled"/> with the <c>interrupted</c> error type: the stop was
/// the host's, not a cancel anybody asked for, and that mark is what lets the next attempt open the row again. A row closed
/// <see cref="RunStatus.Canceled"/> without the mark stays closed.
/// </para>
/// <para>
/// Two hosts share one SQLite file, one after the other, as a deployment that restarts does. The queued run's attempt limit
/// is raised to two: with the default of one the job is not run again at all.
/// </para>
/// </remarks>
public sealed class AgentAttemptHandoverTests
{
    private const string AgentName = "handover-agent";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task A_run_cut_off_by_its_host_stopping_is_finished_under_the_same_id_by_the_next_host()
    {
        using var database = new TempSqliteDatabase("attempt-handover");
        var firstSink = new RecordingRunEventSink();
        var firstTool = new HeldTool { Hold = true };
        Guid runId;

        await using (var first = await StartAsync(database, firstSink, firstTool))
        {
            runId = await QueueAsync(first);

            await firstTool.Entered.Task.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

            // Leaving the block stops the host: the worker cancels the handler's token, the tool that holds on it stops, and the
            // run is closed where it ran.
        }

        // Between the two hosts the row is what the first attempt left: cancelled, with the reason it carries.
        await using (var reader = await StartAsync(database, new RecordingRunEventSink(), new HeldTool(), runWorker: false))
        {
            var left = (await reader.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();

            left.Status.ShouldBe(RunStatus.Canceled);
            left.Error.ShouldNotBeNull("the host's stop must name itself").Type.ShouldBe(TraconErrorTypes.Interrupted);
            left.CancelRequestedAt.ShouldBeNull();
        }

        var secondSink = new RecordingRunEventSink();
        var secondTool = new HeldTool();

        // The first host stopped without giving its lease back: the job is the next host's once the lease has run out. That
        // host's clock is past the lease instead of the test waiting it out, and stands still: the test steps the worker's
        // poll timer and nothing beyond it.
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddMinutes(10));

        await using var second = await StartAsync(database, secondSink, secondTool, clock: clock);

        var finishing = WaitUntil.ValueAsync(
            () => second.Services.GetRequiredService<IJobStore>().GetAsync("default", runId).AsTask(),
            static job => job?.Status is JobStatus.Completed or JobStatus.Failed,
            "the second host to run the job's next attempt");

        await clock.AdvanceUntilAsync(finishing, within: PollInterval);

        var done = await finishing;

        done!.Status.ShouldBe(JobStatus.Completed, done.ErrorMessage);
        done.Attempt.ShouldBe(2);

        // The first host was told the run stopped, and that the host stopped it: nobody cancelled it.
        var stopped = firstSink.ClosingOf(runId).ShouldHaveSingleItem();

        stopped.Type.ShouldBe(RunEventType.RunFailed);
        stopped.Text.ShouldNotBe("The run was canceled.", StringComparer.Ordinal);

        // The second attempt ran under the same id and finished the row.
        secondTool.Count.ShouldBe(1, "the next attempt did not run the work");

        var row = (await second.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Completed);
        row.Error.ShouldBeNull("the completion of the next attempt replaces what the interruption wrote");
        secondSink.ClosingOf(runId).ShouldHaveSingleItem().Type.ShouldBe(RunEventType.RunCompleted);
    }

    private static Task<TraconTestHost> StartAsync(TempSqliteDatabase database, RecordingRunEventSink sink, HeldTool tool, bool runWorker = true, TimeProvider? clock = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseSqlite(database.ConnectionString);

                builder
                    .AddModelProvider(new FakeModelProvider("handover-model")
                        .CallsTool("hold_on")
                        .EchoesLastToolResult())
                    .AddTool(
                        (Func<CancellationToken, Task<string>>)(async token =>
                        {
                            tool.Increment();
                            tool.Entered.TrySetResult();

                            if (tool.Hold)
                            {
                                await Task.Delay(Timeout.InfiniteTimeSpan, token); // delay: simulated
                            }

                            return "held and released";
                        }),
                        name: "hold_on",
                        description: "Holds on until it is released.")
                    .AddAgent(new AgentDefinition
                    {
                        Name = AgentName,
                        Instructions = "Give a short answer.",
                        Model = new ModelBinding { Provider = "handover-model", Model = "handover-1" },
                        ToolNames = ["hold_on"],
                    })
                    .UseScheduling(options =>
                    {
                        options.PollInterval = PollInterval;
                        options.RunWorker = runWorker;
                    });
            },
            configureServices: services =>
            {
                services.AddSingleton<IRunEventSink>(sink);
                services.Configure<TraconAsyncRunOptions>(static options => options.MaxAttempts = 2);

                if (clock is not null)
                {
                    services.AddSingleton(clock);
                }
            });

    private static async Task<Guid> QueueAsync(TraconTestHost host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "hold on" }),
        };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }

    private sealed class HeldTool
    {
        private int _count;

        /// <summary>Gets whether the tool holds on its token until the run is stopped.</summary>
        public bool Hold { get; init; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count => Volatile.Read(ref _count);

        public void Increment() => Interlocked.Increment(ref _count);
    }
}
