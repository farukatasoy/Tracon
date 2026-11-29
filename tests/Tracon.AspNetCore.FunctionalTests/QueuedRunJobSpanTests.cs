using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The span of a job attempt, seen through the real host and by a listener on every source, as an exporter that adds
/// <c>AddSource("*")</c> sees it: a queued agent run starts under it, the run trace the recorder stores is unchanged, and
/// a job that runs no model is one span of its own.
/// </summary>
public sealed class QueuedRunJobSpanTests
{
    [Fact]
    public async Task A_queued_agent_run_starts_under_the_span_of_its_job_and_its_stored_trace_is_unchanged()
    {
        using var spans = new AllSources();
        await using var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(new FakeModelProvider("job-span").ForModel("job-span-model", static cfg => cfg.RespondsWith("queued answer")));
                builder.AddAgent(new AgentDefinition
                {
                    Name = "job-span-agent",
                    Instructions = "Reply briefly.",
                    Model = new ModelBinding { Provider = "job-span", Model = "job-span-model" },
                    Origin = AgentDefinitionOrigin.Code,
                });
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: static services => services.Configure<TraconOptions>(static options => options.Observability.SuccessSampleRatio = 1));

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/agents/job-span-agent/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "start" }),
        };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var runId = (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();

        (await host.WaitForTerminalRunAsync(runId)).Status.ShouldBe(RunStatus.Completed);

        // A queued run is its job: the job's id is the run's.
        var job = await spans.EndedAsync(TraconDiagnostics.JobActivityName, TraconDiagnostics.Tags.JobId, runId.ToString());
        var run = await spans.EndedAsync(TraconDiagnostics.RunActivityName, TraconDiagnostics.Tags.RunId, runId.ToString());

        job.GetTagItem(TraconDiagnostics.Tags.JobHandlerKey).ShouldBe(JobHandlerKeys.AgentRun);
        job.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("completed");
        job.Kind.ShouldBe(ActivityKind.Consumer);
        run.TraceId.ShouldBe(job.TraceId, "the run joins the trace of the attempt that runs it");
        run.ParentSpanId.ShouldBe(job.SpanId, "nothing sits between the job and the run");

        // The recorder still keeps the run's spans: the job span above the run is not a span of the run.
        var trace = await RunTraceReader.ReadAsync(host, runId);

        trace.Spans.ShouldContain(static span => string.Equals(span.Name, TraconDiagnostics.RunActivityName, StringComparison.Ordinal));
        RunTraceReader.Operations(trace, "invoke_agent").ShouldNotBeEmpty();
        RunTraceReader.Operations(trace, "chat").ShouldNotBeEmpty();
        trace.Spans.ShouldNotContain(static span => string.Equals(span.Name, TraconDiagnostics.JobActivityName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_job_that_runs_no_model_is_one_span_of_its_own()
    {
        using var spans = new AllSources();
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20)));

        var job = await host.Services.GetRequiredService<IJobDispatcher>().EnqueueAsync(
            new JobRequest { TenantId = "default", HandlerKey = JobHandlerKeys.Retention, TargetName = "run_events" },
            TestContext.Current.CancellationToken);

        var span = await spans.EndedAsync(TraconDiagnostics.JobActivityName, TraconDiagnostics.Tags.JobId, job.Id.ToString());

        span.GetTagItem(TraconDiagnostics.Tags.JobHandlerKey).ShouldBe(JobHandlerKeys.Retention);
        span.GetTagItem(TraconDiagnostics.Tags.JobAttempt).ShouldBe(1);
        span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("completed");
        span.ParentSpanId.ToString().ShouldBe(default(ActivitySpanId).ToString());
        spans.Ended.Count(ended => ended.TraceId == span.TraceId && string.Equals(ended.OperationName, TraconDiagnostics.JobActivityName, StringComparison.Ordinal))
            .ShouldBe(1, "one span for the attempt, however many store calls it made");
    }

    /// <summary>A listener on every source, the way an exporter that adds every source sees the process.</summary>
    private sealed class AllSources : IDisposable
    {
        private readonly ConcurrentQueue<Activity> _ended = new();
        private readonly ActivityListener _listener;

        public AllSources()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = static _ => true,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _ended.Enqueue,
            };

            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyCollection<Activity> Ended => _ended;

        public Task<Activity> EndedAsync(string name, string tag, string value)
            => WaitUntil.ValueAsync(
                () => Task.FromResult(_ended.FirstOrDefault(span =>
                    string.Equals(span.OperationName, name, StringComparison.Ordinal)
                    && string.Equals(Convert.ToString(span.GetTagItem(tag), System.Globalization.CultureInfo.InvariantCulture), value, StringComparison.Ordinal))),
                static span => span is not null,
                $"the span {name} with {tag} = {value} to end")!;

        public void Dispose() => _listener.Dispose();
    }
}
