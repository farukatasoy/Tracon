using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// A run that something other than its runner closes tells the registered <see cref="IRunEventSink"/> that it ended, once,
/// whichever path closed it.
/// </summary>
/// <remarks>
/// Each case drives the real component of one path over the real in-memory run store and a closer that holds a recording
/// sink, and asks the three questions the contract makes: the store holds ONE closing event for the run, the sink was given
/// that very event, and the row says how the run ended. The paths are the ones that closed a row with no event before: a
/// refused job, a job the worker failed without running, a run that stopped at an approval nobody can answer, an expired
/// approval, an orphan the store closed, and an interrupted workflow run.
/// </remarks>
public sealed class RunClosureSinkTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_queue_that_refuses_the_job_closes_the_placeholder_row_and_the_sink_hears_it()
    {
        var world = new World();
        var runId = await world.OpenQueuedAsync();
        var plan = new FaultPlan { Fail = static call => string.Equals(call.Method, nameof(IJobStore.EnqueueAsync), StringComparison.Ordinal) ? new InvalidOperationException("the queue is down") : null };
        var jobs = FaultProxy<IJobStore>.Create(new InMemoryJobStore(world.Clock), plan);

        await Should.ThrowAsync<InvalidOperationException>(
            () => QueuedRunPlaceholder.EnqueueAsync(jobs, world.Closure, World.AgentRunJob(runId), [], NullLogger.Instance, CancellationToken.None).AsTask());

        var run = (await world.Runs.GetRunAsync(runId)).ShouldNotBeNull();

        run.Status.ShouldBe(RunStatus.Failed);
        run.EventCount.ShouldBe(1);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 0);
    }

    [Fact]
    public async Task A_job_the_worker_fails_without_running_closes_its_queued_row_and_the_sink_hears_it()
    {
        var world = new World();
        var runId = await world.OpenQueuedAsync();

        await QueuedRunPlaceholder.CloseWhenJobFailsWithoutRunningAsync(
            world.Closure,
            World.AgentRunJob(runId),
            JobErrorCodes.AttemptsExhausted,
            "ref-1",
            NullLogger.Instance);

        (await world.Runs.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Failed);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 0);
    }

    [Fact]
    public async Task A_run_that_waits_for_an_approval_nobody_can_answer_is_closed_after_its_own_events_and_the_sink_hears_only_the_close()
    {
        var world = new World();
        var runId = await world.OpenPausedAsync();

        await SessionlessApprovalRun.CloseAsFailedAsync(world.Closure, runId, "default", NullLogger.Instance, CancellationToken.None);

        var run = (await world.Runs.GetRunAsync(runId)).ShouldNotBeNull();

        run.Status.ShouldBe(RunStatus.Failed);
        run.EventCount.ShouldBe(3);
        run.Usage.ShouldNotBeNull("the closing write replaces usage, so the closer writes back what the run spent").TotalTokens.ShouldBe(300);

        // The two events the run wrote itself are the runner's to tell; the close is the one the sink has not heard.
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 2);
    }

    [Fact]
    public async Task An_expired_approval_closes_its_run_and_the_sink_hears_it_with_what_the_run_recorded_kept()
    {
        var world = new World();
        var runId = await world.OpenPausedAsync();
        var approvals = new InMemoryPendingApprovalStore();

        await approvals.CreateAsync(new PendingApproval
        {
            Id = Guid.NewGuid(),
            TenantId = "default",
            RunId = runId,
            SessionId = "session",
            RequestId = "request",
            ToolName = "cancel_order",
            Status = ApprovalStatus.Pending,
            ExpiresAt = Now.AddMinutes(-1),
            CreatedAt = Now.AddMinutes(-20),
        });

        using var provider = new ServiceCollection()
            .AddOptions<TraconApprovalOptions>().Services
            .AddOptions<SingletonExecutionOptions>().Services
            .BuildServiceProvider();

        var service = new ApprovalExpirationService(
            approvals,
            world.Runs,
            new InMemorySingletonLeaseStore(world.Clock),
            provider.GetRequiredService<IOptionsMonitor<TraconApprovalOptions>>(),
            provider.GetRequiredService<IOptionsMonitor<SingletonExecutionOptions>>(),
            new SchemaReadyGate([]),
            world.Clock,
            closure: world.Closure);

        await service.TickAsync(CancellationToken.None);

        var run = (await world.Runs.GetRunAsync(runId)).ShouldNotBeNull();

        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull().Type.ShouldBe(TraconErrorTypes.ApprovalExpired);
        run.Usage.ShouldNotBeNull().TotalTokens.ShouldBe(300);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 2);
    }

    /// <summary>
    /// <c>tracon.runs</c> was written by the runner alone, so an expired, a crashed or a refused run was missing from the count of
    /// failed runs. Only the count: the time to such a close is the time the run waited, not the time it ran.
    /// </summary>
    [Fact]
    public async Task A_run_closed_from_outside_is_counted_once_and_its_duration_is_not()
    {
        using var meters = new TestMeterFactory();
        using var collector = new MetricCollector(meters.Meter);
        using var metrics = new TraconMetrics(meters, TenantTaggedMetricsOptions.Create());
        var world = new World(metrics: metrics);
        var queued = await world.OpenQueuedAsync();
        var paused = await world.OpenPausedAsync();
        var row = (await world.Runs.GetRunAsync(paused)).ShouldNotBeNull();

        // No row is handed over: the closer reads the agent's name itself.
        (await world.Closure.CloseAsync(new RunClosureRequest { RunId = queued, TenantId = "default", Status = RunStatus.Canceled })).ShouldBeTrue();
        (await world.Closure.CloseAsync(new RunClosureRequest { RunId = paused, TenantId = "default", Status = RunStatus.Failed, Row = row })).ShouldBeTrue();
        (await world.Closure.CloseAsync(new RunClosureRequest { RunId = paused, TenantId = "default", Status = RunStatus.Failed, Row = row }))
            .ShouldBeFalse("the row is closed already");
        await world.Closure.AnnounceClosedAsync(row with { Id = Guid.NewGuid(), Status = RunStatus.Failed });

        var counted = collector.Tags(TraconDiagnostics.RunCounterName);
        counted.Select(static tags => (string?)tags[TraconDiagnostics.Tags.Status]).ShouldBe(["Canceled", "Failed", "Failed"]);
        counted.ShouldAllBe(static tags => Equals(tags[TraconDiagnostics.Tags.AgentName], "support") && Equals(tags[TraconDiagnostics.Tags.TenantId], "default"));
        collector.Tags(TraconDiagnostics.RunDurationName).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_interrupted_workflow_run_gets_one_closing_event_and_the_sink_hears_it_once()
    {
        var world = new World();
        var runId = await world.OpenRunningWorkflowAsync();
        var record = (await world.Runs.GetRunAsync(runId))!;
        var recovery = new WorkflowRecovery(
            world.Runs,
            new InMemoryWorkflowCheckpointStore(),
            policy: null,
            clock: world.Clock,
            closure: world.Closure);

        await recovery.CloseChainAsync(
            new WorkflowRecoveryPlan { Step = WorkflowRecoveryStep.Exhausted, Chain = [record], Last = record, NotContinuedReason = "recovery is off" },
            CancellationToken.None);

        (await world.Runs.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Failed);

        // The path wrote this event by hand before; through the closer it is written once, not twice.
        (await world.EventsAsync(runId)).Count(static e => e.Type == RunEventType.RunFailed).ShouldBe(1);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 1);
    }

    [Fact]
    public async Task An_orphan_the_store_closed_is_told_to_the_sink_by_the_scan_with_the_number_the_store_gave_it()
    {
        var world = new World(timeProvider: new ManualClock(Now));
        var runId = await world.OpenRunningWorkflowAsync();

        world.Clock.Advance(TimeSpan.FromMinutes(10));

        var service = new RunReconciliationService(
            world.Closure,
            new InMemorySingletonLeaseStore(world.Clock),
            new InMemoryJobStore(world.Clock),
            new NoTools(),
            Monitor(new RunReconciliationOptions { Enabled = true, OrphanThreshold = TimeSpan.FromMinutes(5), ScanInterval = TimeSpan.FromSeconds(1) }),
            Monitor(new SingletonExecutionOptions()),
            Monitor(new TraconRunContinuationOptions()),
            new SchemaReadyGate([]),
            world.Clock);

        await service.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            await world.Clock.AdvanceUntilAsync(
                WaitUntil.TrueAsync(() => world.Sink.Events.Count > 0, "the scan to close the orphan and tell the sink"));
        }
        finally
        {
            await service.StopAsync(TestContext.Current.CancellationToken);
        }

        (await world.Runs.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Failed);

        // The store wrote the event inside the statement that closed the row; the sink was handed that same one, once.
        (await world.EventsAsync(runId)).Count(static e => e.Type == RunEventType.RunFailed).ShouldBe(1);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 1);
        world.Sink.Events.ShouldHaveSingleItem().Text.ShouldNotBeNull().ShouldContain("not responding");
    }

    [Fact]
    public async Task An_orphaned_judge_run_is_closed_and_told_to_no_sink_while_an_orphaned_eval_case_run_is_told()
    {
        var world = new World(timeProvider: new ManualClock(Now));

        // A judge that records no events, a judge that records its start, and a case run of an eval suite.
        var silentJudge = await world.OpenRunningAsync(JudgeRuns.AgentName("quality"), RunKind.Eval, withStart: false);
        var startedJudge = await world.OpenRunningAsync(JudgeRuns.AgentName("model"), RunKind.Eval, withStart: true);
        var caseRun = await world.OpenRunningAsync("support", RunKind.Eval, withStart: true);

        world.Clock.Advance(TimeSpan.FromMinutes(10));

        var quota = new QuotaRecorder();
        var service = Scan(world.Closure, world, quota);

        await service.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            await world.Clock.AdvanceUntilAsync(WaitUntil.TrueAsync(
                async () => (await world.Runs.GetRunAsync(silentJudge))?.Status == RunStatus.Failed
                    && (await world.Runs.GetRunAsync(startedJudge))?.Status == RunStatus.Failed
                    && world.Sink.Events.Count > 0
                    && quota.Agents.Count > 0,
                "the scan to close the three orphans"));
        }
        finally
        {
            await service.StopAsync(TestContext.Current.CancellationToken);
        }

        (await world.Runs.GetRunAsync(caseRun))!.Status.ShouldBe(RunStatus.Failed);
        world.Sink.Events.ShouldHaveSingleItem().RunId.ShouldBe(caseRun, "a sink never saw a judge run start, so it does not hear one end");
        quota.Agents.ShouldBe(["support"], "a judge's spend is the control plane's, not the tenant's; the case run's share is written");
    }

    [Fact]
    public async Task A_host_that_stops_while_the_scan_tells_a_sink_still_tells_it_and_every_run_claimed_after_it()
    {
        var world = new World(timeProvider: new ManualClock(Now));
        var first = await world.OpenRunningWorkflowAsync();
        var second = await world.OpenRunningWorkflowAsync();

        world.Clock.Advance(TimeSpan.FromMinutes(10));

        // The host begins to stop during the first read the announcement makes; a store that honors its token, as a SQL store
        // does, then sees the token the read was given.
        RunReconciliationService? service = null;
        Task? stopping = null;
        var plan = new FaultPlan
        {
            HonorCancellation = true,
            OnCall = call =>
            {
                if (string.Equals(call.Method, nameof(IRunStore.GetLastEventSequenceAsync), StringComparison.Ordinal) && stopping is null)
                {
                    stopping = service!.StopAsync(TestContext.Current.CancellationToken);
                }
            },
        };
        var closure = new RunClosure(
            FaultProxy<IRunStore>.Create(world.Runs, plan),
            [world.Sink],
            new TraconRunRecordingOptions(),
            world.Clock,
            NullLogger.Instance,
            metrics: null);
        var quota = new QuotaRecorder();
        service = Scan(closure, world, quota);

        await service.StartAsync(TestContext.Current.CancellationToken);
        await world.Clock.AdvanceUntilAsync(WaitUntil.TrueAsync(() => stopping is not null, "the host to begin to stop during the announcement"));
        await stopping!;

        world.Sink.Events.Select(static e => e.RunId).Order().ShouldBe(new[] { first, second }.Order());
        quota.Agents.Count.ShouldBe(2, "the quota share of each claimed run is written after the stop too");
    }

    [Fact]
    public async Task A_store_that_never_answers_the_announcement_is_left_when_the_budget_runs_out_and_the_next_run_is_told()
    {
        var world = new World(timeProvider: new ManualClock(Now));
        var first = await world.OpenRunningWorkflowAsync();
        var second = await world.OpenRunningWorkflowAsync();

        world.Clock.Advance(TimeSpan.FromMinutes(10));

        var hung = 0;
        var plan = new FaultPlan
        {
            Hang = call => string.Equals(call.Method, nameof(IRunStore.GetLastEventSequenceAsync), StringComparison.Ordinal)
                && Interlocked.Exchange(ref hung, 1) == 0,
        };
        var closure = new RunClosure(
            FaultProxy<IRunStore>.Create(world.Runs, plan),
            [world.Sink],
            new TraconRunRecordingOptions(),
            world.Clock,
            NullLogger.Instance,
            metrics: null);
        var log = new WarningLog();
        var service = Scan(closure, world, log: log);

        await service.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            // The scan fires within a second; the hung read is let go when the run's own budget runs out, 30 seconds on.
            await world.Clock.AdvanceUntilAsync(
                WaitUntil.TrueAsync(() => world.Sink.Events.Count == 1, "the run after the hung one to be told"),
                within: TimeSpan.FromMinutes(2));
        }
        finally
        {
            await service.StopAsync(TestContext.Current.CancellationToken);
        }

        var told = world.Sink.Events.ShouldHaveSingleItem().RunId;
        told.ShouldBeOneOf(first, second);
        var left = told == first ? second : first;
        log.Warnings.ShouldContain(warning => warning.Contains(left.ToString(), StringComparison.Ordinal), "the warning names the run whose announcement was left");
        (await world.Runs.GetRunAsync(first))!.Status.ShouldBe(RunStatus.Failed);
        (await world.Runs.GetRunAsync(second))!.Status.ShouldBe(RunStatus.Failed);
    }

    private static RunReconciliationService Scan(RunClosure closure, World world, QuotaRecorder? quota = null, WarningLog? log = null)
        => new(
            closure,
            new InMemorySingletonLeaseStore(world.Clock),
            new InMemoryJobStore(world.Clock),
            new NoTools(),
            Monitor(new RunReconciliationOptions { Enabled = true, OrphanThreshold = TimeSpan.FromMinutes(5), ScanInterval = TimeSpan.FromSeconds(1) }),
            Monitor(new SingletonExecutionOptions()),
            Monitor(new TraconRunContinuationOptions()),
            new SchemaReadyGate([]),
            world.Clock,
            logger: log,
            quotaShare: quota is null ? null : new InterruptedRunQuotaWriter(closure.Store, quota, currency: null, world.Clock, logger: null));

    /// <summary>Remembers the agent of each quota entry written.</summary>
    private sealed class QuotaRecorder : IQuotaRecorder
    {
        private readonly List<string> _agents = [];

        public bool IsEnabled => true;

        public IReadOnlyList<string> Agents
        {
            get
            {
                lock (_agents)
                {
                    return [.. _agents];
                }
            }
        }

        public ValueTask<IReadOnlyList<QuotaThresholdCrossing>> RecordAsync(QuotaConsumption consumption, bool hasOpenStream, CancellationToken cancellationToken = default)
        {
            lock (_agents)
            {
                _agents.Add(consumption.AgentName);
            }

            return new([]);
        }

        public ValueTask<QuotaDecision> CheckTreeStartAsync(
            TreeAccount account,
            TreeStartKind kind,
            Func<(long Tokens, decimal Cost)> unrecordedSpend,
            CancellationToken cancellationToken = default)
            => new(QuotaDecision.Allowed);
    }

    /// <summary>Keeps the warnings the scan writes.</summary>
    private sealed class WarningLog : ILogger<RunReconciliationService>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                {
                    return [.. _warnings];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
            {
                return;
            }

            lock (_warnings)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task A_close_the_store_refuses_leaves_no_event_and_tells_no_sink_and_a_second_try_starts_clean()
    {
        // The row is closed first and the event follows: a store that refuses the row must not leave a closing event in the
        // history of a run that is still open (it may yet run, or be closed by the next scan), nor tell a sink that it ended.
        var world = new World();
        var runId = await world.OpenQueuedAsync();
        var refusing = true;
        var plan = new FaultPlan
        {
            Fail = call => refusing && string.Equals(call.Method, nameof(IRunStore.CompleteRunAsync), StringComparison.Ordinal)
                ? new InvalidOperationException("the store is down")
                : null,
        };
        var closure = new RunClosure(
            FaultProxy<IRunStore>.Create(world.Runs, plan),
            [world.Sink],
            new TraconRunRecordingOptions(),
            world.Clock,
            NullLogger.Instance,
            metrics: null);
        var request = new RunClosureRequest { RunId = runId, TenantId = "default", Status = RunStatus.Canceled };

        await Should.ThrowAsync<InvalidOperationException>(() => closure.CloseAsync(request, CancellationToken.None).AsTask());

        (await world.Runs.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Queued);
        (await world.EventsAsync(runId)).ShouldBeEmpty();
        world.Sink.Events.ShouldBeEmpty();

        refusing = false;

        await closure.CloseAsync(request, CancellationToken.None);

        (await world.Runs.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Canceled);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 0);
    }

    [Fact]
    public async Task Two_closers_of_the_same_run_at_once_leave_one_closing_event_and_the_sink_hears_one_end()
    {
        var world = new World();
        var runId = await world.OpenQueuedAsync();

        // Both closers read the last event number before either of them writes, so each numbers its closing event the same.
        // A closer from outside writes the row first: the store closes it for one of them and tells the other the row was
        // closed already, and that one appends nothing and tells the sinks nothing, so the sinks hear one end.
        // The two meet just before their first write, after both reads: a meeting before the read let one closer read,
        // number and write while the other waited to be scheduled, and the second then read the first one's close.
        using var both = new Barrier(2);
        var writes = 0;
        var plan = new FaultPlan
        {
            OnCall = call =>
            {
                if (string.Equals(call.Method, nameof(IRunStore.CompleteRunAsync), StringComparison.Ordinal)
                    && Interlocked.Increment(ref writes) <= 2)
                {
                    both.SignalAndWait(TimeSpan.FromSeconds(30)).ShouldBeTrue("the two closers to meet before they write");
                }
            },
        };
        var closure = new RunClosure(
            FaultProxy<IRunStore>.Create(world.Runs, plan),
            [world.Sink],
            new TraconRunRecordingOptions(),
            world.Clock,
            NullLogger.Instance,
            metrics: null);
        var request = new RunClosureRequest { RunId = runId, TenantId = "default", Status = RunStatus.Canceled };

        var closed = await Task.WhenAll(
            Task.Run(() => closure.CloseAsync(request, CancellationToken.None).AsTask(), TestContext.Current.CancellationToken),
            Task.Run(() => closure.CloseAsync(request, CancellationToken.None).AsTask(), TestContext.Current.CancellationToken));

        closed.Count(static wrote => wrote).ShouldBe(1, "exactly one of the two closers closed the row");
        (await world.Runs.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Canceled);
        (await world.EventsAsync(runId)).ShouldHaveSingleItem().Type.ShouldBe(RunEventType.RunFailed);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 0);
    }

    [Fact]
    public async Task A_run_that_stopped_at_an_approval_is_closed_even_when_its_row_cannot_be_read()
    {
        // The row is read to write the usage back; a store that fails that read must not leave the run open.
        var world = new World();
        var runId = await world.OpenPausedAsync();
        var plan = new FaultPlan
        {
            Fail = static call => string.Equals(call.Method, nameof(IRunStore.GetRunAsync), StringComparison.Ordinal)
                ? new InvalidOperationException("the store is down")
                : null,
        };
        var closure = new RunClosure(
            FaultProxy<IRunStore>.Create(world.Runs, plan),
            [world.Sink],
            new TraconRunRecordingOptions(),
            world.Clock,
            NullLogger.Instance,
            metrics: null);

        await SessionlessApprovalRun.CloseAsFailedAsync(closure, runId, "default", NullLogger.Instance, CancellationToken.None);

        plan.CountOf(nameof(IRunStore.GetRunAsync)).ShouldBe(1, "the read was tried");
        (await world.Runs.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Failed);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 2);
    }

    [Fact]
    public async Task A_sink_that_throws_does_not_stop_the_close_or_the_sinks_after_it()
    {
        var failing = new ThrowingSink();
        var world = new World(extraSinks: failing);
        var runId = await world.OpenQueuedAsync();

        await world.Closure.CloseAsync(
            new RunClosureRequest { RunId = runId, TenantId = "default", Status = RunStatus.Canceled },
            CancellationToken.None);

        failing.Calls.ShouldBe(1);
        (await world.Runs.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Canceled);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 0, text: "The run was canceled.");
    }

    [Fact]
    public async Task A_sink_that_never_returns_is_dropped_when_its_time_is_up_and_the_run_is_closed_anyway()
    {
        var hanging = new HangingSink();
        var world = new World(extraSinks: hanging, sinkTimeout: TimeSpan.FromSeconds(10));
        var runId = await world.OpenQueuedAsync();

        var closing = world.Closure.CloseAsync(
            new RunClosureRequest { RunId = runId, TenantId = "default", Status = RunStatus.Canceled },
            CancellationToken.None).AsTask();

        await WaitUntil.TrueAsync(() => hanging.Calls == 1, "the closer to hand the event to the sink");
        closing.IsCompleted.ShouldBeFalse("the sink holds the closer until its time is up");

        world.Clock.Advance(TimeSpan.FromSeconds(10));
        await closing.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        (await world.Runs.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Canceled);
        await world.ShouldHaveToldTheSinkOnceAsync(runId, RunEventType.RunFailed, sequence: 0);
    }

    [Fact]
    public async Task The_closing_event_of_another_tenants_run_is_numbered_after_its_events_with_no_tenant_of_the_caller()
    {
        // The closer is called by a background service that has no ambient tenant of its own. The number is read by the run
        // id, so another tenant's run continues its own numbering and never collides with the events it holds.
        var world = new World(tenanted: true);
        var runId = Guid.NewGuid();

        using (AmbientTenantScope.Begin("acme"))
        {
            await world.Runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "support", StartedAt = Now, TenantId = "acme" });
            await world.Runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 0, Type = RunEventType.RunStarted, Timestamp = Now, TenantId = "acme" });
            await world.Runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 1, Type = RunEventType.RunAwaitingInput, Timestamp = Now, TenantId = "acme" });
        }

        AmbientTenantScope.Current.ShouldBeNull();

        await world.Closure.CloseAsync(
            new RunClosureRequest { RunId = runId, TenantId = "acme", Status = RunStatus.Failed, Error = new RunError { Type = "x", Message = "stopped" } },
            CancellationToken.None);

        using (AmbientTenantScope.Begin("acme"))
        {
            var run = (await world.Runs.GetRunAsync(runId)).ShouldNotBeNull();

            run.Status.ShouldBe(RunStatus.Failed);
            run.EventCount.ShouldBe(3);
            (await world.EventsAsync(runId)).Select(static e => e.Sequence).ShouldBe([0L, 1L, 2L]);
        }

        world.Sink.Events.ShouldHaveSingleItem().TenantId.ShouldBe("acme");
    }

    [Fact]
    public async Task A_step_that_waits_for_a_tool_approval_nobody_answered_is_closed_with_its_cancelled_workflow_and_the_sink_hears_it()
    {
        var world = new World();
        var workflowId = await world.OpenRunningWorkflowAsync();
        var unanswered = await world.OpenWaitingStepAsync(workflowId, toolRequestId: "call-1");
        var answered = await world.OpenWaitingStepAsync(workflowId, toolRequestId: "call-2");

        // The workflow's request ids end with the tool call's request id: one request nobody answered, one that was answered.
        IReadOnlyList<WorkflowRequestRecord> rows =
        [
            Row(workflowId, "plan:call-1", answeredAt: null),
            Row(workflowId, "plan:call-2", answeredAt: Now),
        ];

        await WorkflowWaitingSteps.CloseAsync(
            world.Runs,
            world.Closure,
            "default",
            workflowId,
            rows,
            RunStatus.Canceled,
            error: null,
            cancelRequestedAt: Now,
            CancellationToken.None);

        (await world.Runs.GetRunAsync(unanswered))!.Status.ShouldBe(RunStatus.Canceled);
        (await world.Runs.GetRunAsync(unanswered))!.CancelRequestedAt.ShouldNotBeNull("the cancel was asked for, and the closed step says so");
        (await world.Runs.GetRunAsync(answered))!.Status.ShouldBe(RunStatus.AwaitingApproval, "its answer continued on another run");
        (await world.Runs.GetRunAsync(answered))!.CancelRequestedAt.ShouldBeNull("a step that is left alone is not stamped");

        world.Sink.Events.ShouldHaveSingleItem().RunId.ShouldBe(unanswered);

        // What the step recorded before it paused is kept: the closing write replaces usage and cost, so the closer writes them back.
        (await world.Runs.GetRunAsync(unanswered))!.Usage.ShouldNotBeNull().TotalTokens.ShouldBe(30);
    }

    [Fact]
    public async Task A_status_a_run_does_not_end_with_is_refused()
    {
        var world = new World();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => world.Closure.CloseAsync(
                new RunClosureRequest { RunId = Guid.NewGuid(), TenantId = "default", Status = RunStatus.AwaitingInput },
                CancellationToken.None).AsTask());
    }

    private static WorkflowRequestRecord Row(Guid runId, string requestId, DateTimeOffset? answeredAt)
        => new()
        {
            RunId = runId,
            RequestId = requestId,
            SessionId = "session",
            WorkflowName = "flow",
            EventSequence = 1,
            RequestedAt = Now,
            AnsweredAt = answeredAt,
            TenantId = "default",
        };

    private static FixedMonitor<T> Monitor<T>(T value)
        where T : class
        => new(value);

    private sealed class FixedMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class NoTools : IToolRegistry
    {
        public IReadOnlyList<ToolDescriptor> List() => [];

        public bool TryGet(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Microsoft.Extensions.AI.AIFunctionDeclaration? tool)
        {
            tool = null;

            return false;
        }
    }

    private sealed class World
    {
        public World(
            bool tenanted = false,
            ManualClock? timeProvider = null,
            IRunEventSink? extraSinks = null,
            TimeSpan? sinkTimeout = null,
            TraconMetrics? metrics = null)
        {
            Clock = timeProvider ?? new ManualClock(Now);
            Runs = tenanted
                ? new InMemoryRunStore(tenantContext: new SingleTenantContext(Options.Create(new TraconOptions())))
                : new InMemoryRunStore(timeProvider: Clock);
            Sink = new RecordingSink();

            IRunEventSink[] sinks = extraSinks is null ? [Sink] : [extraSinks, Sink];

            Closure = new RunClosure(
                Runs,
                sinks,
                new TraconRunRecordingOptions { SinkTimeout = sinkTimeout ?? TimeSpan.FromSeconds(30) },
                Clock,
                NullLogger.Instance,
                metrics);
        }

        public ManualClock Clock { get; }

        public InMemoryRunStore Runs { get; }

        public RecordingSink Sink { get; }

        public RunClosure Closure { get; }

        public async Task<Guid> OpenQueuedAsync()
        {
            var runId = Guid.NewGuid();

            await Runs.StartRunAsync(new RunStartInfo
            {
                RunId = runId,
                AgentName = "support",
                Status = RunStatus.Queued,
                StartedAt = Now,
                TenantId = "default",
            });

            return runId;
        }

        /// <summary>A run that wrote its start and its pause, spent tokens and closed as waiting for an approval.</summary>
        public async Task<Guid> OpenPausedAsync()
        {
            var runId = Guid.NewGuid();

            await Runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "support", StartedAt = Now.AddMinutes(-30), TenantId = "default" });
            await Runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 0, Type = RunEventType.RunStarted, Timestamp = Now.AddMinutes(-30), TenantId = "default" });
            await Runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 1, Type = RunEventType.RunAwaitingInput, Timestamp = Now.AddMinutes(-29), TenantId = "default" });
            await Runs.CompleteRunAsync(new RunCompletion
            {
                RunId = runId,
                Status = RunStatus.AwaitingApproval,
                CompletedAt = Now.AddMinutes(-29),
                EventCount = 2,
                Usage = new RunUsage { InputTokens = 200, OutputTokens = 100, TotalTokens = 300 },
                TenantId = "default",
            });

            return runId;
        }

        /// <summary>A run of <paramref name="kind"/> that was never closed, with or without its start event.</summary>
        public async Task<Guid> OpenRunningAsync(string agentName, RunKind kind, bool withStart)
        {
            var runId = Guid.NewGuid();

            await Runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = agentName, Kind = kind, StartedAt = Now, TenantId = "default" });

            if (withStart)
            {
                await Runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 0, Type = RunEventType.RunStarted, Timestamp = Now, TenantId = "default" });
            }

            return runId;
        }

        /// <summary>A workflow run that wrote its start and was never closed: the process that ran it is gone.</summary>
        public async Task<Guid> OpenRunningWorkflowAsync()
        {
            var runId = Guid.NewGuid();

            await Runs.StartRunAsync(new RunStartInfo
            {
                RunId = runId,
                AgentName = "flow",
                Kind = RunKind.Workflow,
                WorkflowName = "flow",
                StartedAt = Now,
                TenantId = "default",
            });
            await Runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 0, Type = RunEventType.RunStarted, Timestamp = Now, TenantId = "default" });

            return runId;
        }

        /// <summary>A step of a workflow run that closed as waiting for the tool approval named by <paramref name="toolRequestId"/>.</summary>
        public async Task<Guid> OpenWaitingStepAsync(Guid workflowId, string toolRequestId)
        {
            var stepId = Guid.NewGuid();

            await Runs.StartRunAsync(new RunStartInfo
            {
                RunId = stepId,
                AgentName = "worker",
                ParentRunId = workflowId,
                StartedAt = Now,
                TenantId = "default",
            });
            await Runs.AppendEventAsync(new RunEvent
            {
                RunId = stepId,
                Sequence = 0,
                Type = RunEventType.RunAwaitingInput,
                Timestamp = Now,
                Payload = "[{\"requestId\":\"" + toolRequestId + "\"}]",
                TenantId = "default",
            });
            await Runs.CompleteRunAsync(new RunCompletion
            {
                RunId = stepId,
                Status = RunStatus.AwaitingApproval,
                CompletedAt = Now,
                EventCount = 1,
                Usage = new RunUsage { InputTokens = 10, OutputTokens = 20, TotalTokens = 30 },
                TenantId = "default",
            });

            return stepId;
        }

        public static JobRecord AgentRunJob(Guid runId)
            => new()
            {
                Id = runId,
                TenantId = "default",
                HandlerKey = JobHandlerKeys.AgentRun,
                TargetName = "support",
                Status = JobStatus.Pending,
                Payload = System.Text.Json.JsonSerializer.SerializeToElement(new { runId }),
                ScheduledFor = Now,
                CreatedAt = Now,
            };

        public async Task<List<RunEvent>> EventsAsync(Guid runId)
        {
            var events = new List<RunEvent>();

            await foreach (var runEvent in Runs.ReadEventsAsync(runId))
            {
                events.Add(runEvent);
            }

            return events;
        }

        /// <summary>The run holds ONE closing event, and the sink was handed that very event, once.</summary>
        public async Task ShouldHaveToldTheSinkOnceAsync(Guid runId, RunEventType type, long sequence, string? text = null)
        {
            var stored = (await EventsAsync(runId)).Where(e => e.Type is RunEventType.RunFailed or RunEventType.RunCompleted && e.Sequence >= sequence).ToList();

            stored.ShouldHaveSingleItem().Type.ShouldBe(type);

            var told = Sink.Events.ShouldHaveSingleItem();

            told.RunId.ShouldBe(runId);
            told.Type.ShouldBe(type);
            told.Sequence.ShouldBe(sequence);
            told.Sequence.ShouldBe(stored[0].Sequence);

            if (text is not null)
            {
                told.Text.ShouldBe(text);
            }
        }
    }

    private sealed class RecordingSink : IRunEventSink
    {
        private readonly List<RunEvent> _events = [];

        public IReadOnlyList<RunEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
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

    private sealed class ThrowingSink : IRunEventSink
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            throw new InvalidOperationException("sink unavailable");
        }
    }

    private sealed class HangingSink : IRunEventSink
    {
        private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            await _never.Task.ConfigureAwait(false);
        }
    }
}
