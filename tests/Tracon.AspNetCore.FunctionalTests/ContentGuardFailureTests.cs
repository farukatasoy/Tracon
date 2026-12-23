using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A content guard that cannot inspect content fails the run as a guard failure: never as a model provider
/// failure, never as a block, and never by moving to a fallback link that asks the same guard again.
/// </summary>
public sealed class ContentGuardFailureTests
{
    private const string AgentName = "guarded-agent";
    private const string ProviderName = "guarded-model";
    private const string ModelName = "guarded-1";
    private const string FallbackProviderName = "second-model";
    private const string FallbackModelName = "second-1";
    private const string Answer = "PRIMARY-ANSWER";

    private static readonly Uri Run = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);

    [Theory]
    [InlineData(503, null)]
    [InlineData(429, null)]
    [InlineData(200, "{ not the documented JSON")]
    public async Task A_service_that_cannot_answer_fails_the_run_as_a_guard_failure(int status, string? rawAnswer)
    {
        await using var safety = await FakeContentSafetyServer.StartAsync();
        safety.StatusCode = status;
        safety.RawAnswer = rawAnswer;
        var models = new Models();
        await using var host = await StartAsync(safety, models);

        using var response = await PostBufferedAsync(host, "hello");

        await AssertGuardFailureAsync(host, response);
        models.Primary.Requests.ShouldBeEmpty();
        models.Fallback.Requests.ShouldBeEmpty();

        // One inspection: each operation of the text guard once, not once more for a fallback link.
        safety.Requests.GroupBy(static request => request.Operation, StringComparer.Ordinal)
            .ShouldAllBe(static operation => operation.Count() == 1);
    }

    [Fact]
    public async Task A_failure_inside_the_model_pipeline_does_not_move_to_the_fallback_link()
    {
        // The read before the run record passes: the two operations of that inspection get a verdict. The service
        // fails from the inspection in front of the model on, which is where the fallback chain could take over.
        await using var safety = await FakeContentSafetyServer.StartAsync();
        safety.StatusCode = 503;
        safety.FailFromRequest = 3;
        var models = new Models();
        await using var host = await StartAsync(safety, models, configure: static options => options.VerdictCacheSize = 0);

        using var response = await PostBufferedAsync(host, "hello");

        await AssertGuardFailureAsync(host, response);
        models.Primary.Requests.ShouldBeEmpty();
        models.Fallback.Requests.ShouldBeEmpty();

        // The read before the record and the primary link's inspection, two operations each, and no third inspection.
        safety.Requests.Count.ShouldBe(4);
    }

    [Fact]
    public async Task A_service_that_does_not_answer_fails_the_run_as_a_guard_failure()
    {
        var clock = new ManualClock();
        await using var safety = await FakeContentSafetyServer.StartAsync();
        safety.Hang = true;
        var models = new Models();
        await using var host = await StartAsync(
            safety,
            models,
            configure: static options => options.RequestTimeout = TimeSpan.FromMinutes(10),
            services: services => services.AddSingleton<TimeProvider>(clock));

        var posted = PostBufferedAsync(host, "hello");
        await WaitUntil.TrueAsync(() => safety.Requests.Count > 0, "the guard to send its request");
        await clock.AdvanceUntilAsync(posted, within: TimeSpan.FromMinutes(10));
        using var response = await posted;

        await AssertGuardFailureAsync(host, response);
        models.Primary.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_output_inspection_does_not_move_to_the_fallback_link(bool streaming)
    {
        await using var safety = await FailingOnAsync(Answer);
        var models = new Models();
        await using var host = await StartAsync(safety, models);

        if (streaming)
        {
            var body = await ReadStreamAsync(host, "hello");
            body.ShouldContain(TraconErrorTypes.ContentGuardFailed, Case.Sensitive);
            body.ShouldNotContain(Answer, Case.Sensitive);
        }
        else
        {
            using var response = await PostBufferedAsync(host, "hello");
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        }

        models.Primary.Requests.ShouldHaveSingleItem();
        models.Fallback.Requests.ShouldBeEmpty();
        await AssertGuardFailedRunAsync(host);
    }

    [Fact]
    public async Task A_failed_tool_result_inspection_does_not_move_to_the_fallback_link()
    {
        const string marker = "TOOL-OUTPUT-MARKER";
        await using var safety = await FailingOnAsync(marker);
        var models = new Models(static primary => primary.CallsTool("read_mail").EchoesLastToolResult());
        await using var host = await StartAsync(safety, models, toolResult: $"mail body {marker}");

        using var response = await PostBufferedAsync(host, "read my mail");

        await AssertGuardFailureAsync(host, response);
        models.Primary.Requests.ShouldHaveSingleItem();
        models.Fallback.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_image_inspection_is_a_guard_failure()
    {
        await using var safety = await FailingOnAsync("image:analyze");
        var models = new Models();
        await using var host = await StartAsync(safety, models);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        using var upload = new MultipartFormDataContent { { new ByteArrayContent(png), "file", "cat.png" } };
        using var uploaded = await host.Client.PostAsync(
            new Uri("/tracon/api/attachments", UriKind.Relative), upload, TestContext.Current.CancellationToken);
        var attachmentId = (await TraconTestHost.ReadJsonAsync(uploaded)).GetProperty("id").GetGuid();

        using var response = await PostBufferedAsync(host, new AgentRunRequest { Message = "look", AttachmentIds = [attachmentId] });

        await AssertGuardFailureAsync(host, response);
        models.Primary.Requests.ShouldBeEmpty();
        models.Fallback.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ContentGuardDirection.Input)]
    [InlineData(ContentGuardDirection.Output)]
    public async Task A_third_party_guards_own_words_stay_out_of_every_record(ContentGuardDirection failing)
    {
        const string canary = "CANARY-9f3b-private-words";
        var spans = new ConcurrentQueue<string>();

        using var listener = new ActivityListener
        {
            ShouldListenTo = static _ => true,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => spans.Enqueue(string.Join(
                ' ',
                new[] { activity.DisplayName, activity.StatusDescription }
                    .Concat(activity.TagObjects.Select(static tag => $"{tag.Key}={tag.Value}"))
                    .Concat(activity.Events.SelectMany(static e => e.Tags.Select(static tag => $"{tag.Key}={tag.Value}"))))),
        };
        ActivitySource.AddActivityListener(listener);

        var guard = new QuotingGuard(failing);
        var models = new Models();
        using var structured = new StructuredLogProbe();
        await using var host = await StartAsync(
            models, guard, services => services.AddSingleton<ILoggerProvider>(structured));

        // The input side reads the caller's text; the output side reads the answer, which the canary is put into.
        using var response = await PostBufferedAsync(host, failing == ContentGuardDirection.Input ? canary : "hello");

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.ShouldContain("quoting", Case.Sensitive);
        body.ShouldNotContain(QuotingGuard.Quote, Case.Sensitive);

        var run = await AssertGuardFailedRunAsync(host);
        run.Error!.Message.ShouldContain("'quoting'", Case.Sensitive);
        run.Error.Message.ShouldNotContain(QuotingGuard.Quote, Case.Sensitive);
        (await EventsAsync(host, run.Id)).ShouldAllBe(static entry =>
            !(entry.Text ?? string.Empty).Contains(QuotingGuard.Quote, StringComparison.Ordinal) &&
            !(entry.Payload ?? string.Empty).Contains(QuotingGuard.Quote, StringComparison.Ordinal));
        host.Logs.AllText.ShouldNotContain(QuotingGuard.Quote, Case.Sensitive);

        // An error tracker or a structured exception formatter sends the message of every exception in the chain.
        structured.Text.ShouldContain("frame.type=Tracon.TraconContentGuardException", Case.Sensitive);
        structured.Text.ShouldNotContain(QuotingGuard.Quote, Case.Sensitive);
        spans.ShouldContain(static span => span.Contains(AgentName, StringComparison.Ordinal), "the run's span was not captured");
        spans.ShouldNotContain(static span => span.Contains(QuotingGuard.Quote, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_guards_own_timeout_is_a_guard_failure_and_not_a_cancellation()
    {
        var models = new Models();
        await using var host = await StartAsync(models, new TimingOutGuard());

        using var response = await PostBufferedAsync(host, "hello");

        await AssertGuardFailureAsync(host, response);
        models.Primary.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_caller_who_cancels_during_an_inspection_ends_the_run_as_canceled()
    {
        var guard = new WaitingGuard();
        var models = new Models();
        await using var host = await StartAsync(models, guard);

        var streamed = ReadStreamAsync(host, "hello");
        await guard.Entered.WaitAsync(TestContext.Current.CancellationToken);
        var running = (await RunsAsync(host)).ShouldHaveSingleItem();
        using var cancel = await host.Client.PostAsync(
            new Uri($"/tracon/api/runs/{running.Id}/cancel", UriKind.Relative), content: null, TestContext.Current.CancellationToken);
        cancel.IsSuccessStatusCode.ShouldBeTrue();
        await streamed;

        var run = (await RunsAsync(host)).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Canceled);
        run.Error.ShouldBeNull();
    }

    [Theory]
    [InlineData("/tracon/v1/chat/completions")]
    [InlineData("/tracon/v1/responses")]
    public async Task The_OpenAI_endpoints_answer_503_content_guard_failed(string path)
    {
        var models = new Models();
        await using var host = await StartAsync(models, new TimingOutGuard());

        using var response = await host.Client.PostAsJsonAsync(
            new Uri(path, UriKind.Relative), Body(path, stream: false), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        var error = (await TraconTestHost.ReadJsonAsync(response)).GetProperty("error");
        error.GetProperty("type").GetString().ShouldBe(TraconErrorTypes.ContentGuardFailed);

        using var stream = await host.Client.PostAsJsonAsync(
            new Uri(path, UriKind.Relative), Body(path, stream: true), TestContext.Current.CancellationToken);
        var body = await stream.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.ShouldContain(TraconErrorTypes.ContentGuardFailed, Case.Sensitive);
        body.ShouldNotContain(TraconErrorTypes.UpstreamError, Case.Sensitive);
    }

    [Fact]
    public async Task A_replay_the_guard_cannot_inspect_answers_503_content_guard_failed()
    {
        var guard = new SwitchableTimingOutGuard();
        var models = new Models();
        await using var host = await StartAsync(models, guard);
        using var run = await PostBufferedAsync(host, "hello");
        var runId = (await TraconTestHost.ReadJsonAsync(run)).GetProperty("runId").GetGuid();

        guard.Failing = true;
        using var replay = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/runs/{runId}/replay", UriKind.Relative),
            // A code-defined agent replays only with its live tools; this one has none.
            new { toolMode = "LiveTools" },
            TestContext.Current.CancellationToken);

        replay.StatusCode.ShouldBe(
            HttpStatusCode.ServiceUnavailable, await replay.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var problem = await TraconTestHost.ReadJsonAsync(replay);
        problem.GetProperty("errorType").GetString().ShouldBe(TraconErrorTypes.ContentGuardFailed);
    }

    private static async Task AssertGuardFailureAsync(TraconTestHost host, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, body);
        var problem = JsonSerializer.Deserialize<JsonElement>(body);
        problem.GetProperty("errorType").GetString().ShouldBe(TraconErrorTypes.ContentGuardFailed);

        var run = await AssertGuardFailedRunAsync(host);
        problem.GetProperty("runId").GetGuid().ShouldBe(run.Id);
    }

    private static async Task<RunRecord> AssertGuardFailedRunAsync(TraconTestHost host)
    {
        var run = (await RunsAsync(host)).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull().Type.ShouldBe(TraconErrorTypes.ContentGuardFailed);
        run.Error.Class.ShouldBe(RunErrorClass.ContentGuardFailed, run.Error.Message);

        return run;
    }

    private static async Task<IReadOnlyList<RunRecord>> RunsAsync(TraconTestHost host)
        => (await host.Client.GetFromJsonAsync<List<RunRecord>>(
            new Uri("/tracon/api/runs", UriKind.Relative), TestContext.Current.CancellationToken))!;

    private static async Task<List<RunEvent>> EventsAsync(TraconTestHost host, Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var entry in host.Services.GetRequiredService<IRunStore>()
            .ReadEventsAsync(runId, cancellationToken: TestContext.Current.CancellationToken))
        {
            events.Add(entry);
        }

        return events;
    }

    private static async Task<FakeContentSafetyServer> FailingOnAsync(string marker)
    {
        var safety = await FakeContentSafetyServer.StartAsync();
        safety.StatusCode = 503;
        safety.FailWhen = marker;

        return safety;
    }

    private static object Body(string path, bool stream)
        => path.EndsWith("responses", StringComparison.Ordinal)
            ? new { model = AgentName, input = "hello", stream }
            : new { model = AgentName, messages = new[] { new { role = "user", content = "hello" } }, stream };

    private static Task<HttpResponseMessage> PostBufferedAsync(TraconTestHost host, string message)
        => PostBufferedAsync(host, new AgentRunRequest { Message = message });

    private static async Task<HttpResponseMessage> PostBufferedAsync(TraconTestHost host, AgentRunRequest body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Run) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<string> ReadStreamAsync(TraconTestHost host, string message)
    {
        using var response = await host.Client.PostAsJsonAsync(
            Run, new AgentRunRequest { Message = message }, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static Task<TraconTestHost> StartAsync(
        FakeContentSafetyServer safety,
        Models models,
        Action<AzureContentSafetyOptions>? configure = null,
        string? toolResult = null,
        Action<IServiceCollection>? services = null)
        => StartCoreAsync(
            models,
            builder => builder.AddAzureContentSafetyGuard(options =>
            {
                options.Endpoint = safety.Endpoint;
                options.ApiKey = "test-key";
                options.MaxRetries = 0;
                configure?.Invoke(options);
            }),
            toolResult,
            services);

    private static Task<TraconTestHost> StartAsync(
        Models models,
        IContentGuard guard,
        Action<IServiceCollection>? services = null)
        => StartCoreAsync(models, builder => builder.AddContentGuard(guard), toolResult: null, services);

    private static Task<TraconTestHost> StartCoreAsync(
        Models models,
        Action<ITraconBuilder> addGuard,
        string? toolResult,
        Action<IServiceCollection>? services)
        => TraconTestHost.StartAsync(
            configureServices: services,
            configureTracon: builder =>
            {
                builder.AddModelProvider(models.Primary)
                    .AddModelProvider(models.Fallback)
                    .AddTool((Func<string>)(() => toolResult ?? "nothing"), name: "read_mail", description: "Reads the newest mail.")
                    .AddAgent(new AgentDefinition
                    {
                        Name = AgentName,
                        Instructions = "Help.",
                        Model = new ModelBinding
                        {
                            Provider = ProviderName,
                            Model = ModelName,
                            Fallbacks = [new ModelFallback { Provider = FallbackProviderName, Model = FallbackModelName }],
                        },
                        ToolNames = toolResult is null ? [] : ["read_mail"],
                        Origin = AgentDefinitionOrigin.Code,
                    });
                addGuard(builder);
            });

    /// <summary>The primary model and the fallback link's model, each counting what reached it.</summary>
    private sealed class Models(Action<FakeModelProvider>? primary = null)
    {
        public FakeModelProvider Primary { get; } = new FakeModelProvider(ProviderName).ForModel(
            ModelName, primary ?? (static script => script.RespondsWith(Answer)));

        public FakeModelProvider Fallback { get; } = new FakeModelProvider(FallbackProviderName).ForModel(
            FallbackModelName, static script => script.RespondsWith("second answer"));
    }

    /// <summary>A third-party guard that fails on one direction and writes what it was reading into its exception.</summary>
    private sealed class QuotingGuard(ContentGuardDirection failing) : IContentGuard
    {
        public const string Quote = "could not parse the moderation answer for";

        public string Name => "quoting";

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
            => context.Direction == failing
                ? throw new InvalidOperationException($"{Quote}: {context.Text}")
                : ValueTask.FromResult(ContentGuardResult.Allow);
    }

    /// <summary>A guard whose own client ran out of time: a cancellation nobody asked for.</summary>
    private sealed class TimingOutGuard : IContentGuard
    {
        public string Name => "timing-out";

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
            => throw new TaskCanceledException("The request timed out.", new TimeoutException());
    }

    private sealed class SwitchableTimingOutGuard : IContentGuard
    {
        public bool Failing { get; set; }

        public string Name => "switchable";

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
            => Failing
                ? throw new TaskCanceledException("The request timed out.", new TimeoutException())
                : ValueTask.FromResult(ContentGuardResult.Allow);
    }

    /// <summary>A guard that waits on the answer's inspection until its caller gives up.</summary>
    private sealed class WaitingGuard : IContentGuard
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public string Name => "waiting";

        public async ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
        {
            if (context.Direction == ContentGuardDirection.Output)
            {
                _entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken); // delay: simulated
            }

            return ContentGuardResult.Allow;
        }
    }
}
