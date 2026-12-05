using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Runs;

/// <summary>
/// Cancelling a run that waits for a tool approval that was decided: the run to stop is the one that carries the decision out,
/// not the run that asked.
/// </summary>
/// <remarks>
/// Each case builds the real service over the in-memory stores and puts the runs, the approvals and the jobs in the state the
/// case is about, so that states a live host reaches only by a race (a hand-off that stopped halfway, a decision whose run asks
/// for a second approval, a decision whose run no process can be reached for) are set up by hand.
/// </remarks>
public sealed class RunCancellationServiceDecisionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_decision_whose_run_was_written_without_its_job_closes_both_runs_and_each_ends_once()
    {
        var harness = new Harness();
        var asking = await harness.OpenAskingRunAsync();
        var approval = await harness.ApprovalAsync(asking, approved: true);
        var carrying = await harness.OpenCarryingRunAsync(approval, RunStatus.Queued, withJob: false);

        var result = await harness.Service.CancelAsync(asking, "the order was withdrawn");

        // The run that asked closes first, so a resume that takes the job later finds it cancelled and refuses it; the run that
        // carries the decision closes second, so that the same resume finds nothing left to close.
        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Id.ShouldBe(carrying);
        (await harness.StatusAsync(asking)).ShouldBe(RunStatus.Canceled);
        (await harness.StatusAsync(carrying)).ShouldBe(RunStatus.Canceled);
        (await harness.ClosingEventsAsync(asking)).ShouldBe(1);
        (await harness.ClosingEventsAsync(carrying)).ShouldBe(1);
        (await harness.AuditedRunsAsync()).ShouldBe([asking, carrying], ignoreOrder: true);

        (await harness.Service.CancelAsync(asking)).Outcome.ShouldBe(RunCancellationOutcome.AlreadyEnded);
    }

    [Fact]
    public async Task The_result_of_a_cancelled_decision_run_is_the_row_its_close_wrote()
    {
        var harness = new Harness();
        var asking = await harness.OpenAskingRunAsync();
        var approval = await harness.ApprovalAsync(asking, approved: true);
        var carrying = await harness.OpenCarryingRunAsync(approval, RunStatus.Queued, withJob: false);

        var result = await harness.Service.CancelAsync(asking);
        var stored = (await harness.Runs.GetRunAsync(carrying)).ShouldNotBeNull();

        result.Run.ShouldNotBeNull().EventCount.ShouldBe(stored.EventCount, "the close adds its event to the count");
        result.Run.CompletedAt.ShouldBe(stored.CompletedAt);
        result.Run.Status.ShouldBe(RunStatus.Canceled);
    }

    [Fact]
    public async Task The_result_of_a_cancelled_waiting_run_is_the_row_its_close_wrote_and_a_row_another_closer_closed_first_is_returned_as_it_is()
    {
        var harness = new Harness();
        var asking = await harness.OpenAskingRunAsync();
        _ = await harness.ApprovalAsync(asking, approved: null);

        var result = await harness.Service.CancelAsync(asking);
        var stored = (await harness.Runs.GetRunAsync(asking)).ShouldNotBeNull();

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Id.ShouldBe(asking);
        result.Run.EventCount.ShouldBe(stored.EventCount, "the close adds its event to the count");
        result.Run.CompletedAt.ShouldBe(stored.CompletedAt);

        // Another closer that closed the row just before this call's close: the store leaves the row as that closer wrote it,
        // and the answer is that the run had already ended, with the stored row.
        var otherClosed = 0;
        var raced = await RaceAsync();

        raced.Outcome.ShouldBe(RunCancellationOutcome.AlreadyEnded, "the other closer closed the run first");
        raced.Run.ShouldNotBeNull().Status.ShouldBe(RunStatus.Failed, "the stored row is the answer");
        otherClosed.ShouldBe(1);

        async Task<RunCancellationResult> RaceAsync()
        {
            var racing = new Harness(runFaults: runs => new FaultPlan
            {
                OnCall = call =>
                {
                    if (string.Equals(call.Method, nameof(IRunStore.CompleteRunAsync), StringComparison.Ordinal)
                        && call.Arguments[0] is RunCompletion { Status: RunStatus.Canceled } closing
                        && Interlocked.Exchange(ref otherClosed, 1) == 0)
                    {
                        runs.CompleteRunAsync(new RunCompletion
                        {
                            RunId = closing.RunId,
                            Status = RunStatus.Failed,
                            CompletedAt = closing.CompletedAt,
                            TenantId = closing.TenantId,
                        }).AsTask().GetAwaiter().GetResult();
                    }
                },
            });
            var waiting = await racing.OpenAskingRunAsync();
            _ = await racing.ApprovalAsync(waiting, approved: null);

            return await racing.Service.CancelAsync(waiting);
        }
    }

    [Fact]
    public async Task A_row_that_cannot_be_read_back_after_the_close_answers_with_the_expected_row_and_a_warning()
    {
        var harness = new Harness(runFaults: static runs => new FaultPlan
        {
            Fail = call => string.Equals(call.Method, nameof(IRunStore.GetRunAsync), StringComparison.Ordinal)
                && runs.GetRunAsync((Guid)call.Arguments[0]!).AsTask().GetAwaiter().GetResult() is { Status: RunStatus.Canceled }
                    ? new TimeoutException("the store went away after the close")
                    : null,
        });
        var asking = await harness.OpenAskingRunAsync();
        var approval = await harness.ApprovalAsync(asking, approved: true);
        var carrying = await harness.OpenCarryingRunAsync(approval, RunStatus.Queued, withJob: false);

        var result = await harness.Service.CancelAsync(asking);

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Id.ShouldBe(carrying);
        result.Run.Status.ShouldBe(RunStatus.Canceled);
        harness.Loggers.Warnings.ShouldContain(static warning => warning.Contains("could not be read back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_rejected_decision_is_cancelled_like_an_approved_one_and_the_run_that_asked_is_not_rewritten()
    {
        var harness = new Harness();
        var asking = await harness.OpenAskingRunAsync();
        var approval = await harness.ApprovalAsync(asking, approved: false);
        var carrying = await harness.OpenCarryingRunAsync(approval, RunStatus.Queued, withJob: true);

        var result = await harness.Service.CancelAsync(asking);

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Id.ShouldBe(carrying);
        (await harness.StatusAsync(carrying)).ShouldBe(RunStatus.Canceled);
        (await harness.Jobs.GetAsync("default", carrying)).ShouldNotBeNull().Status.ShouldBe(JobStatus.Cancelled);
        (await harness.StatusAsync(asking)).ShouldBe(RunStatus.AwaitingApproval);
    }

    [Fact]
    public async Task A_decision_whose_run_asks_for_a_second_approval_is_followed_to_the_run_that_ends_the_chain()
    {
        var harness = new Harness();
        var asking = await harness.OpenAskingRunAsync();
        var first = await harness.ApprovalAsync(asking, approved: true);
        var middle = await harness.OpenCarryingRunAsync(first, RunStatus.AwaitingApproval, withJob: false);
        var second = await harness.ApprovalAsync(middle, approved: true);
        var last = await harness.OpenCarryingRunAsync(second, RunStatus.Queued, withJob: true);

        var result = await harness.Service.CancelAsync(asking);

        // The run at the end of the chain is the one that was going; the two that wait for good are left as they are.
        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Id.ShouldBe(last);
        (await harness.StatusAsync(last)).ShouldBe(RunStatus.Canceled);
        (await harness.StatusAsync(middle)).ShouldBe(RunStatus.AwaitingApproval);
        (await harness.StatusAsync(asking)).ShouldBe(RunStatus.AwaitingApproval);
    }

    [Fact]
    public async Task A_decision_whose_run_waits_for_an_approval_nobody_decided_closes_that_approval_and_that_run()
    {
        var harness = new Harness();
        var asking = await harness.OpenAskingRunAsync();
        var first = await harness.ApprovalAsync(asking, approved: true);
        var middle = await harness.OpenCarryingRunAsync(first, RunStatus.AwaitingApproval, withJob: false);
        var second = await harness.ApprovalAsync(middle, approved: null);

        var result = await harness.Service.CancelAsync(asking);

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().Id.ShouldBe(middle);
        (await harness.StatusAsync(middle)).ShouldBe(RunStatus.Canceled);
        (await harness.Approvals.GetAsync(second.Id)).ShouldNotBeNull().Status.ShouldBe(ApprovalStatus.Expired);
        (await harness.StatusAsync(asking)).ShouldBe(RunStatus.AwaitingApproval);
    }

    [Fact]
    public async Task Several_decided_approvals_cancel_every_run_that_is_still_going_and_the_result_names_the_one_that_could_not_be_reached()
    {
        var harness = new Harness();
        var asking = await harness.OpenAskingRunAsync();
        var unreachable = await harness.OpenCarryingRunAsync(await harness.ApprovalAsync(asking, approved: true), RunStatus.Running, withJob: false);
        var queued = await harness.OpenCarryingRunAsync(await harness.ApprovalAsync(asking, approved: true), RunStatus.Queued, withJob: true);
        var finished = await harness.OpenCarryingRunAsync(await harness.ApprovalAsync(asking, approved: false), RunStatus.Completed, withJob: false);

        var result = await harness.Service.CancelAsync(asking);

        // A run that runs where nothing here can reach it is what the caller must know; the queued one was cancelled anyway.
        result.Outcome.ShouldBe(RunCancellationOutcome.NotReachable);
        result.Run.ShouldNotBeNull().Id.ShouldBe(unreachable);
        (await harness.StatusAsync(queued)).ShouldBe(RunStatus.Canceled);
        (await harness.StatusAsync(unreachable)).ShouldBe(RunStatus.Running);
        (await harness.StatusAsync(finished)).ShouldBe(RunStatus.Completed);
        (await harness.StatusAsync(asking)).ShouldBe(RunStatus.AwaitingApproval);
    }

    [Fact]
    public async Task A_run_its_worker_left_to_its_job_is_cancelled_its_job_is_cancelled_and_the_next_attempt_cannot_open_it()
    {
        // The worker that ran the run stopped: the row reads Canceled with the interrupted mark, and the job waits for its
        // next attempt, which would open the row again under the same id. A cancel now is a cancel of the work, not an
        // answer that the run ended: the job is cancelled, and the row is stamped, which closes it for good.
        var harness = new Harness();
        var runId = await harness.OpenQueuedRunWithJobAsync();

        await harness.Runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "support", StartedAt = Now, TenantId = "default" });
        (await harness.Runs.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Canceled,
            CompletedAt = Now,
            Error = new RunError { Type = TraconErrorTypes.Interrupted, Message = "The host stopped while this run was executing." },
            TenantId = "default",
        })).ShouldBeTrue();

        var result = await harness.Service.CancelAsync(runId, "the order was withdrawn");

        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        result.Run.ShouldNotBeNull().CancelRequestedAt.ShouldNotBeNull();
        (await harness.Jobs.GetAsync("default", runId)).ShouldNotBeNull().Status.ShouldBe(JobStatus.Cancelled);
        (await harness.AuditedRunsAsync()).ShouldBe([runId]);

        // The next attempt, had a worker leased the job a moment before, finds the row closed for good.
        (await harness.Runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "support", StartedAt = Now, TenantId = "default" }))
            .Status.ShouldBe(RunStatus.Canceled);
        (await harness.ClosingEventsAsync(runId)).ShouldBe(0, "the cancel writes no end: the run had stopped already");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_its_worker_stopped_with_no_attempt_left_has_ended_and_a_cancel_writes_nothing(bool withJob)
    {
        // The stop marked the row as its job's to continue, but nothing will: the job ran out of attempts, or the run never
        // had a job of its own (a run started under another run's job). A cancel answers that the run ended, and neither
        // stamps the row nor records an entry.
        var harness = new Harness();
        var runId = withJob ? await harness.OpenQueuedRunWithJobAsync() : Guid.NewGuid();

        await harness.Runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "support", StartedAt = Now, TenantId = "default" });
        (await harness.Runs.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Canceled,
            CompletedAt = Now,
            Error = new RunError { Type = TraconErrorTypes.Interrupted, Message = "The host stopped while this run was executing." },
            TenantId = "default",
        })).ShouldBeTrue();

        if (withJob)
        {
            (await harness.Jobs.CancelAsync("default", runId)).ShouldBeTrue("the job is over before the cancel");
        }

        var result = await harness.Service.CancelAsync(runId, "too late");

        result.Outcome.ShouldBe(RunCancellationOutcome.AlreadyEnded);
        result.Run.ShouldNotBeNull().CancelRequestedAt.ShouldBeNull();
        (await harness.Runs.GetRunAsync(runId)).ShouldNotBeNull().CancelRequestedAt.ShouldBeNull();
        (await harness.AuditedRunsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_audit_entry_that_does_not_finish_in_its_budget_is_a_warning_and_the_call_still_returns_its_result()
    {
        var harness = new Harness(new HangingAuditLog());
        var runId = await harness.OpenQueuedRunWithJobAsync();

        var call = harness.Service.CancelAsync(runId, "the record was deleted").AsTask();

        await harness.Clock.AdvanceUntilAsync(call);

        var result = await call;

        // The run is cancelled and a caller that read an exception here would retry into "already ended" with no entry written.
        result.Outcome.ShouldBe(RunCancellationOutcome.Canceled);
        (await harness.StatusAsync(runId)).ShouldBe(RunStatus.Canceled);
        harness.Loggers.Warnings.ShouldContain(static warning => warning.Contains("audit entry was not written", StringComparison.Ordinal));
    }

    private sealed class Harness
    {
        public Harness(IAuditLog? audit = null, Func<InMemoryRunStore, FaultPlan>? runFaults = null)
        {
            Clock = new ManualClock(Now);
            Runs = new InMemoryRunStore(timeProvider: Clock);
            Jobs = new InMemoryJobStore(Clock);
            Approvals = new InMemoryPendingApprovalStore();
            Audit = audit ?? new InMemoryAuditLog();
            Loggers = new CapturingLoggers();

            IRunStore served = runFaults is null ? Runs : FaultProxy<IRunStore>.Create(Runs, runFaults(Runs));

            Service = new RunCancellationService(
                new RunCancellationStores(served, Jobs, Approvals, new InMemoryWorkflowResponseStore(), Requests: null),
                new RunCancellationRegistry(),
                new StaticOptionsMonitor<RunReconciliationOptions>(new RunReconciliationOptions()),
                FixedTenantContext.Default,
                new RunClosure(served, [], new TraconRunRecordingOptions(), Clock, NullLogger.Instance, metrics: null),
                new RunCancellationAudit(Audit, new FixedActor(), new TraconMetrics()),
                Loggers,
                Clock);
        }

        public ManualClock Clock { get; }

        public InMemoryRunStore Runs { get; }

        public InMemoryJobStore Jobs { get; }

        public InMemoryPendingApprovalStore Approvals { get; }

        public IAuditLog Audit { get; }

        public CapturingLoggers Loggers { get; }

        public RunCancellationService Service { get; }

        /// <summary>A run that wrote its start and its pause and closed as waiting for a tool approval.</summary>
        public async Task<Guid> OpenAskingRunAsync()
        {
            var runId = Guid.NewGuid();

            await Runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "support", StartedAt = Now, TenantId = "default", SessionId = "session" });
            await Runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 0, Type = RunEventType.RunStarted, Timestamp = Now, TenantId = "default" });
            await Runs.AppendEventAsync(new RunEvent { RunId = runId, Sequence = 1, Type = RunEventType.RunAwaitingInput, Timestamp = Now, TenantId = "default" });
            await Runs.CompleteRunAsync(new RunCompletion
            {
                RunId = runId,
                Status = RunStatus.AwaitingApproval,
                CompletedAt = Now,
                EventCount = 2,
                TenantId = "default",
            });

            return runId;
        }

        /// <summary>An approval of a run; decided as approved or rejected, or left pending when <paramref name="approved"/> is null.</summary>
        public async Task<PendingApproval> ApprovalAsync(Guid runId, bool? approved)
        {
            var approval = new PendingApproval
            {
                Id = Guid.NewGuid(),
                TenantId = "default",
                RunId = runId,
                SessionId = "session",
                RequestId = $"request-{Guid.NewGuid():N}",
                ToolName = "cancel_order",
                Status = ApprovalStatus.Pending,
                ExpiresAt = Now.AddHours(1),
                CreatedAt = Now,
            };

            await Approvals.CreateAsync(approval);

            if (approved is { } decision)
            {
                (await Approvals.DecideAsync(approval.Id, decision, "operator@example", Now)).ShouldBeTrue();
            }

            return approval;
        }

        /// <summary>The run a decision queued, in the state the case needs, with the job the hand-off writes after it or without it.</summary>
        public async Task<Guid> OpenCarryingRunAsync(PendingApproval approval, RunStatus status, bool withJob)
        {
            var runId = ApprovalResumeRun.IdFor(approval);

            await Runs.StartRunAsync(new RunStartInfo
            {
                RunId = runId,
                AgentName = "support",
                Status = status == RunStatus.Queued ? RunStatus.Queued : RunStatus.Running,
                StartedAt = Now,
                TenantId = "default",
                SessionId = "session",
            });

            if (status is RunStatus.Completed or RunStatus.AwaitingApproval)
            {
                await Runs.CompleteRunAsync(new RunCompletion { RunId = runId, Status = status, CompletedAt = Now, EventCount = 0, TenantId = "default" });
            }

            if (withJob)
            {
                await EnqueueAsync(runId);
            }

            return runId;
        }

        public async Task<Guid> OpenQueuedRunWithJobAsync()
        {
            var runId = Guid.NewGuid();

            await Runs.StartRunAsync(new RunStartInfo { RunId = runId, AgentName = "support", Status = RunStatus.Queued, StartedAt = Now, TenantId = "default" });
            await EnqueueAsync(runId);

            return runId;
        }

        public async Task<RunStatus> StatusAsync(Guid runId)
            => (await Runs.GetRunAsync(runId)).ShouldNotBeNull().Status;

        public async Task<int> ClosingEventsAsync(Guid runId)
            => (await Runs.ReadEventsAsync(runId, 0).ToListAsync()).Count(static runEvent => runEvent.Type is RunEventType.RunFailed or RunEventType.RunCompleted);

        public async Task<IReadOnlyList<Guid>> AuditedRunsAsync()
            => [.. (await Audit.QueryAsync(new AuditQuery { Action = RunCancellationService.AuditAction }))
                .Select(static entry => Guid.Parse(entry.Entity!.Replace("run:", string.Empty, StringComparison.Ordinal)))];

        private async Task EnqueueAsync(Guid runId)
            => await Jobs.EnqueueAsync(
                new JobRecord
                {
                    Id = runId,
                    TenantId = "default",
                    HandlerKey = JobHandlerKeys.ApprovalResume,
                    TargetName = "support",
                    Status = JobStatus.Pending,
                    Payload = JsonSerializer.SerializeToElement(new { runId }),
                    MaxAttempts = 1,
                    ScheduledFor = Now,
                    CreatedAt = Now,
                },
                [],
                CancellationToken.None);
    }

    private sealed class FixedActor : IAuditActorResolver
    {
        public string? Resolve() => "operator@example";
    }

    /// <summary>An audit log that never answers: the write ends only when its token is cancelled.</summary>
    private sealed class HangingAuditLog : IAuditLog
    {
        public ValueTask WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
            => new(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)); // delay: simulated

        public ValueTask<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<AuditEntry>>([]);

        public ValueTask<AuditChainVerification> VerifyChainAsync(AuditChainQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class CapturingLoggers : ILoggerFactory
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

        public void AddProvider(ILoggerProvider provider)
        {
            // The captured warnings are the only provider.
        }

        public ILogger CreateLogger(string categoryName) => new Capture(_warnings);

        public void Dispose()
        {
            // Nothing is held.
        }

        private sealed class Capture(List<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
                => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Warning)
                {
                    return;
                }

                lock (warnings)
                {
                    warnings.Add(formatter(state, exception));
                }
            }
        }
    }
}
