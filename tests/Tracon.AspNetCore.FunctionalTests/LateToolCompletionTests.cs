using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
// Same rationale as ApprovalEndpointTests.cs: the package's
// Tracon.Testing.TraconTestHost and this project's own TraconTestHost share a
// name, so a blanket `using Tracon.Testing;` would produce CS0104.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A tool call that outlives its timeout is cancelled, and when a body that
/// ignores that cancellation succeeds anyway its result and its reported spend
/// are written onto the call's own record.
/// </summary>
/// <remarks>
/// <para>
/// Driven through a REAL Microsoft Agent Framework tool-calling loop rather
/// than by constructing the wrappers directly, for the reason: an isolated
/// construction proves nothing about the pipeline. The call identity these
/// records hang off comes from <c>FunctionInvokingChatClient</c>, which only
/// exists on the real path.
/// </para>
/// <para>
/// 🚨 What this closes: the run's record said <c>timedOut: true, usage: null,
/// result: null</c> while the provider had produced and billed a real image.
/// The measurement the tool reported did reach the run's accumulator; nothing
/// ever took it back out, so the charge left no trace in any cost report.
/// </para>
/// </remarks>
public sealed class LateToolCompletionTests
{
    private static readonly Uri Run = new("/tracon/api/agents/late-agent/run", UriKind.Relative);

