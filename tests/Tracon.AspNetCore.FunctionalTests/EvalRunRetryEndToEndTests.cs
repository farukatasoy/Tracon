using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An eval run whose attempt is retried reads <c>Running</c> over HTTP until an attempt or the worker closes it.
/// </summary>
/// <remarks>
/// <para>
/// A client polls <c>GET /api/evals/runs/{id}</c> until the run ends. An attempt that will be retried writes nothing, so the
/// run stays <c>Running</c> while the next attempt goes on; the last attempt closes it, and a job the worker ends without
/// that close (a cancel) is closed by the worker. These read the whole chain: the HTTP endpoint, the real worker, and the
/// judge called through Tracon's own model pipeline.
/// </para>
/// </remarks>
public sealed class EvalRunRetryEndToEndTests
{
    private const string AgentName = "retried-agent";
    private const string SuiteName = "retried-suite";

    [Fact]
    public async Task A_retried_attempt_reads_running_over_http_and_the_retry_completes_the_run()
    {
        var judge = new GatedJudgeModelProvider(failingCalls: 1);

        await using var host = await StartAsync(judge);
        var (evalRunId, jobId) = await TriggerAsync(host);

        await judge.HeldCallStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        var job = await ReadJobAsync(host, jobId);

        job.Attempt.ShouldBe(2, "the judge's 429 is transient, so the worker runs the job again");
        (await ReadRunAsync(host, evalRunId)).GetProperty("status").GetString().ShouldBe("Running", "an attempt that is retried does not close the run");

        judge.Release();

        var run = await WaitForStatusAsync(host, evalRunId, "Completed");

        run.GetProperty("passed").GetInt32().ShouldBe(run.GetProperty("total").GetInt32());
        run.GetProperty("total").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task A_retried_attempt_runs_the_same_modelId()
    {
        var judge = new GatedJudgeModelProvider(failingCalls: 1);
        var agents = new FakeModelProvider("retried-model").RespondsWith("an answer", "another answer");

        await using var host = await StartAsync(judge, agents);
        var (evalRunId, jobId) = await TriggerAsync(host, new { modelId = "retried-2" });

        await judge.HeldCallStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        judge.Release();

        var run = await WaitForStatusAsync(host, evalRunId, "Completed");

        (await ReadJobAsync(host, jobId)).Attempt.ShouldBe(2, "the case ran again on the second attempt");
        run.GetProperty("modelId").GetString().ShouldBe("retried-2");
        agents.Requests.Select(static request => request.Options?.ModelId).ShouldBe(["retried-2", "retried-2"]);
    }

    [Fact]
    public async Task The_last_attempt_closes_the_run_failed()
    {
        var judge = new GatedJudgeModelProvider(failingCalls: int.MaxValue);

        await using var host = await StartAsync(judge);
        var (evalRunId, jobId) = await TriggerAsync(host);

        var run = await WaitForStatusAsync(host, evalRunId, "Failed");

        run.GetProperty("passed").GetInt32().ShouldBe(0);
        run.GetProperty("failed").GetInt32().ShouldBe(run.GetProperty("total").GetInt32());
        (await ReadJobAsync(host, jobId)).Attempt.ShouldBe(2);
        judge.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_cancelled_job_closes_its_run_cancelled()
    {
        var judge = new GatedJudgeModelProvider(failingCalls: 1);

        await using var host = await StartAsync(judge);
        var (evalRunId, jobId) = await TriggerAsync(host);

        await judge.HeldCallStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        using (var cancelled = await host.Client.PostAsync(
                   new Uri($"/tracon/api/jobs/{jobId}/cancel", UriKind.Relative),
                   content: null,
                   TestContext.Current.CancellationToken))
        {
            cancelled.IsSuccessStatusCode.ShouldBeTrue(await cancelled.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var run = await WaitForStatusAsync(host, evalRunId, "Cancelled");

        run.GetProperty("passed").GetInt32().ShouldBe(0);
    }

    private static Task<TraconTestHost> StartAsync(GatedJudgeModelProvider judge, FakeModelProvider? agents = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                    .AddModelProvider(agents ?? new FakeModelProvider("retried-model").RespondsWith("an answer"))
                    .AddModelProvider(judge)
                    .AddAgent(TestData.Definition(AgentName) with { Model = new ModelBinding { Provider = "retried-model", Model = "retried-1" } })
                    .AddEvalEvaluatorFactory<JudgingEvaluatorFactory>();
                builder.UseScheduling(static options =>
                {
                    options.PollInterval = TimeSpan.FromMilliseconds(20);
                    options.MaxAttempts = 2;
                });
            });

    private static async Task<(Guid EvalRunId, Guid JobId)> TriggerAsync(TraconTestHost host, object? body = null)
    {
        using (var suite = await host.Client.PutAsJsonAsync(
                   new Uri($"/tracon/api/evals/{SuiteName}", UriKind.Relative),
                   new EvalSuiteSaveRequest
                   {
                       AgentName = AgentName,
                       Checks = JsonDocument.Parse("""[{"kind":"nonEmpty","minLength":1}]""").RootElement,
                   },
                   TestContext.Current.CancellationToken))
        {
            suite.EnsureSuccessStatusCode();
        }

        using (var cases = await host.Client.PutAsJsonAsync(
                   new Uri($"/tracon/api/evals/{SuiteName}/cases", UriKind.Relative),
                   new object[] { new { query = "question" } },
                   TestContext.Current.CancellationToken))
        {
            cases.EnsureSuccessStatusCode();
        }

        using var triggered = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/evals/{SuiteName}/run", UriKind.Relative),
            body ?? new { },
            TestContext.Current.CancellationToken);
        triggered.EnsureSuccessStatusCode();

        var run = await TraconTestHost.ReadJsonAsync(triggered);

        return (run.GetProperty("id").GetGuid(), run.GetProperty("jobId").GetGuid());
    }

    private static async Task<JsonElement> ReadRunAsync(TraconTestHost host, Guid evalRunId)
    {
        using var response = await host.Client.GetAsync(
            new Uri($"/tracon/api/evals/runs/{evalRunId}", UriKind.Relative),
            TestContext.Current.CancellationToken);

        return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("run");
    }

    private static Task<JsonElement> WaitForStatusAsync(TraconTestHost host, Guid evalRunId, string status)
        => WaitUntil.ValueAsync(
            () => ReadRunAsync(host, evalRunId),
            run => string.Equals(run.GetProperty("status").GetString(), status, StringComparison.Ordinal),
            $"the eval run to read {status}");

    private static async Task<JobRecord> ReadJobAsync(TraconTestHost host, Guid jobId)
        => (await host.Services.GetRequiredService<IJobStore>().GetAsync(
                host.Services.GetRequiredService<ITenantContext>().TenantId,
                jobId,
                TestContext.Current.CancellationToken))
            .ShouldNotBeNull();

    /// <summary>Asks the judge model about every item, then grades the items with the suite's own checks.</summary>
    private sealed class JudgingEvaluatorFactory(IModelProviderRegistry models) : IEvalEvaluatorFactory
    {
        public IAgentEvaluator Create(IReadOnlyList<EvalCheck> checks) => new JudgingEvaluator(models, new LocalEvalEvaluatorFactory().Create(checks));
    }

    private sealed class JudgingEvaluator(IModelProviderRegistry models, IAgentEvaluator grader) : IAgentEvaluator
    {
        public string Name => "judging";

        public async Task<AgentEvaluationResults> EvaluateAsync(
            IReadOnlyList<EvalItem> items,
            string evalName = "Agent Framework Eval",
            CancellationToken cancellationToken = default)
        {
            var judge = models.CreateChatClient(new ModelBinding { Provider = GatedJudgeModelProvider.ProviderName, Model = "judge-1" });

            foreach (var item in items)
            {
                _ = await judge.GetResponseAsync([new ChatMessage(ChatRole.User, $"Grade: {item.Response}")], cancellationToken: cancellationToken);
            }

            return await grader.EvaluateAsync(items, evalName, cancellationToken);
        }
    }

    /// <summary>
    /// A judge model that fails its first calls the way an SDK reports a rate limit, and holds the next call until the
    /// test releases it.
    /// </summary>
    private sealed class GatedJudgeModelProvider(int failingCalls) : IModelProvider
    {
        public const string ProviderName = "judge-model";

        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public string Name => ProviderName;

        public int Calls => Volatile.Read(ref _calls);

        private int CountCall() => Interlocked.Increment(ref _calls);

        private int FailingCalls { get; } = failingCalls;

        public TaskCompletionSource HeldCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = "judge-1" }];

        public void Release() => _release.TrySetResult();

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(this);

        private sealed class Client(GatedJudgeModelProvider owner) : IChatClient
        {
            public async Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                if (owner.CountCall() <= owner.FailingCalls)
                {
                    throw new HttpRequestException(
                        "Response status code does not indicate success: 429 (Too Many Requests).",
                        inner: null,
                        HttpStatusCode.TooManyRequests);
                }

                owner.HeldCallStarted.TrySetResult();
                await owner._release.Task.WaitAsync(cancellationToken);

                return new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"score":1}"""));
            }

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
                // Nothing to release.
            }
        }
    }
}
