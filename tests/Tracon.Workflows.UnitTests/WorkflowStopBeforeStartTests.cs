using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracon.Tests.Common;
using Tracon.Tests.Workflows;
using Tracon.Workflows.UnitTests.Fakes;

namespace Tracon.Workflows.UnitTests;

/// <summary>
/// A workflow run stopped before its row opens ends Canceled, with the deadline named when it was the deadline, and its
/// stream ends with the closing event the store and the sinks have.
/// </summary>
/// <remarks>
/// The stop used to escape the runner as an exception before the first event. An endpoint that had opened the row ahead
/// of the run read that as a failure and closed the row Failed, while the runner told the sinks and the webhooks Canceled:
/// two terminal events, and a status that named a failure nobody had.
/// </remarks>
public sealed class WorkflowStopBeforeStartTests
{
    private const string Tenant = "test";

    [Fact]
    public async Task A_run_whose_caller_stops_before_its_row_opens_closes_the_row_opened_ahead_of_it_Canceled()
    {
        var host = await HostAsync();
        var sink = new CountingSink();
        var runId = await OpenAheadAsync(host);
        var runner = Runner(host, host.RunStore, sink);

        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        var events = await ReadAsync(runner.RunStreamingAsync(Request(runId), stopped.Token));

        var closing = events.ShouldHaveSingleItem("the stream says how the run ended instead of throwing");
        closing.Type.ShouldBe(RunEventType.RunFailed);
        closing.Text.ShouldBe("The run was canceled.");

        var row = (await host.RunStore.GetRunAsync(runId)).ShouldNotBeNull();
        row.Status.ShouldBe(RunStatus.Canceled);
        row.Error.ShouldBeNull("the caller asked for the stop, so nothing names a reason");
        (await StoredAsync(host, runId)).ShouldHaveSingleItem().Sequence.ShouldBe(closing.Sequence);
        sink.Terminal(runId).ShouldBe(1, "the sinks hear one end");
    }

    [Fact]
    public async Task A_run_under_a_given_id_with_no_row_is_told_to_its_sinks_and_writes_nothing()
    {
        var host = await HostAsync();
        var sink = new CountingSink();
        var runId = Guid.NewGuid();
        var runner = Runner(host, host.RunStore, sink);

        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        var events = await ReadAsync(runner.RunStreamingAsync(Request(runId), stopped.Token));

        events.ShouldHaveSingleItem().Type.ShouldBe(RunEventType.RunFailed);
        (await host.RunStore.GetRunAsync(runId)).ShouldBeNull("a stop before the row opened opens no row");
        (await StoredAsync(host, runId)).ShouldBeEmpty();
        sink.Terminal(runId).ShouldBe(1);
    }

    [Fact]
    public async Task A_run_whose_deadline_passes_before_its_row_opens_names_the_deadline()
    {
        var host = await HostAsync();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var runId = await OpenAheadAsync(host);

        // The run's read of the row it was opened with is where the deadline passes.
        var advanced = 0;
        var store = FaultProxy<IRunStore>.Create(
            host.RunStore,
            new FaultPlan
            {
                OnCall = call =>
                {
                    if (string.Equals(call.Method, nameof(IRunStore.GetRunAsync), StringComparison.Ordinal)
                        && Interlocked.Exchange(ref advanced, 1) == 0)
                    {
                        clock.Advance(TimeSpan.FromMinutes(5));
                    }
                },
            });
        var runner = Runner(host, store, sink: null, clock, runTimeout: TimeSpan.FromMinutes(1));

        var events = await ReadAsync(runner.RunStreamingAsync(Request(runId), CancellationToken.None));

        events.ShouldHaveSingleItem().Type.ShouldBe(RunEventType.RunFailed);

        var row = (await host.RunStore.GetRunAsync(runId)).ShouldNotBeNull();
        row.Status.ShouldBe(RunStatus.Canceled);
        row.Error.ShouldNotBeNull("the deadline is the one stop nobody asked for, so it names itself").Message.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_run_whose_row_was_cancelled_before_it_opened_does_not_start_its_graph_and_writes_nothing()
    {
        // The job of a queued workflow run is cancelled on an instance that does not hold the run, after a worker took it:
        // that instance closes the row and announces the end. The worker's open then finds the row cancelled. The graph does
        // not start; the stream still ends, but the store and the sinks get no second end.
        var host = await HostAsync();
        var sink = new CountingSink();
        var runId = await OpenAheadAsync(host);
        var runner = Runner(host, host.RunStore, sink);

        (await host.RunStore.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Canceled,
            CompletedAt = DateTimeOffset.UtcNow,
            TenantId = Tenant,
        })).ShouldBeTrue();