    private static async Task<Guid> StartAsync(TraconTestHost host, string sessionId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Run)
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "make the report", SessionId = sessionId }),
        };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request);

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }

    private static async Task<ToolInvocationRecord> ReadSingleInvocationAsync(TraconTestHost host, Guid runId)
    {
        var invocations = await host.Client.GetFromJsonAsync<List<ToolInvocationRecord>>(
            new Uri($"/tracon/api/runs/{runId}/tools", UriKind.Relative));

        return invocations.ShouldNotBeNull().ShouldHaveSingleItem();
    }

    /// <summary>
    /// Polls the call record until the late write lands. The background body
    /// settles on its own schedule; a fixed sleep would be a flake either way.
    /// </summary>
    private static Task<ToolInvocationRecord> WaitForLateSettlementAsync(TraconTestHost host, Guid runId)
        => WaitUntil.ValueAsync(
            () => ReadSingleInvocationAsync(host, runId),
            static record => record.LateCompletedAt is not null,
            $"the call record of run {runId} to record a late settlement");

    /// <summary>
    /// A body that finishes only when the test says so, and ignores the
    /// cancellation the timeout requests.
    /// </summary>
    /// <remarks>
    /// These bodies used to sleep 600 ms - 1 s against the 300 ms
    /// timeout, so each test relied on one timer firing before another. The
    /// test now releases the body after the run has completed, which is by
    /// construction after the timeout fired.
    /// </remarks>
    private static TaskCompletionSource NewRelease() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TraconToolRegistration SlowTool(Func<CancellationToken, Task<string>> body)
        => new(
            Microsoft.Extensions.AI.AIFunctionFactory.Create(body, "slow_report"))
        {
            Timeout = ToolTimeout,
        };

    /// <summary>The limit every tool of this class is registered with.</summary>
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>A pause the host's own loops make (the 20 ms job poll) stays on the system's timers; a tool timeout does not.</summary>
    private static readonly TimeSpan HostLoops = TimeSpan.FromMilliseconds(100);

    private static ManualClock NewClock() => new() { SystemTimersWithin = HostLoops };

    /// <summary>
    /// Starts a host that runs the tool's timeout on <paramref name="clock"/>, so the limit passes when the test moves the
    /// clock to it and not after 300 ms of waiting.
    /// </summary>
    private static Task<TraconTestHost> StartHostAsync(ManualClock clock, TraconToolRegistration registration, EntryRecordingQuotaStore? quota = null)
        => TraconTestHost.StartAsync(
            Builder(registration),
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);

                if (quota is not null)
                {
                    ConfigureQuotaHost(services, quota);
                }
            });

    /// <summary>
    /// Waits for the run to complete, moving the clock to the tool's timeout: the body never ends, so the run completes
    /// only because that limit was reached, and by no other timer.
    /// </summary>
    private static async Task CompleteAsync(TraconTestHost host, ManualClock clock, Guid runId)
    {
        var completed = host.WaitForRunStatusAsync(runId, "Completed");

        await clock.AdvanceUntilAsync(completed, within: ToolTimeout);

        clock.Steps.ShouldBe([ToolTimeout], "the run went on at the tool's own timeout");
        (await completed).ShouldBe("Completed");
    }

    private static Action<ITraconBuilder> Builder(TraconToolRegistration registration)
        => builder =>
        {
            builder
                .AddModelProvider(new FakeModelProvider("late-model")
                    .CallsTool("slow_report", new { reportId = "R-1" })
                    .EchoesLastToolResult())
                .AddAgent(new AgentDefinition
                {
                    Name = "late-agent",
                    Instructions = "Give a short answer.",
                    Model = new ModelBinding { Provider = "late-model", Model = "late-1" },
                    ToolNames = ["slow_report"],
                });

            builder.Services.AddSingleton(registration);
            builder.UseScheduling(static o => o.PollInterval = TimeSpan.FromMilliseconds(20));
        };

    [Fact]
    public async Task A_tool_that_succeeds_after_its_timeout_has_its_spend_recorded_against_the_original_call()
    {
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                // Deliberately ignores the cancellation the timeout requests —
                // the non-cooperative body that is the whole reason this path
                // exists. A real one is an HTTP call that does not take a token.
                await release.Task;

                TraconToolUsage.Report(new ToolCallUsage
                {
                    Unit = ToolUsageUnits.Images,
                    Quantity = 1m,
                    Cost = 0.04m,
                    Currency = "USD",
                });

                finished.TrySetResult(true);

                return "report R-1 produced";
            }));

        var runId = await StartAsync(host, "s-late-success");

        // The model is told the call failed and the run finishes on time.
        await CompleteAsync(host, clock, runId);

        var timedOut = await ReadSingleInvocationAsync(host, runId);
        timedOut.TimedOut.ShouldBeTrue();

        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var settled = await WaitForLateSettlementAsync(host, runId);

        // What the model was told is history and is NOT rewritten.
        settled.TimedOut.ShouldBeTrue();
        settled.Succeeded.ShouldBeFalse();
        settled.Error.ShouldNotBeNullOrEmpty();

        // What the timeout left empty is now filled in — this is the charge
        // that used to vanish.
        settled.Usage.ShouldNotBeNull();
        settled.Usage.Cost.ShouldBe(0.04m);
        settled.Usage.Quantity.ShouldBe(1m);
        string.Equals(settled.Usage.Unit, ToolUsageUnits.Images, StringComparison.Ordinal).ShouldBeTrue();
        settled.Result.ShouldNotBeNull();
        settled.Result.ShouldContain("report R-1 produced");

        // The body ran from the call to its late end on the host's clock, which stood still but for the tool's own limit.
        settled.Duration.ShouldBe(ToolTimeout);
    }

    [Fact]
    public async Task A_late_settlement_is_still_one_call_in_the_per_tool_totals()
    {
        // 🚨 The reason the outcome lands on the EXISTING row rather than a new
        // one: the tools screen counts rows. A second row would report one call
        // as two and halve the tool's error rate.
        var release = NewRelease();

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                await release.Task;

                return "report R-1 produced";
            }));

        var runId = await StartAsync(host, "s-late-count");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        await WaitForLateSettlementAsync(host, runId);

        var runs = host.Services.GetRequiredService<IRunStore>();
        var usage = (await runs.GetToolUsageAsync(new ToolUsageQuery()))
            .Single(tool => string.Equals(tool.ToolName, "slow_report", StringComparison.Ordinal));

        usage.TotalCalls.ShouldBe(1);
        usage.FailedCalls.ShouldBe(1);
    }

    [Fact]
    public async Task A_cooperative_tool_is_stopped_by_the_timeout_and_books_nothing()
    {
        // The other half of the repair, and the more valuable one: a body that
        // reads its token spends nothing after the timeout, so there is nothing
        // to account for. 🚨 Measured on the old code: it was never cancelled
        // and ran to completion.
        var outcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async cancellationToken =>
            {
                try
                {
                    // Never ends by itself: only the timeout's cancellation can stop it. A body that is
                    // never cancelled fails the wait on the outcome below instead of finishing.
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // delay: simulated
                    outcome.TrySetResult("ran to completion");

                    return "report R-1 produced";
                }
                catch (OperationCanceledException)
                {
                    outcome.TrySetResult("cancelled");

                    throw;
                }
            }));

        var runId = await StartAsync(host, "s-late-cooperative");

        await CompleteAsync(host, clock, runId);

        (await outcome.Task.WaitAsync(TimeSpan.FromSeconds(20))).ShouldBe("cancelled");

        var record = await ReadSingleInvocationAsync(host, runId);

        record.TimedOut.ShouldBeTrue();

        // A cancelled body produced nothing, so nothing is claimed for it.
        record.LateCompletedAt.ShouldBeNull();
        record.Usage.ShouldBeNull();
        record.Result.ShouldBeNull();
    }

    [Fact]
    public async Task A_tool_that_faults_after_its_timeout_books_nothing()
    {
        // A late FAILURE costs nothing and changes no accounting: the model was
        // told the call failed, and it did.
        var faulted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                await release.Task;
                faulted.TrySetResult(true);

                throw new InvalidOperationException("the provider rejected it");
            }));

        var runId = await StartAsync(host, "s-late-fault");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(20));

        // A fixed one-second "fair window" stood here, and under load
        // the observer might not have run inside it - a green test that proved
        // nothing. The observer's own line now proves it ran. The line comes
        // BEFORE the point where a wrong write would happen, though, so a short
        // window still follows it: the proof that the observer decided, plus
        // room for a write that should never come.
        await WaitUntil.TrueAsync(
            () => host.Logs.AllText.Contains("Tool 'slow_report' faulted after", StringComparison.Ordinal),
            "the late-settlement observer to see the fault");
        await Task.Delay(TimeSpan.FromMilliseconds(500)); // delay: negative

        var record = await ReadSingleInvocationAsync(host, runId);

        record.TimedOut.ShouldBeTrue();
        record.LateCompletedAt.ShouldBeNull();
        record.Usage.ShouldBeNull();
    }

    [Fact]
    public async Task A_tool_that_succeeds_after_its_run_closed_has_its_amount_added_to_the_quota()
    {
        // The amount reaches the call's record and never the run's snapshot,
        // and the counter is where a tenant's ceiling is checked - so it is where this money
        // has to land. Before, the charge was in no counter at all.
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore();

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                await release.Task;

                TraconToolUsage.Report(new ToolCallUsage
                {
                    Unit = ToolUsageUnits.Images,
                    Quantity = 1m,
                    Cost = 0.04m,
                    Currency = "USD",
                });

                finished.TrySetResult(true);

                return "report R-1 produced";
            }),
            quota);

        var runId = await StartAsync(host, "s-late-quota");

        await CompleteAsync(host, clock, runId);

        // The run closed with nothing reported: its entry adds the run and no money.
        var closed = quota.Entries.ShouldHaveSingleItem();

        closed.Runs.ShouldBe(1);
        closed.Cost.ShouldBeNull();

        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var counter = await WaitUntil.ValueAsync(
            () => DailyCounterAsync(host, "late-agent"),
            static record => record.Cost == 0.04m,
            "the late amount to reach the agent's counter",
            TimeSpan.FromSeconds(10));

        // Money and nothing else: the run was counted once, by its own entry.
        counter.Runs.ShouldBe(1);
        counter.Tokens.ShouldBe(0);

        var entries = quota.Entries;
        var late = entries[^1];

        late.Runs.ShouldBe(0);
        late.Tokens.ShouldBe(0);
        late.Cost.ShouldBe(0.04m);

        // The entry names the run whose tool spent it, which is what a threshold webhook shows.
        late.RunId.ShouldBe(runId);

        // The run's snapshot is the one frozen at its close.
        var run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();
        run.NonTokenCost.ShouldBeNull();
    }

    [Fact]
    public async Task A_tool_that_reported_in_time_and_returns_late_is_counted_once()
    {
        // The double-count guard. The amount is in the run's total (the tool reported before
        // the run closed) and in the call's record; the late write must find it already
        // counted. Reading the call's record instead of the accumulator would add it twice.
        var reported = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore();

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                TraconToolUsage.Report(new ToolCallUsage
                {
                    Unit = ToolUsageUnits.Images,
                    Quantity = 1m,
                    Cost = 0.04m,
                    Currency = "USD",
                });

                reported.TrySetResult(true);

                // Ignores the cancellation the timeout requests, as a body that never reads its token does.
                await release.Task;

                return "report R-1 produced";
            }),
            quota);

        var runId = await StartAsync(host, "s-late-once");

        await CompleteAsync(host, clock, runId);
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(20));

        release.SetResult();
        await WaitForLateSettlementAsync(host, runId);

        // The observer that decides whether a late write is due has run: it adds the quota entry on the thread that
        // settled the call, before it starts the write of the call's record, and the in-memory counter takes the entry
        // without a suspension. The record is the proof above, so a wrong write is one more entry by now.
        var only = quota.Entries.ShouldHaveSingleItem();

        only.Runs.ShouldBe(1);
        only.Cost.ShouldBe(0.04m);

        (await DailyCounterAsync(host, "late-agent")).Cost.ShouldBe(0.04m);
    }

    [Fact]
    public async Task A_tool_that_reports_a_larger_total_after_its_run_closed_adds_only_the_difference()
    {
        // The last report of a call replaces the earlier ones: 0.02 in time is in the run's
        // total, 0.05 as the final total after the run closed adds the 0.03 the total lacks.
        // Adding the whole 0.05 would put 0.07 in a counter for a call that cost 0.05.
        var reportedInTime = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore();

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                TraconToolUsage.Report(new ToolCallUsage { Unit = ToolUsageUnits.Images, Quantity = 1m, Cost = 0.02m, Currency = "USD" });
                reportedInTime.TrySetResult(true);

                await release.Task;

                TraconToolUsage.Report(new ToolCallUsage { Unit = ToolUsageUnits.Images, Quantity = 2m, Cost = 0.05m, Currency = "USD" });
                finished.TrySetResult(true);

                return "report R-1 produced";
            }),
            quota);

        var runId = await StartAsync(host, "s-late-difference");

        await CompleteAsync(host, clock, runId);
        await reportedInTime.Task.WaitAsync(TimeSpan.FromSeconds(20));

        quota.Entries.ShouldHaveSingleItem().Cost.ShouldBe(0.02m);

        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var counter = await WaitUntil.ValueAsync(
            () => DailyCounterAsync(host, "late-agent"),
            static record => record.Cost == 0.05m,
            "the difference to reach the agent's counter",
            TimeSpan.FromSeconds(10));

        counter.Runs.ShouldBe(1);

        var entries = quota.Entries;

        entries.Count.ShouldBe(2);
        entries[1].Runs.ShouldBe(0);
        entries[1].Cost.ShouldBe(0.03m);
    }

    [Fact]
    public async Task A_late_amount_in_another_currency_than_the_run_is_in_no_counter()
    {
        // The rule of what adds is the live report's: an amount in a currency the quota
        // does not count is listed on the call and never summed.
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore();

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                await release.Task;

                TraconToolUsage.Report(new ToolCallUsage
                {
                    Unit = ToolUsageUnits.Images,
                    Quantity = 1m,
                    Cost = 9m,
                    Currency = "EUR",
                });

                finished.TrySetResult(true);

                return "report R-1 produced";
            }),
            quota);

        var runId = await StartAsync(host, "s-late-eur");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await WaitForLateSettlementAsync(host, runId);

        // The late quota entry, if one were due, was added before the record above was written (see the test before).
        quota.Entries.ShouldHaveSingleItem().Cost.ShouldBeNull();
    }

    [Fact]
    public async Task A_quota_store_that_cannot_write_the_late_amount_leaves_the_call_record_written()
    {
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore { FailWhen = static entry => entry.Runs == 0 };

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                await release.Task;

                TraconToolUsage.Report(new ToolCallUsage
                {
                    Unit = ToolUsageUnits.Images,
                    Quantity = 1m,
                    Cost = 0.04m,
                    Currency = "USD",
                });

                finished.TrySetResult(true);

                return "report R-1 produced";
            }),
            quota);

        var runId = await StartAsync(host, "s-late-store-fault");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));

        // Observability does not break functionality: the call's record still gets its late result.
        var settled = await WaitForLateSettlementAsync(host, runId);

        settled.Usage.ShouldNotBeNull().Cost.ShouldBe(0.04m);

        await WaitUntil.TrueAsync(
            () => host.Logs.AllText.Contains("Could not write quota consumption", StringComparison.Ordinal),
            "the failed quota write to be logged");

        (await DailyCounterAsync(host, "late-agent")).Cost.ShouldBe(0m);
    }

    [Fact]
    public async Task A_tool_that_reports_and_then_faults_after_its_timeout_books_its_amount()
    {
        // A tool that spent and then failed has still spent: the provider billed the call before it
        // rejected the rest. The model was told the call failed and it did, so only the measurement lands.
        var faulted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore();

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                await release.Task;

                TraconToolUsage.Report(new ToolCallUsage { Unit = ToolUsageUnits.Images, Quantity = 1m, Cost = 0.04m, Currency = "USD" });
                faulted.TrySetResult(true);

                throw new InvalidOperationException("the provider rejected the second half");
            }),
            quota);

        var runId = await StartAsync(host, "s-late-fault-spent");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var settled = await WaitForLateSettlementAsync(host, runId);

        settled.TimedOut.ShouldBeTrue();
        settled.Result.ShouldBeNull();
        settled.Usage.ShouldNotBeNull().Cost.ShouldBe(0.04m);

        (await WaitForHttpCostAsync(host, 0.04m)).ShouldBe(0.04m);
        quota.Entries[^1].Cost.ShouldBe(0.04m);
        quota.Entries[^1].Runs.ShouldBe(0);
    }

    [Fact]
    public async Task A_tool_that_reports_and_then_honours_the_cancellation_books_its_amount()
    {
        // The cooperative body that stops on the timeout's cancellation, but only after it spent.
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore();

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async cancellationToken =>
            {
                await release.Task;

                TraconToolUsage.Report(new ToolCallUsage { Unit = ToolUsageUnits.Images, Quantity = 1m, Cost = 0.04m, Currency = "USD" });
                stopped.TrySetResult(cancellationToken.IsCancellationRequested);

                // The timeout asked to stop long ago; the body honours it now.
                cancellationToken.ThrowIfCancellationRequested();

                return "report R-1 produced";
            }),
            quota);

        var runId = await StartAsync(host, "s-late-cancel-spent");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        (await stopped.Task.WaitAsync(TimeSpan.FromSeconds(20))).ShouldBeTrue("the timeout's cancellation was requested before the body read it");

        var settled = await WaitForLateSettlementAsync(host, runId);

        settled.TimedOut.ShouldBeTrue();
        settled.Result.ShouldBeNull();
        settled.Usage.ShouldNotBeNull().Cost.ShouldBe(0.04m);

        (await WaitForHttpCostAsync(host, 0.04m)).ShouldBe(0.04m);
    }

    [Fact]
    public async Task A_quota_store_that_cannot_write_a_faulted_calls_amount_leaves_the_call_record_written()
    {
        var faulted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore { FailWhen = static entry => entry.Runs == 0 };

        var clock = NewClock();

        await using var host = await StartHostAsync(
            clock,
            SlowTool(async _ =>
            {
                await release.Task;

                TraconToolUsage.Report(new ToolCallUsage { Unit = ToolUsageUnits.Images, Quantity = 1m, Cost = 0.04m, Currency = "USD" });
                faulted.TrySetResult(true);

                throw new InvalidOperationException("the provider rejected the second half");
            }),
            quota);

        var runId = await StartAsync(host, "s-late-fault-store");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var settled = await WaitForLateSettlementAsync(host, runId);

        settled.Usage.ShouldNotBeNull().Cost.ShouldBe(0.04m);

        await WaitUntil.TrueAsync(
            () => host.Logs.AllText.Contains("Could not write quota consumption", StringComparison.Ordinal),
            "the failed quota write to be logged");

        (await DailyCounterAsync(host, "late-agent")).Cost.ShouldBe(0m);
    }

    [Fact]
    public async Task A_late_amount_that_crosses_a_threshold_no_one_hears_is_announced_by_the_next_run()
    {
        // No webhook subscriber and the run's stream is closed: a claim here would silence the
        // threshold for the rest of the day. It is left open, and the next run claims it.
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore();

        var clock = NewClock();

        await using var host = await StartThresholdHostAsync(clock, release, finished, quota, publisher: null);
        await SaveTenantCostRuleAsync(host, clock);

        var runId = await StartAsync(host, "s-late-threshold");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));

        // The late amount is in the counter: 0.04 of 0.05, past the 80% threshold.
        await WaitForHttpCostAsync(host, 0.04m);

        var notices = await QuotaNoticesOfNextRunAsync(host);

        notices.ShouldHaveSingleItem("the threshold the late amount crossed is announced once, by the next run");
    }

    [Fact]
    public async Task A_late_amount_that_crosses_a_threshold_a_subscriber_hears_is_claimed_and_published_once()
    {
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore();
        var publisher = new ThresholdRecordingPublisher();

        var clock = NewClock();

        await using var host = await StartThresholdHostAsync(clock, release, finished, quota, publisher);
        await SaveTenantCostRuleAsync(host, clock);

        var runId = await StartAsync(host, "s-late-threshold-webhook");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var published = await WaitUntil.ValueAsync(
            () => Task.FromResult(publisher.Thresholds),
            static thresholds => thresholds.Count > 0,
            "the late amount's threshold webhook");

        published.ShouldHaveSingleItem().RunId.ShouldBe(runId.ToString());

        // The webhook announced it; the next run's stream does not repeat it.
        (await QuotaNoticesOfNextRunAsync(host)).ShouldBeEmpty();
        publisher.Thresholds.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_late_amount_that_crosses_a_threshold_with_a_real_webhook_subscription_writes_one_delivery()
    {
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewRelease();
        var quota = new EntryRecordingQuotaStore();
        var clock = NewClock();

        // Real DI WebhookPublisher (publisher: null) + real subscription through the HTTP API.
        await using var host = await StartThresholdHostAsync(clock, release, finished, quota, publisher: null);
        await SaveTenantCostRuleAsync(host, clock);

        using var put = await host.Client.PutAsJsonAsync(
            "/tracon/api/webhooks/quota-watch",
            new
            {
                url = "https://hooks.example.test/quota",
                events = new[] { WebhookEvents.QuotaThreshold },
                enabled = true,
            });
        put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync());

        var runId = await StartAsync(host, "s-late-threshold-real-webhook");

        await CompleteAsync(host, clock, runId);
        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var webhookStore = host.Services.GetRequiredService<IWebhookStore>();
        var deliveries = await WaitUntil.ValueAsync(
            async () => (await webhookStore.QueryDeliveriesAsync(
                    new WebhookDeliveryQuery { TenantId = "default" }))
                .Where(static d => string.Equals(d.EventType, WebhookEvents.QuotaThreshold, StringComparison.Ordinal))
                .ToList(),
            static list => list.Count > 0,
            "the real webhook delivery row");

        deliveries.ShouldHaveSingleItem().EventType.ShouldBe(WebhookEvents.QuotaThreshold);
        (await QuotaNoticesOfNextRunAsync(host)).ShouldBeEmpty();
    }

    /// <summary>The cost limit the threshold cases cross: 0.04 of it is 80%.</summary>
    private const decimal CostLimit = 0.05m;

    private static Task<TraconTestHost> StartThresholdHostAsync(
        ManualClock clock,
        TaskCompletionSource release,
        TaskCompletionSource<bool> finished,
        EntryRecordingQuotaStore quota,
        IWebhookPublisher? publisher)
        => TraconTestHost.StartAsync(
            builder =>
            {
                Builder(SlowTool(async _ =>
                {
                    await release.Task;

                    TraconToolUsage.Report(new ToolCallUsage { Unit = ToolUsageUnits.Images, Quantity = 1m, Cost = 0.04m, Currency = "USD" });
                    finished.TrySetResult(true);

                    return "report R-1 produced";
                }))(builder);

                // The next run: another agent of the same tenant, so it writes to the same tenant-wide counter.
                builder
                    .AddModelProvider(new FakeModelProvider("plain-model").RespondsWith("ok"))
                    .AddAgent(new AgentDefinition
                    {
                        Name = "plain-agent",
                        Instructions = "Answer.",
                        Model = new ModelBinding { Provider = "plain-model", Model = "plain-1" },
                    });
            },
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                ConfigureQuotaHost(services, quota);
                services.Configure<TraconQuotaOptions>(static options => options.PublishThresholdToRunStream = true);

                if (publisher is not null)
                {
                    services.AddSingleton(publisher);
                }
            });

    private static async Task SaveTenantCostRuleAsync(TraconTestHost host, ManualClock clock)
        => await host.Services.GetRequiredService<IQuotaStore>().SaveAsync(new QuotaDefinition
        {
            Id = Guid.NewGuid(),
            TenantId = host.Services.GetRequiredService<IOptions<TraconOptions>>().Value.DefaultTenantId,
            AgentName = null,
            Period = QuotaPeriod.Daily,
            MaxCost = CostLimit,
            Enabled = true,
            CreatedAt = clock.GetUtcNow(),
            UpdatedAt = clock.GetUtcNow(),
        });

    /// <summary>Runs <c>plain-agent</c> on the streaming endpoint and returns the quota notices its stream carried.</summary>
    private static async Task<List<SseFrame>> QuotaNoticesOfNextRunAsync(TraconTestHost host)
    {
        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/plain-agent/run", UriKind.Relative),
            new AgentRunRequest { Message = "next" });

        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync());

        frames[^1].Event.ShouldBe("done");

        return [.. frames.Where(static frame => string.Equals(frame.Event, "custom", StringComparison.Ordinal)
            && frame.Data.Contains(RunEventCustomTypes.QuotaThreshold, StringComparison.Ordinal))];
    }

    /// <summary>
    /// Reads the agent's daily cost through <c>GET /api/quotas/usage</c>, the answer a consumer sees, until it reaches
    /// <paramref name="expected"/>.
    /// </summary>
    private static async Task<decimal> WaitForHttpCostAsync(TraconTestHost host, decimal expected)
        => await WaitUntil.ValueAsync(
            async () =>
            {
                using var response = await host.Client.GetAsync(new Uri("/tracon/api/quotas/usage?agentName=late-agent&period=Daily", UriKind.Relative));
                var body = await TraconTestHost.ReadJsonAsync(response);

                return body.GetProperty("usage").EnumerateArray()
                    .Select(static record => record.GetProperty("cost").GetDecimal())
                    .DefaultIfEmpty(0m)
                    .Sum();
            },
            cost => cost == expected,
            $"the agent's daily cost on GET /api/quotas/usage to reach {expected}",
            TimeSpan.FromSeconds(10));

    /// <summary>A webhook publisher that keeps the quota thresholds it is given; a subscriber always listens.</summary>
    private sealed class ThresholdRecordingPublisher : IWebhookPublisher
    {
        private readonly List<WebhookQuotaSummary> _thresholds = [];

        public IReadOnlyList<WebhookQuotaSummary> Thresholds
        {
            get
            {
                lock (_thresholds)
                {
                    return [.. _thresholds];
                }
            }
        }

        public ValueTask<int> PublishAsync(string tenantId, string eventType, WebhookEventPayload payload, CancellationToken cancellationToken = default)
        {
            if (string.Equals(eventType, WebhookEvents.QuotaThreshold, StringComparison.Ordinal) && payload.Quota is { } quota)
            {
                lock (_thresholds)
                {
                    _thresholds.Add(quota);
                }
            }

            return new ValueTask<int>(1);
        }
    }

    private static void ConfigureQuotaHost(IServiceCollection services, EntryRecordingQuotaStore quota)
    {
        services.Configure<TraconOptions>(static options => options.Pricing.Currency = "USD");
        services.AddSingleton<IQuotaStore>(quota);
    }

    private static async Task<QuotaUsageRecord> DailyCounterAsync(TraconTestHost host, string agentName)
        => (await host.Services.GetRequiredService<IQuotaStore>().GetUsageAsync(new QuotaUsageQuery
        {
            TenantId = host.Services.GetRequiredService<IOptions<TraconOptions>>().Value.DefaultTenantId,
            AgentName = agentName,
        })).Single(static record => record.Period == QuotaPeriod.Daily);
}
