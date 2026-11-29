using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Tests for the per-judge retry checkpoint against the real
/// <see cref="IJobStore"/> queue and the manual scoring endpoint.
/// </summary>
public sealed class OnlineEvalRetryTests
{
    [Fact]
    public async Task Successful_judges_are_not_re_invoked_when_a_queued_job_retries()
    {
        var goodJudge = new CountingRunJudge("good", 70);
        var flakyJudge = new FlakyRunJudge("flaky", failuresBeforeSuccess: 1, score: 55);

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: tracon =>
            tracon.UseScheduling(static options => options.RunWorker = false),
            configureServices: services =>
            {
                // The worker's own poll/backoff loop is not exercised here: this
                // test drives the queue directly so the retry backoff (30s+)
                // does not make the test slow or flaky.
                services.AddSingleton<IRunJudge>(goodJudge);
                services.AddSingleton<IRunJudge>(flakyJudge);
            });

        var jobStore = host.Services.GetRequiredService<IJobStore>();
        var jobHandler = host.Services.GetRequiredService<OnlineEvalJobHandler>();
        var tenantContext = host.Services.GetRequiredService<ITenantContext>();
        var scores = host.Services.GetRequiredService<IRunScoreStore>();
        var runId = await SeedScorableRunAsync(host);
        var now = DateTimeOffset.UtcNow;

        var job = await jobStore.EnqueueAsync(
            new JobRecord
            {
                Id = TraconId.NewId(),
                TenantId = tenantContext.TenantId,
                HandlerKey = JobHandlerKeys.OnlineEval,
                TargetName = "test-agent",
                Status = JobStatus.Pending,
                Payload = JsonSerializer.SerializeToElement(new[] { runId.ToString() }),
                ScheduledFor = now,
                CreatedAt = now,
            },
            [runId.ToString()]);

        await RunOneAttemptAsync(jobStore, jobHandler, job.Id);

        var afterFirstAttempt = await jobStore.GetAsync(tenantContext.TenantId, job.Id);
        afterFirstAttempt.ShouldNotBeNull();
        afterFirstAttempt!.Status.ShouldBe(JobStatus.Pending);
        afterFirstAttempt.Attempt.ShouldBe(1);

        await RunOneAttemptAsync(jobStore, jobHandler, job.Id);

        var afterSecondAttempt = await jobStore.GetAsync(tenantContext.TenantId, job.Id);
        afterSecondAttempt.ShouldNotBeNull();
        afterSecondAttempt!.Status.ShouldBe(JobStatus.Completed);
        afterSecondAttempt.Attempt.ShouldBe(2);

        // The whole point of the checkpoint: the judge that already succeeded
        // on attempt 1 is NOT called again on attempt 2.
        goodJudge.CallCount.ShouldBe(1);
        flakyJudge.CallCount.ShouldBe(2);

