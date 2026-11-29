using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Tracon.Core.UnitTests.Evaluation;

/// <summary>Tests for the online evaluation job handler.</summary>
public sealed class OnlineEvalJobHandlerTests
{
    private const string Tenant = "acme";
    private const string Agent = "support";

    [Fact]
    public async Task Missing_run_produces_no_error_and_writes_no_score()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(runs, new InMemoryRunInputStore(), scores, [new ScriptedJudge("model", static _ => JudgeVerdict.Headline("model", 80))]);

        var runId = Guid.NewGuid();
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        reported.Single().Status.ShouldBe(JobItemStatus.Completed);
        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task No_sampling_and_no_error_when_run_inputs_record_is_missing()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var runId = await SeedRunAsync(runs, withOutput: true);

        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(runs, new InMemoryRunInputStore(), scores, [new ScriptedJudge("model", static _ => JudgeVerdict.Headline("model", 80))]);
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        reported.Single().Status.ShouldBe(JobItemStatus.Completed);
        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_run_inputs_record_with_no_messages_is_judged_like_a_missing_one()
    {
        // A workflow run that declares parameters writes a run_inputs row
        // that holds its values and no messages. Before that row existed the judge
        // skipped such a run; with it, the judge would score blind (an empty input).
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var runId = await SeedRunAsync(runs, withOutput: true);

        var inputs = new InMemoryRunInputStore();
        await inputs.SaveAsync(new RunInputRecord
        {
            RunId = runId,
            TenantId = Tenant,
            Messages = [],
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["tone"] = "formal" },
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var scores = new InMemoryRunScoreStore();
        var judged = false;
        var handler = BuildHandler(runs, inputs, scores, [new ScriptedJudge("model", _ =>
        {
            judged = true;
            return JudgeVerdict.Headline("model", 80);
        })]);
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        reported.Single().Status.ShouldBe(JobItemStatus.Completed);
        judged.ShouldBeFalse();
        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Nothing_is_written_when_no_judge_is_registered()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);

        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(runs, inputs, scores, []);
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        reported.Single().Status.ShouldBe(JobItemStatus.Completed);
        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task No_score_is_written_when_the_output_cannot_be_read()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: false, inputs: inputs);

        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(runs, inputs, scores, [new ScriptedJudge("model", static _ => JudgeVerdict.Headline("model", 80))]);
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        reported.Single().Status.ShouldBe(JobItemStatus.Completed);
        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Score_is_written_with_the_correct_fields()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);

        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(
            runs,
            inputs,
            scores,
            [new ScriptedJudge("model", static _ => JudgeVerdict.Headline("model", 42, "reason"))]);
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        reported.Single().Status.ShouldBe(JobItemStatus.Completed);

        var saved = (await scores.ListAsync(Tenant, runId)).Single();
        saved.Kind.ShouldBe(RunScoreKind.Numeric);
        saved.Value.ShouldBe(42);
        saved.Comment.ShouldBe("reason");
        saved.Source.ShouldBe("judge:model");
        saved.Author.ShouldBe("judge:model");
    }

    /// <remarks>
    /// The handler is the only place a <see cref="RunJudgment"/> becomes score
    /// rows, so this is where "the judge reported a version" has to turn into
    /// "every row carries it". A judge reporting several metrics stamps them
    /// all: the version belongs to the component, not to one metric.
    /// </remarks>
    [Fact]
    public async Task The_judgments_evaluator_version_reaches_EVERY_score_row()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);

        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(
            runs,
            inputs,
            scores,
            [new ScriptedJudge("quality", static _ => new RunJudgment
            {
                EvaluatorVersion = "9.7.0-preview.1.25356.2",
                Scores =
                [
                    new JudgeScore { Name = "quality.Relevance", Kind = RunScoreKind.Numeric, Value = 80 },
                    new JudgeScore { Name = "quality.Coherence", Kind = RunScoreKind.Numeric, Value = 90 },
                ],
            })]);

        await handler.ExecuteAsync(ExecutionContext(runId, []));

        var saved = await scores.ListAsync(Tenant, runId);

        saved.Count.ShouldBe(2);
        saved.ShouldAllBe(static score => score.EvaluatorVersion == "9.7.0-preview.1.25356.2");
    }

    /// <remarks>
    /// A judge that reports no version leaves the column NULL, which is what
    /// every human and API score carries too. It is not "version zero".
    /// </remarks>
    [Fact]
    public async Task A_judge_reporting_no_version_leaves_the_column_null()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);

        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(
            runs,
            inputs,
            scores,
            [new ScriptedJudge("model", static _ => JudgeVerdict.Headline("model", 42, "reason"))]);

        await handler.ExecuteAsync(ExecutionContext(runId, []));

        (await scores.ListAsync(Tenant, runId)).Single().EvaluatorVersion.ShouldBeNull();
    }

    /// <remarks>
    /// 🚨 The bound is checked BEFORE the first write, not on it. Validating
    /// per row would let the first rows land and the set fail halfway, and the
    /// retry checkpoint cannot tell a half-written set from a complete one.
    /// </remarks>
    [Fact]
    public async Task An_over_long_evaluator_version_fails_the_judge_BEFORE_any_row_is_written()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);

        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(
            runs,
            inputs,
            scores,
            [new ScriptedJudge("quality", static _ => new RunJudgment
            {
                EvaluatorVersion = new string('9', RunScoreRules.MaxEvaluatorVersionLength + 1),
                Scores =
                [
                    new JudgeScore { Name = "quality.Relevance", Kind = RunScoreKind.Numeric, Value = 80 },
                    new JudgeScore { Name = "quality.Coherence", Kind = RunScoreKind.Numeric, Value = 90 },
                ],
            })]);

        await handler.ExecuteAsync(ExecutionContext(runId, []));

        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Judge_that_cannot_decide_does_not_silently_write_zero()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);

        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(
            runs,
            inputs,
            scores,
            [new ScriptedJudge("model", static _ => JudgeVerdict.Headline("model", null, "unclear"))]);
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Job_is_retried_with_backoff_when_one_judge_fails_and_the_other_still_writes()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);

        var okJudge = new ScriptedJudge("good", static _ => JudgeVerdict.Headline("good", 70));
        var badJudge = new ScriptedJudge("bad", static _ => throw new InvalidOperationException("model crashed"));

        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(runs, inputs, scores, [okJudge, badJudge]);
        var reported = new List<JobItemResult>();

        var exception = await Should.ThrowAsync<JobRetryException>(
            () => handler.ExecuteAsync(ExecutionContext(runId, reported)).AsTask());

        exception.RetryAfter.ShouldNotBeNull();
        exception.RetryAfter!.Value.ShouldBeGreaterThan(TimeSpan.Zero);

        // The successful judge's score is RECORDED even though the job is retried.
        var saved = (await scores.ListAsync(Tenant, runId)).Single();
        saved.Source.ShouldBe("judge:good");

        // Because the job failed, the item was never reported (stays Pending).
        reported.ShouldBeEmpty();
    }

    [Fact]
    public async Task JudgeRunAsync_called_twice_updates_the_same_judges_row_instead_of_duplicating()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);

        var judge = new ScriptedJudge("model", static _ => JudgeVerdict.Headline("model", 55));
        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(runs, inputs, scores, [judge]);

        var run = await runs.GetRunAsync(runId);

        await handler.JudgeRunAsync(run!);
        await handler.JudgeRunAsync(run!);

        (await scores.ListAsync(Tenant, runId)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Invalid_score_is_a_terminal_contract_failure_and_is_not_persisted()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);
        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(runs, inputs, scores, [new ScriptedJudge("invalid", static _ => JudgeVerdict.Headline("invalid", 101))]);
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        reported.Single().Status.ShouldBe(JobItemStatus.Failed);
        reported.Single().Error.ShouldBe("invalid (judge_contract)");
        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Judge_timeout_is_retryable_and_does_not_write_a_score()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);
        var scores = new InMemoryRunScoreStore();
        var clock = new ManualClock();
        var timeout = TimeSpan.FromMinutes(2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = BuildHandler(
            runs,
            inputs,
            scores,
            [new AsyncJudge("slow", async (_, token) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token); // delay: simulated
                return new RunJudgment();
            })],
            new OnlineEvaluationOptions { JudgeTimeout = timeout },
            clock);

        var execution = handler.ExecuteAsync(ExecutionContext(runId, [])).AsTask();

        await started.Task.WaitAsync(WaitUntil.DefaultTimeout);
        clock.Advance(timeout);

        await Should.ThrowAsync<JobRetryException>(() => execution);

        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_judges_token_is_cancelled_when_the_hosts_clock_reaches_the_judge_timeout_and_not_before()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);
        var clock = new ManualClock();
        var timeout = TimeSpan.FromMinutes(2);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = BuildHandler(
            runs,
            inputs,
            new InMemoryRunScoreStore(),
            [new AsyncJudge("watches-its-token", async (context, token) =>
            {
                // The registration stays: the delay below ends this method the moment the token is cancelled, and a disposal on that path
                // can remove the callback before the cancelling thread has run it. The token's source drops it.
                _ = token.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled);

                watching.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token); // delay: simulated
                return new RunJudgment();
            })],
            new OnlineEvaluationOptions { JudgeTimeout = timeout },
            clock);

        var execution = handler.ExecuteAsync(ExecutionContext(runId, [])).AsTask();

        await watching.Task.WaitAsync(WaitUntil.DefaultTimeout);
        clock.Advance(timeout - TimeSpan.FromMilliseconds(1));

        cancelled.Task.IsCompleted.ShouldBeFalse("the judge's budget ended before the clock reached the timeout");

        clock.Advance(TimeSpan.FromMilliseconds(1));

        cancelled.Task.IsCompleted.ShouldBeTrue("the judge's budget did not end when the clock reached the timeout");

        await Should.ThrowAsync<JobRetryException>(() => execution);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Unauthorized)]
    [InlineData(System.Net.HttpStatusCode.NotFound)]
    public async Task A_judge_that_gets_a_permanent_client_error_fails_the_item_without_a_retry(System.Net.HttpStatusCode status)
    {
        // Every judge exception was retryable, so a judge
        // whose model answers 401 or 404 was retried up to MaxAttempts with
        // backoff, and each attempt sent the same rejected request.
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);
        var scores = new InMemoryRunScoreStore();
        var handler = BuildHandler(
            runs,
            inputs,
            scores,
            [new AsyncJudge("rejected", (_, _) => throw new HttpRequestException("rejected", null, status))]);
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        reported.Single().Status.ShouldBe(JobItemStatus.Failed);
        reported.Single().Error.ShouldBe("rejected (judge_failed)");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_judge_whose_answer_was_cut_off_at_the_output_limit_fails_the_item_without_a_retry(bool wrapped)
    {
        // Audit finding: a truncated structured judge answer was retryable, so
        // the job sent the same request with the same limit up to MaxAttempts
        // times and paid for the same cut-off answer each time. An evaluator
        // from another package can wrap the exception, so both shapes count.
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);
        var truncated = new TraconOutputTruncatedException("cut off") { ProviderName = "scripted", MaxOutputTokens = 16 };
        Exception thrown = wrapped ? new InvalidOperationException("evaluator failed", truncated) : truncated;
        var handler = BuildHandler(
            runs,
            inputs,
            new InMemoryRunScoreStore(),
            [new AsyncJudge("cut-off", (_, _) => throw thrown)]);
        var reported = new List<JobItemResult>();

        await handler.ExecuteAsync(ExecutionContext(runId, reported));

        reported.Single().Status.ShouldBe(JobItemStatus.Failed);
        reported.Single().Error.ShouldBe("cut-off (judge_failed)");
    }

    [Fact]
    public async Task A_judge_that_gets_a_server_error_is_retried()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);
        var handler = BuildHandler(
            runs,
            inputs,
            new InMemoryRunScoreStore(),
            [new AsyncJudge("unavailable", static (_, _) => throw new HttpRequestException("down", null, System.Net.HttpStatusCode.ServiceUnavailable))]);

        await Should.ThrowAsync<JobRetryException>(() => handler.ExecuteAsync(ExecutionContext(runId, [])).AsTask());
    }

    [Fact]
    public async Task Judge_timeout_cuts_off_the_wait_when_the_judge_ignores_cancellation()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);
        var scores = new InMemoryRunScoreStore();
        var clock = new ManualClock();
        var timeout = TimeSpan.FromMinutes(2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = BuildHandler(
            runs,
            inputs,
            scores,
            [new AsyncJudge("ignores-cancellation", async (_, _) =>
            {
                started.SetResult();
                await release.Task;
                return JudgeVerdict.Headline("ignores-cancellation", 91);
            })],
            new OnlineEvaluationOptions { JudgeTimeout = timeout },
            clock);
        var run = await runs.GetRunAsync(runId);

        var judging = handler.JudgeRunAsync(run!).AsTask();
        await started.Task.WaitAsync(WaitUntil.DefaultTimeout);

        try
        {
            // The judge is released only in the finally block below: a handler that waited for it instead of its
            // timeout never completes here. The clock moves by the timeout and by nothing else.
            await clock.AdvanceUntilAsync(judging, within: timeout);

            var result = await judging;
            result.Scores.ShouldBeEmpty();
            result.Failures.ShouldHaveSingleItem().ErrorType.ShouldBe("judge_timeout");
            clock.Steps.ShouldBe([timeout]);
        }
        finally
        {
            release.TrySetResult();
        }

        await release.Task;
        (await scores.ListAsync(Tenant, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated_without_normalizing_it_as_a_judge_failure()
    {
        var runs = new InMemoryRunStore(tenantContext: new FixedTenantContext(Tenant));
        var inputs = new InMemoryRunInputStore();
        var runId = await SeedRunAsync(runs, withOutput: true, inputs: inputs);
        var handler = BuildHandler(
            runs,
            inputs,
            new InMemoryRunScoreStore(),
            [new AsyncJudge("slow", static async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token); // delay: simulated
                return new RunJudgment();
            })]);
        var run = await runs.GetRunAsync(runId);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => handler.JudgeRunAsync(run!, cancellationToken: cancellation.Token).AsTask());
    }

    private static async Task<Guid> SeedRunAsync(
        InMemoryRunStore runs,
        bool withOutput,
        InMemoryRunInputStore? inputs = null)
    {
        var runId = TraconId.NewId();
        var now = DateTimeOffset.UtcNow;

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = Agent,
            TenantId = Tenant,
            StartedAt = now,
        });

        if (inputs is not null)
        {
            await inputs.SaveAsync(new RunInputRecord
            {
                RunId = runId,
                TenantId = Tenant,
                Messages = [new ChatMessage(ChatRole.User, "hello")],
                CreatedAt = now,
            });
        }

        if (withOutput)
        {
            await runs.AppendEventAsync(new RunEvent
            {
                RunId = runId,
                Sequence = 0,
                Type = RunEventType.MessageCompleted,
                Timestamp = now,
                Text = "answer text",
            });
        }

        await runs.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = now,
        });

        return runId;
    }

    private static JobContext ExecutionContext(Guid runId, List<JobItemResult> reported) => new()
    {
        MaxAttempts = 3,
        Job = Job(),
        Items = [Item(runId)],
        ReportItemAsync = (result, _) =>
        {
            reported.Add(result);
            return default;
        },
        IsCancelledAsync = _ => new ValueTask<bool>(false),
    };

    private static JobRecord Job() => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Tenant,
        HandlerKey = JobHandlerKeys.OnlineEval,
        TargetName = Agent,
        Status = JobStatus.Running,
        Attempt = 1,
        ScheduledFor = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static JobItemRecord Item(Guid runId)
        => new() { Id = Guid.NewGuid(), JobId = Guid.NewGuid(), Seq = 0, Input = runId.ToString(), Status = JobItemStatus.Pending };

    private static OnlineEvalJobHandler BuildHandler(
        InMemoryRunStore runs,
        InMemoryRunInputStore inputs,
        InMemoryRunScoreStore scores,
        IReadOnlyList<IRunJudge> judges,
        OnlineEvaluationOptions? options = null,
        TimeProvider? clock = null)
        => new(
            runs,
            inputs,
            scores,
            judges,
            new FixedTenantContext(Tenant),
            timeProvider: clock,
            optionsMonitor: options is null ? null : new FixedOptionsMonitor(options));

    private sealed class FixedTenantContext(string tenantId) : ITenantContext
    {
        public string TenantId => tenantId;
    }

    private sealed class ScriptedJudge(string name, Func<RunJudgeContext, RunJudgment> respond) : IRunJudge
    {
        public string Name => name;

        public ValueTask<RunJudgment> JudgeAsync(RunJudgeContext context, CancellationToken cancellationToken = default)
            => new(respond(context));
    }

    private sealed class AsyncJudge(string name, Func<RunJudgeContext, CancellationToken, ValueTask<RunJudgment>> respond) : IRunJudge
    {
        public string Name => name;

        public ValueTask<RunJudgment> JudgeAsync(RunJudgeContext context, CancellationToken cancellationToken = default)
            => respond(context, cancellationToken);
    }

    private sealed class FixedOptionsMonitor(OnlineEvaluationOptions value) : IOptionsMonitor<OnlineEvaluationOptions>
    {
        public OnlineEvaluationOptions CurrentValue => value;

        public OnlineEvaluationOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<OnlineEvaluationOptions, string?> listener) => null;
    }
}
