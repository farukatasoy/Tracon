using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A queued agent run that is cancelled on another host after a worker leased its job and before the worker opened its row
/// stays cancelled: the worker's open does not write the row back to running, the model is never called, and the sinks hear
/// one end.
/// </summary>
/// <remarks>
/// Two hosts share one SQLite file: the one that queues and cancels does not hold the run, so it closes the row itself, the
/// way an instance that does not run the job does. The worker host stops at the call that opens the row, the cancel runs to
/// its end there, and only then does the open go on.
/// </remarks>
public sealed class RunStartAfterCancelRaceTests
{
    private const string AgentName = "race-agent";

    [Fact]
    public async Task A_queued_run_cancelled_before_its_worker_opens_it_does_not_run()
    {
        using var database = new TempSqliteDatabase("start-after-cancel");
        var sink = new RecordingRunEventSink();
        var workerModel = new FakeModelProvider("race-model").RespondsWith("the work is done");

        await using var api = await StartAsync(database, sink, new FakeModelProvider("race-model").RespondsWith("unused"), runWorker: false);

        var runId = await QueueAsync(api);
        RunCancellationResult? cancelled = null;
        var cancelRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The worker host is started after the job is queued, so the one open its store sees is the worker's.
        var worker = await StartAsync(
            database,
            sink,
            workerModel,
            runWorker: true,
            configure: builder => builder.Services.RunBefore<IRunStore>(
                nameof(IRunStore.StartRunAsync),
                async () =>
                {
                    cancelled = await RunCancellationServiceTests.CancelAsync(api, runId);
                    cancelRan.TrySetResult();
                }));

        try
        {
            await cancelRan.Task.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        }
        finally
        {
            // Stopping the host waits for the handler that holds the job: whatever the worker does with the run, it has done
            // it once this returns.
            await worker.DisposeAsync();
        }

        cancelled.ShouldNotBeNull("the worker never reached the open of the row").Outcome.ShouldBe(RunCancellationOutcome.Canceled);

        (await api.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);
        workerModel.Requests.Count.ShouldBe(0, "the cancelled run reached the model");
        sink.ClosingOf(runId).ShouldHaveSingleItem().Text.ShouldBe("The run was canceled.");
    }

    private static Task<TraconTestHost> StartAsync(
        TempSqliteDatabase database,
        RecordingRunEventSink sink,
        FakeModelProvider model,
        bool runWorker,
        Action<ITraconBuilder>? configure = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseSqlite(database.ConnectionString);
                configure?.Invoke(builder);

                builder
                    .AddModelProvider(model)
                    .AddAgent(new AgentDefinition
                    {
                        Name = AgentName,
                        Instructions = "Give a short answer.",
                        Model = new ModelBinding { Provider = "race-model", Model = "race-1" },
                    })
                    .UseScheduling(options =>
                    {
                        options.PollInterval = TimeSpan.FromMilliseconds(20);
                        options.RunWorker = runWorker;
                    });
            },
            configureServices: services => services.AddSingleton<IRunEventSink>(sink));

    private static async Task<Guid> QueueAsync(TraconTestHost host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "do the work" }),
        };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }
}
