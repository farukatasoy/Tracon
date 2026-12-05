using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Evaluation;

/// <summary>
/// The write that closes a finished eval run is not part of the work it records.
/// </summary>
/// <remarks>
/// <c>CompleteRunAsync(Completed)</c> sat inside the try that guards the
/// cases. A store error while recording a finished eval was caught as the
/// eval's own failure: the run was written <c>Failed</c> and the exception was
/// thrown on, so the worker ran the job again or dropped it. the rule: only
/// the work sits in the work's try; the write of its outcome is separate and is
/// tried again.
/// </remarks>
public sealed class EvalJobHandlerFinalWriteTests
{
    private const string TenantId = "tenant";
    private const string AgentName = "graded-agent";

    [Fact]
    public async Task A_store_error_on_the_final_write_does_not_fail_a_finished_eval()
    {
        var store = new FlakyCompletionEvalStore(new InMemoryEvalStore()) { CompletedWriteFailuresLeft = 1 };
        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));
        var publisher = new RecordingPublisher();
        var handler = CreateHandler(store, chat, publisher, TimeSpan.FromMinutes(5));
        var (context, run, _) = await ArrangeAsync(store);

        var thrown = await Record.ExceptionAsync(() => handler.ExecuteAsync(context).AsTask());

        store.WrittenStatuses.ShouldNotContain(EvalRunStatus.Failed);
        thrown.ShouldBeNull();
        chat.CallCount.ShouldBe(2);

        var closed = await store.GetRunAsync(TenantId, run.Id);
        closed.ShouldNotBeNull();
        closed.Status.ShouldBe(EvalRunStatus.Completed);
        closed.Passed.ShouldBe(2);
        publisher.Statuses.ShouldBe([nameof(EvalRunStatus.Completed)]);
    }

    [Fact]
    public async Task A_final_write_that_keeps_failing_is_left_to_the_next_attempt_without_running_the_cases_again()
    {
        var store = new FlakyCompletionEvalStore(new InMemoryEvalStore()) { CompletedWriteFailuresLeft = int.MaxValue };
        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));

        // A third of the lease bounds the tries: 200 ms here.
        var handler = CreateHandler(store, chat, publisher: null, TimeSpan.FromMilliseconds(600));
        var (context, run, reported) = await ArrangeAsync(store);

        await Should.ThrowAsync<InvalidOperationException>(() => handler.ExecuteAsync(context).AsTask());

        store.WrittenStatuses.ShouldNotContain(EvalRunStatus.Failed);
        (await store.GetRunAsync(TenantId, run.Id))!.Status.ShouldBe(EvalRunStatus.Running);

        // The worker leases the job again; its items carry what the first attempt reported.
        store.CompletedWriteFailuresLeft = 0;

        var retry = new JobContext
        {
            MaxAttempts = context.MaxAttempts,
            Job = context.Job with { Attempt = context.Job.Attempt + 1 },
            Items = [.. context.Items.Select(item => item with { Status = reported.Single(result => result.Seq == item.Seq).Status })],
            ReportItemAsync = (_, _) => default,
            IsCancelledAsync = _ => new ValueTask<bool>(false),
        };

        await handler.ExecuteAsync(retry);

        chat.CallCount.ShouldBe(2);

        var closed = await store.GetRunAsync(TenantId, run.Id);
        closed.ShouldNotBeNull();
        closed.Status.ShouldBe(EvalRunStatus.Completed);
        closed.Passed.ShouldBe(2);
    }

    /// <summary>
    /// The write that records a failed attempt must not replace the
    /// attempt's own failure. Thrown on, the store's error was what the worker
    /// judged, so a judge cut off at its output limit was run again.
    /// </summary>
    [Fact]
    public async Task A_store_error_while_recording_a_failed_attempt_does_not_hide_the_failure()
    {
        var store = new FlakyCompletionEvalStore(new InMemoryEvalStore()) { FailedWriteFailuresLeft = 1 };
        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));
        var handler = CreateHandler(store, chat, publisher: null, TimeSpan.FromMinutes(5), new TruncatedJudgeFactory());
        var (context, run, _) = await ArrangeAsync(store);

        var thrown = await Should.ThrowAsync<TraconOutputTruncatedException>(() => handler.ExecuteAsync(context).AsTask());

        FinalFailure.IsFinal(thrown).ShouldBeTrue();
        (await store.GetRunAsync(TenantId, run.Id))!.Status.ShouldBe(EvalRunStatus.Failed);
    }

    /// <summary>
    /// The attempt that fails is closed at the moment the registered clock gives: a handler whose clock reads year 2000 writes
    /// year 2000, and a stamp taken from the system clock would read this year. The other stamps of the handler are held by the
    /// functional tests; only the failed attempt has no way to be reached over HTTP.
    /// </summary>
    [Fact]
    public async Task A_failed_attempt_is_closed_at_the_moment_of_the_registered_clock()
    {
        var clock = new ManualClock(new DateTimeOffset(2000, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryEvalStore();
        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));
        var handler = CreateHandler(store, chat, publisher: null, TimeSpan.FromMinutes(5), new TruncatedJudgeFactory(), clock);
        var (context, run, _) = await ArrangeAsync(store);

        await Should.ThrowAsync<TraconOutputTruncatedException>(() => handler.ExecuteAsync(context).AsTask());

        var closed = (await store.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull();

        closed.Status.ShouldBe(EvalRunStatus.Failed);
        closed.CompletedAt.ShouldNotBeNull().Year.ShouldBe(2000);
    }

    /// <summary>
    /// The eval's closing event goes out on the attempt the worker fails the job on, by the limit the worker applied: the one in
    /// the context. The setting can have moved since the job was leased (a reload), and a handler that read it would publish a
    /// terminal failure for an attempt the worker retries, or none for the attempt it fails the job on.
    /// </summary>
    [Fact]
    public async Task The_closing_event_goes_out_on_the_attempt_the_workers_limit_ends_the_job_on_whatever_the_setting_says_now()
    {
        var store = new InMemoryEvalStore();
        var publisher = new RecordingPublisher();
        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));
        var handler = CreateHandler(store, chat, publisher, TimeSpan.FromMinutes(5), new UnavailableJudgeFactory(), settingMaxAttempts: 5);
        var (context, _, _) = await ArrangeAsync(store, attempt: 3, maxAttempts: 3);

        await Should.ThrowAsync<InvalidOperationException>(() => handler.ExecuteAsync(context).AsTask());

        publisher.Statuses.Count.ShouldBe(1, "attempt 3 of 3 is the one the worker fails the job on");
    }

    [Fact]
    public async Task No_closing_event_goes_out_before_the_attempt_the_workers_limit_ends_the_job_on_whatever_the_setting_says_now()
    {
        var store = new InMemoryEvalStore();
        var publisher = new RecordingPublisher();
        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));
        var handler = CreateHandler(store, chat, publisher, TimeSpan.FromMinutes(5), new UnavailableJudgeFactory(), settingMaxAttempts: 3);
        var (context, _, _) = await ArrangeAsync(store, attempt: 3, maxAttempts: 5);

        await Should.ThrowAsync<InvalidOperationException>(() => handler.ExecuteAsync(context).AsTask());

        publisher.Statuses.ShouldBeEmpty("attempt 3 of 5 is retried, and a retry that completes overwrites the row");
    }

    /// <summary>
    /// 🚨 An attempt the worker retries is not the eval's outcome. It used to write Failed, and a client that read Failed as
    /// the end stopped polling while the retry went on to complete the same eval run.
    /// </summary>
    [Fact]
    public async Task An_attempt_the_worker_retries_does_not_write_failed()
    {
        var store = new InMemoryEvalStore();
        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));
        var handler = CreateHandler(store, chat, publisher: null, TimeSpan.FromMinutes(5), new UnavailableJudgeFactory());
        var (context, run, _) = await ArrangeAsync(store, attempt: 1, maxAttempts: 3);

        await Should.ThrowAsync<InvalidOperationException>(() => handler.ExecuteAsync(context).AsTask());

        var after = (await store.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull();

        after.Status.ShouldNotBe(EvalRunStatus.Failed);
        after.CompletedAt.ShouldBeNull();
    }

    [Fact]
    public async Task The_attempt_the_workers_limit_ends_the_job_on_writes_failed()
    {
        var store = new InMemoryEvalStore();
        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));
        var handler = CreateHandler(store, chat, publisher: null, TimeSpan.FromMinutes(5), new UnavailableJudgeFactory());
        var (context, run, _) = await ArrangeAsync(store, attempt: 3, maxAttempts: 3);

        await Should.ThrowAsync<InvalidOperationException>(() => handler.ExecuteAsync(context).AsTask());

        (await store.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull().Status.ShouldBe(EvalRunStatus.Failed);
    }

    /// <summary>
    /// A run another writer closed while the cases ran keeps that outcome: the store refuses the handler's close, no
    /// completion event goes out for an outcome the run does not have, and the job still ends as its handler returned.
    /// </summary>
    [Fact]
    public async Task A_completion_the_store_refuses_publishes_no_webhook()
    {
        var store = new InMemoryEvalStore();
        var publisher = new RecordingPublisher();
        var (context, run, _) = await ArrangeAsync(store);
        var calls = 0;

        // The job is cancelled while its first case runs: the cancel endpoint closes the run.
        var chat = new FakeChatClient(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                store.CompleteRunAsync(new EvalRunCompletion
                {
                    EvalRunId = run.Id,
                    Status = EvalRunStatus.Cancelled,
                    CompletedAt = DateTimeOffset.UtcNow,
                    Total = 2,
                    Passed = 0,
                    Failed = 0,
                }).AsTask().GetAwaiter().GetResult().ShouldBeTrue();
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer"));
        });
        var handler = CreateHandler(store, chat, publisher, TimeSpan.FromMinutes(5));

        await handler.ExecuteAsync(context);

        publisher.Statuses.ShouldBeEmpty("the run did not end the way the handler would have closed it");

        var closed = (await store.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull();

        closed.Status.ShouldBe(EvalRunStatus.Cancelled);
        closed.Passed.ShouldBe(0);
    }

    /// <summary>
    /// The close lands and its answer is lost: the retry finds the run closed and the store answers that it wrote nothing.
    /// The run holds the handler's own outcome, so subscribers are told about it.
    /// </summary>
    [Fact]
    public async Task A_completion_whose_answer_was_lost_still_publishes_its_webhook()
    {
        var store = new FlakyCompletionEvalStore(new InMemoryEvalStore()) { LostAnswersLeft = 1 };
        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));
        var publisher = new RecordingPublisher();
        var handler = CreateHandler(store, chat, publisher, TimeSpan.FromMinutes(5));
        var (context, run, _) = await ArrangeAsync(store);

        await handler.ExecuteAsync(context);

        store.WrittenStatuses.ShouldBe([EvalRunStatus.Completed, EvalRunStatus.Completed], "the second try met a closed run");
        publisher.Statuses.ShouldBe([nameof(EvalRunStatus.Completed)]);
        (await store.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull().Passed.ShouldBe(2);
    }

    /// <summary>
    /// Three failures in a row: the queue wrote the job and then threw, the read back threw too, so the row was closed
    /// Failed although the job exists. The worker leases the job; the handler runs no case (no model is paid for an
    /// outcome nobody records) and fails the job for good with a code that names the run's status.
    /// </summary>
    [Fact]
    public async Task A_row_closed_as_failed_stays_failed_when_the_job_was_written_after_all()
    {
        var store = new InMemoryEvalStore();
        var publisher = new RecordingPublisher();
        var (context, run, reported) = await ArrangeAsync(store);
        var inner = new InMemoryJobStore();
        var items = context.Items.Select(static item => item.Input).ToArray();

        // The write landed and the call failed after it; the read back that would have found it fails as well.
        _ = await inner.EnqueueAsync(context.Job, items);
        var jobs = FaultProxy<IJobStore>.Create(
            inner,
            new FaultPlan
            {
                Fail = static call => call.Method switch
                {
                    nameof(IJobStore.EnqueueAsync) => new InvalidOperationException("the queue is down"),
                    nameof(IJobStore.GetAsync) => new TimeoutException("the read back is down too"),
                    _ => null,
                },
            });

        await Should.ThrowAsync<InvalidOperationException>(
            () => EvalRunPlaceholder.EnqueueAsync(jobs, store, context.Job, items, run, TimeProvider.System, NullLogger.Instance, CancellationToken.None).AsTask());

        (await store.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull().Status.ShouldBe(EvalRunStatus.Failed);
        (await inner.GetAsync(TenantId, context.Job.Id)).ShouldNotBeNull("the job was written after all");

        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));
        var handler = CreateHandler(store, chat, publisher, TimeSpan.FromMinutes(5));

        var thrown = await Should.ThrowAsync<JobPermanentFailureException>(() => handler.ExecuteAsync(context).AsTask());

        thrown.Code.ShouldBe("eval-run.already-failed");
        chat.CallCount.ShouldBe(0, "no case runs for a closed run");
        reported.ShouldBeEmpty();
        publisher.Statuses.ShouldBeEmpty();

        var stored = (await store.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull();

        stored.Status.ShouldBe(EvalRunStatus.Failed);
        stored.Failed.ShouldBe(stored.Total);
    }

    /// <summary>
    /// A run an earlier attempt completed (its write landed although the attempt saw it fail) is not run again: the job
    /// completes with the run's outcome, and no case is paid for twice.
    /// </summary>
    [Fact]
    public async Task A_completed_run_runs_no_case_and_its_job_completes()
    {
        var store = new InMemoryEvalStore();
        var publisher = new RecordingPublisher();
        var (context, run, _) = await ArrangeAsync(store, attempt: 2);

        (await store.CompleteRunAsync(new EvalRunCompletion
        {
            EvalRunId = run.Id,
            Status = EvalRunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Total = 2,
            Passed = 2,
            Failed = 0,
        })).ShouldBeTrue();

        var chat = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "a long enough answer")));

        await CreateHandler(store, chat, publisher, TimeSpan.FromMinutes(5)).ExecuteAsync(context);

        chat.CallCount.ShouldBe(0);
        publisher.Statuses.ShouldBeEmpty();
        (await store.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull().Passed.ShouldBe(2);
    }

    private static async Task<(JobContext Context, EvalRun Run, List<JobItemResult> Reported)> ArrangeAsync(IEvalStore store, int attempt = 1, int maxAttempts = 3)
    {
        var suite = await store.SaveSuiteAsync(new EvalSuite
        {
            TenantId = TenantId,
            Name = "graded-suite",
            AgentName = AgentName,
            Checks = JsonDocument.Parse("""[{"kind":"nonEmpty","minLength":1}]""").RootElement.Clone(),
        });

        var cases = await store.ReplaceCasesAsync(
            suite.Id,
            [
                new EvalCase { SuiteId = suite.Id, Seq = 0, Query = "first question" },
                new EvalCase { SuiteId = suite.Id, Seq = 1, Query = "second question" },
            ]);

        var jobId = Guid.NewGuid();

        var run = await store.CreateRunAsync(new EvalRun
        {
            Id = Guid.Empty,
            TenantId = TenantId,
            SuiteId = suite.Id,
            JobId = jobId,
            Status = EvalRunStatus.Pending,
            Total = cases.Count,
            StartedAt = DateTimeOffset.UtcNow,
        });

        var items = cases
            .Select((evalCase, seq) => new JobItemRecord
            {
                Id = Guid.NewGuid(),
                JobId = jobId,
                Seq = seq,
                Input = evalCase.Id.ToString(),
                Status = JobItemStatus.Pending,
            })
            .ToArray();

        var reported = new List<JobItemResult>();

        var context = new JobContext
        {
            MaxAttempts = maxAttempts,
            Job = new JobRecord
            {
                Id = jobId,
                TenantId = TenantId,
                HandlerKey = JobHandlerKeys.Eval,
                TargetName = AgentName,
                Status = JobStatus.Running,
                Payload = JsonSerializer.SerializeToElement(new { suiteName = suite.Name }),
                TotalItems = items.Length,
                Attempt = attempt,
                ScheduledFor = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            Items = items,
            ReportItemAsync = (result, _) =>
            {
                reported.Add(result);
                return default;
            },
            IsCancelledAsync = _ => new ValueTask<bool>(false),
        };

        return (context, run, reported);
    }

    private static EvalJobHandler CreateHandler(
        IEvalStore store,
        IChatClient chat,
        IWebhookPublisher? publisher,
        TimeSpan leaseDuration,
        IEvalEvaluatorFactory? evaluators = null,
        TimeProvider? clock = null,
        int settingMaxAttempts = 3)
        => new(
            store,
            new SingleAgentCatalog(new ChatClientAgent(chat, new ChatClientAgentOptions { Name = AgentName })),
            new ParameterizedAgentFactory(
                TestLookups.Empty(),
                new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider()), TestData.Registry()),
                [],
                new StaticOptionsMonitor<TraconOptions>(new TraconOptions())),
            new EvalCheckRegistry([]),
            evaluators ?? new LocalEvalEvaluatorFactory(),
            NullLogger<EvalJobHandler>.Instance,
            webhookPublisher: publisher,
            schedulingOptions: new StaticOptionsMonitor<TraconSchedulingOptions>(
                new TraconSchedulingOptions { LeaseDuration = leaseDuration, MaxAttempts = settingMaxAttempts }),
            timeProvider: clock);

    /// <summary>
    /// An eval store that refuses the <see cref="EvalRunStatus.Completed"/> write while
    /// failures are left. Every other write goes through, so a handler that answers
    /// the refusal by writing <see cref="EvalRunStatus.Failed"/> is seen doing so.
    /// </summary>
    private sealed class FlakyCompletionEvalStore(IEvalStore inner) : IEvalStore
    {
        public int CompletedWriteFailuresLeft { get; set; }

        public int FailedWriteFailuresLeft { get; set; }

        /// <summary>How many writes still land in the inner store and then fail, as an answer lost on the wire.</summary>
        public int LostAnswersLeft { get; set; }

        /// <summary>The status of every completion that reached the inner store.</summary>
        public List<EvalRunStatus> WrittenStatuses { get; } = [];

        public ValueTask<bool> CompleteRunAsync(EvalRunCompletion completion, CancellationToken cancellationToken = default)
        {
            if (completion.Status == EvalRunStatus.Completed && CompletedWriteFailuresLeft > 0)
            {
                CompletedWriteFailuresLeft--;

                throw new InvalidOperationException("The eval store is unavailable.");
            }

            if (completion.Status == EvalRunStatus.Failed && FailedWriteFailuresLeft > 0)
            {
                FailedWriteFailuresLeft--;

                throw new InvalidOperationException("The eval store is unavailable.");
            }

            WrittenStatuses.Add(completion.Status);

            if (LostAnswersLeft > 0)
            {
                LostAnswersLeft--;

                return LoseAnswerAsync(completion, cancellationToken);
            }

            return inner.CompleteRunAsync(completion, cancellationToken);
        }

        public ValueTask<IReadOnlyList<EvalSuite>> ListSuitesAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.ListSuitesAsync(tenantId, cancellationToken);

        private async ValueTask<bool> LoseAnswerAsync(EvalRunCompletion completion, CancellationToken cancellationToken)
        {
            (await inner.CompleteRunAsync(completion, cancellationToken)).ShouldBeTrue();

            throw new TimeoutException("The eval store wrote the close and its answer was lost.");
        }

        public ValueTask<EvalSuite?> GetSuiteAsync(string tenantId, string name, CancellationToken cancellationToken = default)
            => inner.GetSuiteAsync(tenantId, name, cancellationToken);

        public ValueTask<EvalSuite> SaveSuiteAsync(EvalSuite suite, CancellationToken cancellationToken = default)
            => inner.SaveSuiteAsync(suite, cancellationToken);

        public ValueTask<bool> DeleteSuiteAsync(string tenantId, string name, CancellationToken cancellationToken = default)
            => inner.DeleteSuiteAsync(tenantId, name, cancellationToken);

        public ValueTask<IReadOnlyList<EvalCase>> ListCasesAsync(Guid suiteId, CancellationToken cancellationToken = default)
            => inner.ListCasesAsync(suiteId, cancellationToken);

        public ValueTask<IReadOnlyList<EvalCase>> ReplaceCasesAsync(
            Guid suiteId,
            IReadOnlyList<EvalCase> cases,
            CancellationToken cancellationToken = default)
            => inner.ReplaceCasesAsync(suiteId, cases, cancellationToken);

        public ValueTask<EvalCaseAddResult> AddCaseAsync(
            Guid suiteId,
            EvalCaseDraft draft,
            CancellationToken cancellationToken = default)
            => inner.AddCaseAsync(suiteId, draft, cancellationToken);

        public ValueTask<EvalRun> CreateRunAsync(EvalRun run, CancellationToken cancellationToken = default)
            => inner.CreateRunAsync(run, cancellationToken);

        public ValueTask MarkRunRunningAsync(
            Guid evalRunId,
            int? agentVersion,
            string? modelId,
            CancellationToken cancellationToken = default)
            => inner.MarkRunRunningAsync(evalRunId, agentVersion, modelId, cancellationToken);

        public ValueTask<EvalRun?> GetRunAsync(string tenantId, Guid evalRunId, CancellationToken cancellationToken = default)
            => inner.GetRunAsync(tenantId, evalRunId, cancellationToken);

        public ValueTask<EvalRun?> GetRunByJobIdAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
            => inner.GetRunByJobIdAsync(tenantId, jobId, cancellationToken);

        public ValueTask<IReadOnlyList<EvalRun>> QueryRunsAsync(EvalRunQuery query, CancellationToken cancellationToken = default)
            => inner.QueryRunsAsync(query, cancellationToken);

        public ValueTask RecordCaseResultAsync(EvalCaseResult result, CancellationToken cancellationToken = default)
            => inner.RecordCaseResultAsync(result, cancellationToken);

        public ValueTask<IReadOnlyList<EvalCaseResult>> ListCaseResultsAsync(
            string tenantId,
            Guid evalRunId,
            CancellationToken cancellationToken = default)
            => inner.ListCaseResultsAsync(tenantId, evalRunId, cancellationToken);

        public ValueTask<EvalRunDiff?> DiffRunsAsync(EvalRunDiffQuery query, CancellationToken cancellationToken = default)
            => inner.DiffRunsAsync(query, cancellationToken);
    }

    /// <summary>Grades with a judge whose structured answer is always cut off at its output limit.</summary>
    private sealed class TruncatedJudgeFactory : IEvalEvaluatorFactory, IAgentEvaluator
    {
        public string Name => "truncated-judge";

        public IAgentEvaluator Create(IReadOnlyList<EvalCheck> checks) => this;

        public Task<AgentEvaluationResults> EvaluateAsync(
            IReadOnlyList<EvalItem> items,
            string evalName = "Agent Framework Eval",
            CancellationToken cancellationToken = default)
            => throw new TraconOutputTruncatedException("The judge stopped at its output token limit.");
    }

    /// <summary>Grades with a judge that is down: an ordinary failure, one a later attempt may not meet.</summary>
    private sealed class UnavailableJudgeFactory : IEvalEvaluatorFactory, IAgentEvaluator
    {
        public string Name => "unavailable-judge";

        public IAgentEvaluator Create(IReadOnlyList<EvalCheck> checks) => this;

        public Task<AgentEvaluationResults> EvaluateAsync(
            IReadOnlyList<EvalItem> items,
            string evalName = "Agent Framework Eval",
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The judge is unavailable.");
    }

    private sealed class SingleAgentCatalog(AIAgent agent) : IAgentCatalog
    {
        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => new((IReadOnlyList<AgentDescriptor>)
            [
                new AgentDescriptor
                {
                    Name = AgentName,
                    Origin = AgentDefinitionOrigin.Code,
                    SourceName = "test",
                    Version = 1,
                },
            ]);

        public ValueTask<AIAgent?> ResolveAsync(string agentName, AgentResolveOptions? options = null, CancellationToken cancellationToken = default)
            => new(string.Equals(agentName, AgentName, StringComparison.Ordinal) ? agent : null);
    }

    private sealed class RecordingPublisher : IWebhookPublisher
    {
        public List<string?> Statuses { get; } = [];

        public ValueTask<int> PublishAsync(
            string tenantId,
            string eventType,
            WebhookEventPayload payload,
            CancellationToken cancellationToken = default)
        {
            if (string.Equals(eventType, WebhookEvents.EvalCompleted, StringComparison.Ordinal))
            {
                Statuses.Add(payload.Eval?.Status);
            }

            return new ValueTask<int>(1);
        }
    }
}
