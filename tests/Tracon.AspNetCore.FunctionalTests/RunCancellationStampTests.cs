using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Every cancellation <see cref="IRunCancellationService"/> reaches writes <see cref="RunRecord.CancelRequestedAt"/> on the
/// run's row, before the run closes: a sink that reads the run when it hears the end can tell a stop somebody asked for
/// from one nobody did.
/// </summary>
/// <remarks>
/// Before, only a run held by another instance got the request on its row; a queued run, a run this process executed and a
/// run that waited for a person all closed <see cref="RunStatus.Canceled"/> with nothing on the row that said who stopped
/// them, the same row a host shutdown leaves.
/// </remarks>
public sealed class RunCancellationStampTests
{
    private static readonly Uri RunUri = new("/tracon/api/agents/kod-agent/run", UriKind.Relative);

    [Fact]
    public async Task A_queued_run_that_is_cancelled_says_who_stopped_it_when_the_sink_hears_the_end()
    {
        var sink = new StoreReadingSink();
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                builder.AddAgent(TestData.Definition());
                builder.UseScheduling(static options => options.RunWorker = false);
            },
            configureServices: services => services.AddSingleton<IRunEventSink>(sp => sink.Attach(sp)));

        var runId = await QueueAsync(host);

        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().CancelRequestedAt.ShouldNotBeNull();

        var seen = sink.SeenAtTheEndOf(runId);

        seen.Status.ShouldBe(RunStatus.Canceled);
        seen.Error.ShouldBeNull();
        seen.CancelRequestedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_caller_that_goes_away_while_the_request_is_stamped_still_leaves_the_queued_run_closed_and_audited()
    {
        // The job is cancelled before the stamp, the row is closed after it: a caller that goes away in between must not leave
        // a cancelled job beside a row that stays Queued for good, with no audit entry.
        using var caller = new CancellationTokenSource();
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.AddAgent(TestData.Definition());
                builder.UseScheduling(static options => options.RunWorker = false);
                builder.Services.RunBefore<IRunStore>(
                    nameof(IRunStore.RequestCancellationAsync),
                    () =>
                    {
                        caller.Cancel();

                        return Task.CompletedTask;
                    },
                    times: int.MaxValue);
            });

        var runId = await QueueAsync(host);

        await using var scope = host.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IRunCancellationService>().CancelAsync(runId, "the user went away", caller.Token);

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        caller.IsCancellationRequested.ShouldBeTrue("the hook ran before the request was stamped");

        var run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();

        run.Status.ShouldBe(RunStatus.Canceled);
        run.CancelRequestedAt.ShouldNotBeNull();
        (await RunCancellationServiceTests.AuditAsync(host, runId)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_run_this_process_executes_without_a_job_says_who_stopped_it_when_the_sink_hears_the_end()
    {
        var sink = new StoreReadingSink();
        var hanging = new HangingModelProvider("hanging", respectsCancellation: true);
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .AddModelProvider(hanging)
                .AddAgent(TestData.Definition() with { Model = new ModelBinding { Provider = hanging.Name, Model = "hanging-1" } }),
            configureServices: services => services.AddSingleton<IRunEventSink>(sp => sink.Attach(sp)));

        // A direct run: no job holds it, only this process's registration.
        var call = host.Client.PostAsJsonAsync(RunUri, new AgentRunRequest { Message = "hello" });

        await hanging.Started.WaitAsync(TimeSpan.FromSeconds(30));

        var runId = host.Services.GetRequiredService<IRunCancellationRegistry>().ActiveRunIds.ShouldHaveSingleItem();

        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        result.Outcome.ShouldBe(RunCancellationOutcome.Requested);
        result.Run.ShouldNotBeNull().CancelRequestedAt.ShouldNotBeNull();

        using (await call)
        {
        }

        await host.WaitForRunStatusAsync(runId, nameof(RunStatus.Canceled));

        var seen = sink.SeenAtTheEndOf(runId);

        seen.Status.ShouldBe(RunStatus.Canceled);
        seen.CancelRequestedAt.ShouldNotBeNull("the request is on the row before the run's token is cancelled");
    }

    [Fact]
    public async Task A_waiting_workflow_run_that_is_cancelled_says_who_stopped_it_when_the_sink_hears_the_end()
    {
        var sink = new StoreReadingSink();
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(configureServices: services => services.AddSingleton<IRunEventSink>(sp => sink.Attach(sp)));

        var (runId, _) = await RunToAwaitAsync(host, BranchFlow);

        var result = await RunCancellationServiceTests.CancelAsync(host, runId);

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().CancelRequestedAt.ShouldNotBeNull();

        var seen = sink.SeenAtTheEndOf(runId);

        seen.Status.ShouldBe(RunStatus.Canceled);
        seen.CancelRequestedAt.ShouldNotBeNull();
        seen.Text.ShouldBe("The run was canceled.");
    }

    private static async Task<Guid> QueueAsync(TraconTestHost host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RunUri) { Content = JsonContent.Create(new AgentRunRequest { Message = "hello" }) };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request);

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }
}

/// <summary>
/// A sink that reads the run back from the store the moment it hears a closing event, as a host that maps its own records
/// from the sink does.
/// </summary>
internal sealed class StoreReadingSink : IRunEventSink
{
    private readonly Dictionary<Guid, Seen> _seen = [];
    private IServiceProvider? _services;

    /// <summary>What the store said about a run when the sink heard its end.</summary>
    /// <param name="Status">The status of the row.</param>
    /// <param name="Error">The error of the row.</param>
    /// <param name="CancelRequestedAt">The cancellation request on the row.</param>
    /// <param name="Text">The text of the closing event.</param>
    /// <param name="Payload">The payload of the closing event.</param>
    internal sealed record Seen(RunStatus Status, RunError? Error, DateTimeOffset? CancelRequestedAt, string? Text, string? Payload);

    /// <summary>Gives the sink the host's services; called by the registration.</summary>
    /// <param name="services">The host's services.</param>
    /// <returns>This sink.</returns>
    public StoreReadingSink Attach(IServiceProvider services)
    {
        _services = services;

        return this;
    }

    /// <summary>Gets what the store said about the run at its end.</summary>
    /// <param name="runId">The run.</param>
    /// <returns>What was read.</returns>
    public Seen SeenAtTheEndOf(Guid runId)
    {
        lock (_seen)
        {
            _seen.TryGetValue(runId, out var seen).ShouldBeTrue($"the sink to have heard the end of run {runId}");

            return seen!;
        }
    }

    /// <inheritdoc />
    public async ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
    {
        if (runEvent.Type is not (RunEventType.RunCompleted or RunEventType.RunFailed or RunEventType.RunAwaitingInput))
        {
            return;
        }

        // The event's own tenant, as a sink reads it: the writing thread may not belong to it.
        using var tenant = AmbientTenantScope.Begin(runEvent.TenantId ?? "default");

        var row = await _services!.GetRequiredService<IRunStore>().GetRunAsync(runEvent.RunId, CancellationToken.None);

        lock (_seen)
        {
            _seen[runEvent.RunId] = new Seen(
                row?.Status ?? RunStatus.Running,
                row?.Error,
                row?.CancelRequestedAt,
                runEvent.Text,
                runEvent.Payload);
        }
    }
}