        (await scores.ListAsync(tenantContext.TenantId, runId)).Count.ShouldBe(2);
    }

    /// <summary>
    /// 🚨 The retry checkpoint comes from the existing score rows: a judge that holds MORE THAN ONE named score
    /// row is still recognised as having scored the run.
    /// </summary>
    /// <remarks>
    /// Names joined the uniqueness key, so one author can now hold
    /// several rows. The checkpoint asks "has this judge scored?" over
    /// <c>Author</c> ALONE; keying it on (author, name) would let a retry call
    /// a judge that had already run.
    /// </remarks>
    [Fact]
    public async Task A_judge_holding_two_named_scores_is_still_skipped_on_retry()
    {
        var goodJudge = new CountingRunJudge("good", 70);
        var flakyJudge = new FlakyRunJudge("flaky", failuresBeforeSuccess: 1, score: 55);

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: tracon =>
            tracon.UseScheduling(static options => options.RunWorker = false),
            configureServices: services =>
            {
                services.AddSingleton<IRunJudge>(goodJudge);
                services.AddSingleton<IRunJudge>(flakyJudge);
            });

        var jobStore = host.Services.GetRequiredService<IJobStore>();
        var jobHandler = host.Services.GetRequiredService<OnlineEvalJobHandler>();
        var tenantContext = host.Services.GetRequiredService<ITenantContext>();
        var scores = host.Services.GetRequiredService<IRunScoreStore>();
        var runId = await SeedScorableRunAsync(host);
        var now = DateTimeOffset.UtcNow;

        var job = await jobStore.EnqueueAsync(
            new JobRecord
            {
                Id = TraconId.NewId(),
                TenantId = tenantContext.TenantId,
                HandlerKey = JobHandlerKeys.OnlineEval,
                TargetName = "test-agent",
                Status = JobStatus.Pending,
                Payload = JsonSerializer.SerializeToElement(new[] { runId.ToString() }),
                ScheduledFor = now,
                CreatedAt = now,
            },
            [runId.ToString()]);

        // Attempt 1: 'good' scores, 'flaky' throws and the job stays pending.
        await RunOneAttemptAsync(jobStore, jobHandler, job.Id);

        goodJudge.CallCount.ShouldBe(1);

        // A SECOND named row under the same judge author -- the shape a second named
        // score makes possible and the shape the checkpoint must survive.
        await scores.UpsertAsync(new RunScore
        {
            TenantId = tenantContext.TenantId,
            RunId = runId,
            Name = "verbosity",
            Kind = RunScoreKind.Numeric,
            Value = 42,
            Source = "judge:good",
            Author = "judge:good",
            CreatedAt = now,
        });

        await RunOneAttemptAsync(jobStore, jobHandler, job.Id);

        var completed = await jobStore.GetAsync(tenantContext.TenantId, job.Id);
        completed.ShouldNotBeNull();
        completed!.Status.ShouldBe(JobStatus.Completed);

        goodJudge.CallCount.ShouldBe(1);
        flakyJudge.CallCount.ShouldBe(2);

        // good/quality + good/verbosity + flaky -- three rows, none overwritten.
        (await scores.ListAsync(tenantContext.TenantId, runId)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task Manual_scoring_still_reruns_a_judge_that_already_scored_the_run()
    {
        var judge = new CountingRunJudge("good", 70);

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => services.AddSingleton<IRunJudge>(judge));

        var runId = await SeedScorableRunAsync(host);

        using var first = await host.Client.PostAsync(JudgeUri(runId), content: null);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var second = await host.Client.PostAsync(JudgeUri(runId), content: null);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);

        // Manual re-judgment is a deliberate "score this again" request from a
        // caller; it must never be affected by the queued-retry checkpoint.
        judge.CallCount.ShouldBe(2);

        var scores = host.Services.GetRequiredService<IRunScoreStore>();
        var tenantContext = host.Services.GetRequiredService<ITenantContext>();
        (await scores.ListAsync(tenantContext.TenantId, runId)).ShouldHaveSingleItem();
    }

    /// <summary>
    /// Audit finding on the output limit: the model judge's structured
    /// answer cut off at the limit was retryable. The job had attempts left, so
    /// it sent the same request with the same limit again and paid for the
    /// same cut-off answer each time.
    /// </summary>
    [Fact]
    public async Task A_model_judge_whose_answer_is_cut_off_at_the_limit_calls_the_model_once()
    {
        var judgeModel = new FinishReasonModelProvider("judge-model")
            .Text("{\"score\": 7", ChatFinishReason.Length, inputTokens: 50, outputTokens: 16)
            .Text("{\"score\": 7", ChatFinishReason.Length, inputTokens: 50, outputTokens: 16)
            .Text("{\"score\": 7", ChatFinishReason.Length, inputTokens: 50, outputTokens: 16);

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                .AddModelProvider(judgeModel)
                .AddModelRunJudge(static options => options.Model = new ModelBinding
                {
                    Provider = "judge-model",
                    Model = "judge-model-1",
                    MaxOutputTokens = 16,
                });
                builder.UseScheduling(static options => options.RunWorker = false);
            });

        var jobStore = host.Services.GetRequiredService<IJobStore>();
        var jobHandler = host.Services.GetRequiredService<OnlineEvalJobHandler>();
        var tenantContext = host.Services.GetRequiredService<ITenantContext>();
        var runId = await SeedScorableRunAsync(host);
        var now = DateTimeOffset.UtcNow;

        var job = await jobStore.EnqueueAsync(
            new JobRecord
            {
                Id = TraconId.NewId(),
                TenantId = tenantContext.TenantId,
                HandlerKey = JobHandlerKeys.OnlineEval,
                TargetName = "test-agent",
                Status = JobStatus.Pending,
                Payload = JsonSerializer.SerializeToElement(new[] { runId.ToString() }),
                ScheduledFor = now,
                CreatedAt = now,
                MaxAttempts = 3,
            },
            [runId.ToString()]);

        await RunOneAttemptAsync(jobStore, jobHandler, job.Id);

        var afterAttempt = await jobStore.GetAsync(tenantContext.TenantId, job.Id);
        afterAttempt.ShouldNotBeNull();
        afterAttempt!.Status.ShouldBe(JobStatus.Completed, "a cut-off answer does not put the job back in the queue");
        afterAttempt.Attempt.ShouldBe(1);

        var item = (await jobStore.ListItemsAsync(job.Id)).ShouldHaveSingleItem();
        item.Status.ShouldBe(JobItemStatus.Failed);
        item.Error.ShouldBe("model (judge_failed)");

        judgeModel.Calls.ShouldBe(1);
        judgeModel.Options.Single()!.MaxOutputTokens.ShouldBe(16);

        // The judge records its own run: it ended cut off, not on some other error.
        var judgeRun = (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { OnlyRootRuns = false, Take = 10 }))
            .Single(run => run.Id != runId);
        judgeRun.Error.ShouldNotBeNull();
        judgeRun.Error.Class.ShouldBe(RunErrorClass.OutputTruncated);
        (await host.Services.GetRequiredService<IRunScoreStore>().ListAsync(tenantContext.TenantId, runId)).ShouldBeEmpty();
    }

    private static async Task RunOneAttemptAsync(IJobStore jobStore, OnlineEvalJobHandler handler, Guid jobId)
    {
        var owner = $"test-worker-{Guid.NewGuid():N}";
        var leased = await jobStore.LeaseAsync(new JobLeaseRequest { Owner = owner, LeaseDuration = TimeSpan.FromMinutes(5) });
        leased.ShouldNotBeNull();
        leased!.Id.ShouldBe(jobId);

        var lease = JobLease.Of(leased);

        (await jobStore.MarkRunningAsync(lease)).ShouldBeTrue();
        var items = await jobStore.ListItemsAsync(leased.Id);

        var context = new JobContext
        {
            MaxAttempts = 3,
            Job = leased,
            Items = items,
            ReportItemAsync = (result, cancellationToken) => jobStore.ReportItemAsync(result, cancellationToken),
            IsCancelledAsync = _ => new ValueTask<bool>(false),
        };

        try
        {
            await handler.ExecuteAsync(context);

            (await jobStore.CompleteAsync(
                lease,
                new JobCompletion
                {
                    Status = JobStatus.Completed,
                    CompletedAt = DateTimeOffset.UtcNow,
                })).ShouldBeTrue();
        }
        catch (JobRetryException exception)
        {
            // The real backoff delay is skipped here on purpose (see the
            // comment at the call site); only the re-lease/attempt-increment
            // behavior under test needs to be real.
            (await jobStore.ReleaseForRetryAsync(lease, exception.Message, retryAfter: TimeSpan.Zero)).ShouldBeTrue();
        }
    }

    private static Uri JudgeUri(Guid runId) => new($"/tracon/api/runs/{runId}/judge", UriKind.Relative);

    private static async Task<Guid> SeedScorableRunAsync(TraconTestHost host)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var inputs = host.Services.GetRequiredService<IRunInputStore>();
        var runId = TraconId.NewId();
        var now = DateTimeOffset.UtcNow;

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "test-agent",
            StartedAt = now,
            TenantId = "default",
        });

        await inputs.SaveAsync(new RunInputRecord
        {
            RunId = runId,
            TenantId = "default",
            Messages = [new ChatMessage(ChatRole.User, "question")],
            CreatedAt = now,
        });

        await runs.AppendEventAsync(new RunEvent
        {
            RunId = runId,
            Sequence = 0,
            Type = RunEventType.MessageCompleted,
            Timestamp = now,
            Text = "answer",
        });

        await runs.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = now,
        });

        return runId;
    }

    private sealed class CountingRunJudge(string name, int score) : IRunJudge
    {
        private int _callCount;

        public string Name => name;

        public int CallCount => _callCount;

        public ValueTask<RunJudgment> JudgeAsync(RunJudgeContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            return new ValueTask<RunJudgment>(JudgeVerdict.Headline(name, score));
        }
    }

    /// <summary>A judge that throws on its first N calls, then succeeds every time after.</summary>
    private sealed class FlakyRunJudge(string name, int failuresBeforeSuccess, int score) : IRunJudge
    {
        private int _callCount;

        public string Name => name;

        public int CallCount => _callCount;

        public ValueTask<RunJudgment> JudgeAsync(RunJudgeContext context, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _callCount);

            return call <= failuresBeforeSuccess
                ? throw new InvalidOperationException("simulated transient failure")
                : new ValueTask<RunJudgment>(JudgeVerdict.Headline(name, score));
        }
    }
}
