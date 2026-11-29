using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowInboxHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A workflow run that waits for a person and is closed because its request ran out of time tells the registered run event
/// sinks that it ended, so a domain record kept in step with the run is not locked for ever.
/// </summary>
/// <remarks>
/// The host reads a clock the test moves; the expiry service is the real one over the real stores, and the sink is the one a
/// consumer registers. Each case reads the same closing event from the store and from the sink: one event, one number.
/// </remarks>
public sealed class WorkflowRequestExpirySinkTests
{
    private static readonly TimeSpan PastTheLimit = Limit + TimeSpan.FromMinutes(1);

    [Fact]
    public async Task A_request_that_ran_out_of_time_tells_the_sink_that_its_run_failed()
    {
        var clock = new ManualClock(TimeProvider.System.GetUtcNow());
        var sink = new RecordingRunEventSink();
        await using var host = await StartAsync(clock: clock, configureServices: services => services.AddSingleton<IRunEventSink>(sink));

        var (runId, requestId) = await RunToAwaitAsync(host, Timed);

        // The runner told the sink the run started and then that it waits; nobody has told it that the run ended.
        sink.ClosingOf(runId).ShouldBeEmpty();
        sink.Of(runId)[^1].Type.ShouldBe(RunEventType.RunAwaitingInput);

        clock.Advance(PastTheLimit);
        await host.WaitForRunStatusAsync(runId, "Failed");

        var closing = sink.ClosingOf(runId).ShouldHaveSingleItem();

        closing.Type.ShouldBe(RunEventType.RunFailed);
        closing.Text.ShouldNotBeNull().ShouldContain(requestId);
        closing.TenantId.ShouldBe("default");

        // In order, with no gap and no repeat, after what the runner told it.
        sink.Of(runId).Select(static runEvent => runEvent.Sequence).ShouldBe(Enumerable.Range(0, sink.Of(runId).Count).Select(static n => (long)n));
        sink.Of(runId)[^1].ShouldBe(closing);

        // The store holds the same event, once: the run's own event count says so too.
        var stored = await host.Services.GetRequiredService<IRunStore>().ReadEventsAsync(runId, 0).ToListAsync();

        stored.Count(static runEvent => runEvent.Type == RunEventType.RunFailed).ShouldBe(1);
        stored[^1].Sequence.ShouldBe(closing.Sequence);
        (await RunAsync(host, runId)).GetProperty("eventCount").GetInt64().ShouldBe(stored.Count);
    }

    [Fact]
    public async Task A_request_that_was_answered_tells_the_sink_that_its_run_completed()
    {
        var clock = new ManualClock(TimeProvider.System.GetUtcNow());
        var sink = new RecordingRunEventSink();
        await using var host = await StartAsync(clock: clock, configureServices: services => services.AddSingleton<IRunEventSink>(sink));

        var (runId, requestId) = await RunToAwaitAsync(host, Timed);
        var responseRun = await AnswerAsync(host, runId, requestId);

        (await host.WaitForTerminalRunAsync(responseRun)).Status.ShouldBe(RunStatus.Completed);

        // The answered run stays AwaitingInput until its request's time comes; the answer's run told the sink its own end.
        sink.ClosingOf(runId).ShouldBeEmpty();
        sink.ClosingOf(responseRun).ShouldHaveSingleItem().Type.ShouldBe(RunEventType.RunCompleted);

        clock.Advance(PastTheLimit);
        await host.WaitForRunStatusAsync(runId, "Completed");

        sink.ClosingOf(runId).ShouldHaveSingleItem().Type.ShouldBe(RunEventType.RunCompleted);
        sink.ClosingOf(responseRun).ShouldHaveSingleItem("the answer's run is not told a second time");
    }

    [Fact]
    public async Task Each_tenants_run_tells_the_sink_with_its_own_tenant_and_its_own_numbering()
    {
        var clock = new ManualClock(TimeProvider.System.GetUtcNow());
        var sink = new RecordingRunEventSink();
        await using var host = await StartAsync(
            tenancy: true,
            clock: clock,
            configureServices: services => services.AddSingleton<IRunEventSink>(sink));

        var alpha = await RunToAwaitAsync(host, Timed, tenant: "alpha");
        var beta = await RunToAwaitAsync(host, Timed, tenant: "beta");

        clock.Advance(PastTheLimit);
        await host.WaitForRunStatusAsync(alpha.RunId, "Failed", tenant: "alpha");
        await host.WaitForRunStatusAsync(beta.RunId, "Failed", tenant: "beta");

        // The scan runs in no tenant's request: each close is written under the run's own tenant and numbered after the
        // run's own events, never after another tenant's.
        sink.ClosingOf(alpha.RunId).ShouldHaveSingleItem().TenantId.ShouldBe("alpha");
        sink.ClosingOf(beta.RunId).ShouldHaveSingleItem().TenantId.ShouldBe("beta");

        foreach (var runId in new[] { alpha.RunId, beta.RunId })
        {
            sink.Of(runId).Select(static runEvent => runEvent.Sequence).ShouldBe(Enumerable.Range(0, sink.Of(runId).Count).Select(static n => (long)n));
        }
    }
}