        var events = await ReadAsync(runner.RunStreamingAsync(Request(runId), CancellationToken.None));

        var closing = events.ShouldHaveSingleItem("the graph did not start: the stream carries only its end");
        closing.Type.ShouldBe(RunEventType.RunFailed);

        var row = (await host.RunStore.GetRunAsync(runId)).ShouldNotBeNull();
        row.Status.ShouldBe(RunStatus.Canceled);
        row.Error.ShouldBeNull();
        (await StoredAsync(host, runId)).ShouldBeEmpty("the canceller's end is the one on record");
        sink.Terminal(runId).ShouldBe(0, "the canceller told the sinks");
        (await host.RunStore.QueryRunsAsync(new RunQuery { OnlyRootRuns = false, Take = 10 })).ShouldHaveSingleItem("no participant run was opened");
    }

    private static WorkflowRunRequest Request(Guid runId) => new() { WorkflowName = "chain", Message = "hello", RunId = runId };

    private static async Task<WorkflowTestHost> HostAsync()
    {
        var host = new WorkflowTestHost();
        host.AddAgent("first", new SweepAgent("first", new FaultPlan()));

        await host.SaveAsync(new WorkflowDefinition
        {
            Name = "chain",
            Kind = WorkflowKind.Sequential,
            AgentNames = ["first"],
        });

        return host;
    }

    private static async Task<Guid> OpenAheadAsync(WorkflowTestHost host)
    {
        var runId = Guid.NewGuid();

        await host.RunStore.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "chain",
            Kind = RunKind.Workflow,
            WorkflowName = "chain",
            Status = RunStatus.Queued,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = Tenant,
        });

        return runId;
    }

    private static WorkflowRunner Runner(
        WorkflowTestHost host,
        IRunStore store,
        IRunEventSink? sink,
        TimeProvider? clock = null,
        TimeSpan? runTimeout = null)
    {
        var catalog = new WorkflowCatalog(
            [],
            host.DefinitionStore,
            host.Compiler,
            host.TenantContext,
            new ServiceCollection().BuildServiceProvider());

        var options = new TraconWorkflowOptions();

        if (runTimeout is { } timeout)
        {
            options.RunTimeout = timeout;
        }

        return TestWorkflowRunner.Create(
            catalog,
            store,
            host.CheckpointStore,
            host.TenantContext,
            Options.Create(options),
            Options.Create(new TraconOptions()),
            NullLogger<WorkflowRunner>.Instance,
            timeProvider: clock,
            sinks: sink is null ? null : [sink],
            agentCache: host.AgentCache);
    }

    private static async Task<List<RunEvent>> ReadAsync(IAsyncEnumerable<RunEvent> stream)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in stream)
        {
            events.Add(runEvent);
        }

        return events;
    }

    private static async Task<List<RunEvent>> StoredAsync(WorkflowTestHost host, Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in host.RunStore.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        return events;
    }

    private sealed class CountingSink : IRunEventSink
    {
        private readonly List<RunEvent> _events = [];

        public int Terminal(Guid runId)
        {
            lock (_events)
            {
                return _events.Count(e => e.RunId == runId && e.Type is RunEventType.RunCompleted or RunEventType.RunFailed);
            }
        }

        public ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            lock (_events)
            {
                _events.Add(runEvent);
            }

            return ValueTask.CompletedTask;
        }
    }
}
