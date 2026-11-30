using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// What a failed run says about a model provider's rejection: the sentence Tracon chose with the status, and only when the host
/// turned <c>RecordProviderErrorText</c> on, the provider's own words after it, bounded and with the key replaced.
/// </summary>
/// <remarks>
/// <para>
/// A real client is driven against a local server that answers <c>400</c> with the words a rejected setting gets, so the
/// message each SDK writes is what is read and cut. Each case runs the same failure with the setting off and on and compares:
/// what is there, what is not, and that the error class and the fingerprint are the same.
/// </para>
/// <para>
/// The paths are the ones that build a run's error from the exception: the agent run (streamed, buffered and queued), a
/// workflow whose node is an agent, and a step of the host's own code. Anything that is not a run record is checked
/// too: the job's error message and the streamed error frame say what they said before.
/// </para>
/// </remarks>
public sealed class ProviderErrorTextTests
{
    internal const string Key = "sk-probe-0123456789abcdef";
    internal const string AgentName = "text-agent";
    internal const string Marker = " Provider said: \"";

    /// <summary>
    /// What the provider says: the reason first, then the call's key and a line break (the SDK's message carries both), then
    /// text past the limit.
    /// </summary>
    internal static readonly string Words =
        "thinking level minimal is not supported for this model.\r\nRejected for key " + Key + "\r\n" + new string('x', 400);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_rejected_call_says_why_in_the_run_only_when_asked(bool streamed)
    {
        var off = await FailedRunAsync(recordText: false, streamed);
        var on = await FailedRunAsync(recordText: true, streamed);

        AssertSentenceOnly(off.Error);
        AssertSentenceAndText(on.Error, off.Error);
        AssertSameCluster(off.Error, on.Error);
    }

    [Fact]
    public async Task A_queued_run_says_why_in_its_row_and_its_job_says_what_it_said_before()
    {
        await using var server = await RejectingServerAsync();
        await using var host = await StartAsync(server, recordText: true);

        var runId = await QueueAsync(host);
        var run = await host.WaitForTerminalRunAsync(runId);

        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull().Message.ShouldContain($"{Marker}thinking level minimal");

        // The job's own error message is not a run record: the queue's failure reads as it always did.
        var job = await WaitUntil.ValueAsync(
            async () => await host.Services.GetRequiredService<IJobStore>().GetAsync("default", runId, TestContext.Current.CancellationToken),
            static candidate => candidate is { Status: JobStatus.Failed or JobStatus.Completed },
            "the job to settle");

        var jobError = job.ShouldNotBeNull().ErrorMessage.ShouldNotBeNull();

        jobError.ShouldNotContain("Provider said");
        jobError.ShouldNotContain("thinking level");
    }

    [Fact]
    public async Task A_failure_that_got_no_answer_adds_no_text_and_names_no_address()
    {
        // The port is closed: what the HTTP client says about the refused connection names the address of the call, and none
        // of it is a sentence of the provider's.
        var server = await FakeOpenAiCompatibleServer.StartAsync();
        var address = server.BaseAddress;

        await server.DisposeAsync();
        await using var host = await StartAsync(address, recordText: true);

        var run = await RunOnceAsync(host, streamed: false);
        var message = run.Error.ShouldNotBeNull().Message;

        message.ShouldStartWith("The model provider request failed. Provider: 'openai'");
        message.ShouldNotContain("Provider said");
        message.ShouldNotContain("127.0.0.1");
        message.ShouldNotContain(address.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task A_gateways_answer_adds_no_text_and_names_no_internal_address(int status)
    {
        // A gateway or a proxy in front of the provider writes a 5xx, and its body names what it could not reach.
        await using var server = await RejectingServerAsync(
            status,
            "upstream connect error or disconnect/reset before headers. reset reason: connection failure, upstream 10.0.0.7:8080");
        await using var host = await StartAsync(server, recordText: true);

        var run = await RunOnceAsync(host, streamed: false);
        var message = run.Error.ShouldNotBeNull().Message;

        message.ShouldStartWith("The model provider request failed. Provider: 'openai'");
        message.ShouldContain($"(HTTP {status}).");
        message.ShouldNotContain("Provider said");
        message.ShouldNotContain("10.0.0.7");
        message.ShouldNotContain("upstream connect error");
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task A_refused_key_adds_no_text_even_when_the_provider_quotes_part_of_it(int status)
    {
        // The OpenAI service writes the first and the last characters of a refused key into its sentence; the replacement of the
        // key matches the whole value only, so what is left of it would reach the run record.
        await using var server = await RejectingServerAsync(
            status,
            "Incorrect API key provided: sk-probe-********cdef. You can find your API key at https://platform.example/keys.");
        await using var host = await StartAsync(server, recordText: true);

        var run = await RunOnceAsync(host, streamed: false);
        var message = run.Error.ShouldNotBeNull().Message;

        message.ShouldStartWith("The model provider request failed. Provider: 'openai'");
        message.ShouldContain($"(HTTP {status}).");
        message.ShouldNotContain("Provider said");
        message.ShouldNotContain("Incorrect API key");
        message.ShouldNotContain("cdef");
    }

    [Fact]
    public async Task The_error_frame_a_caller_reads_over_the_wire_is_not_changed_by_the_setting()
    {
        await using var server = await RejectingServerAsync();
        await using var host = await StartAsync(server, recordText: true);

        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative),
            new AgentRunRequest { Message = "hello" },
            TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.ShouldNotContain("thinking level");
        body.ShouldNotContain(Key);
    }

    [Fact]
    public async Task A_gemini_rejection_says_why_in_the_run_only_when_asked()
    {
        await using var server = await FakeGeminiServer.StartAsync();
        server.Status = StatusCodes.Status400BadRequest;
        server.ErrorName = "INVALID_ARGUMENT";
        server.ErrorMessage = "Thinking level minimal is not supported by this model.\n\nSee the documentation for the levels.";

        var off = await GeminiRunAsync(server, recordText: false);
        var on = await GeminiRunAsync(server, recordText: true);

        AssertSentenceOnly(off.Error, "google");

        on.Error.ShouldNotBeNull().Message.ShouldStartWith(off.Error!.Message);
        on.Error.Message.ShouldEndWith($"{Marker}Thinking level minimal is not supported by this model. See the documentation for the levels.\"");
        AssertSameCluster(off.Error, on.Error);
    }

    [Fact]
    public async Task An_anthropic_rejection_says_why_without_the_sdks_status_header()
    {
        // The shipped SDK, against a local server that answers as the service does when it rejects a request.
        await using var server = await FakeAnthropicServer.StartAsync();
        server.MessagesOverride = static async (context, _) =>
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                """{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens: 99999999 > 64000, which is the maximum allowed."}}""");

            return true;
        };

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .UseAnthropic("test-anthropic-key", options =>
                {
                    options.Endpoint = server.BaseAddress;
                    options.MaxRetries = 0;
                })
                .AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Answer briefly.",
                    Model = new ModelBinding { Provider = AnthropicProviderNames.Anthropic, Model = "claude-test" },
                    Origin = AgentDefinitionOrigin.Code,
                }),
            configureServices: static services => services.Configure<TraconOptions>(static options => options.Observability.RecordProviderErrorText = true));

        var run = await RunOnceAsync(host, streamed: false);
        var message = run.Error.ShouldNotBeNull().Message;

        TestContext.Current.SendDiagnosticMessage("anthropic run error: " + message);

        message.ShouldContain("(HTTP 400)");
        var text = message[(message.IndexOf(Marker, StringComparison.Ordinal) + Marker.Length)..];

        text.ShouldNotStartWith("Status Code", Case.Insensitive, "the SDK's status line says what the status already says");
        text.ShouldContain("max_tokens: 99999999 > 64000", Case.Sensitive);
    }

    [Fact]
    public async Task A_workflow_whose_node_is_an_agent_says_why_in_the_workflows_row_and_in_the_nodes()
    {
        await using var server = await RejectingServerAsync();
        await using var host = await AgentStepHost.StartAsync(
            new FakeModelProvider("unused"),
            agent: new AgentDefinition
            {
                Name = AgentStepHost.Agent,
                Instructions = "Write.",
                Model = new ModelBinding { Provider = OpenAIProviderNames.ChatCompletions, Model = "fake-local-model" },
                Origin = AgentDefinitionOrigin.Code,
            },
            configure: builder => builder.UseOpenAI(Key, options =>
            {
                options.Endpoint = server.BaseAddress;
                options.MaxRetries = 0;
            }),
            configureServices: static services => services.Configure<TraconOptions>(static options => options.Observability.RecordProviderErrorText = true));

        var workflowRun = await AgentStepHost.RunAsync(host, AgentStepHost.Stored);

        workflowRun.Status.ShouldBe(RunStatus.Failed);
        workflowRun.Error.ShouldNotBeNull().Message.ShouldContain($"{Marker}thinking level minimal");
        workflowRun.Error.Message.ShouldNotContain(Key);

        var step = (await AgentStepHost.StepRowsAsync(host, workflowRun.Id)).ShouldHaveSingleItem();

        step.Error.ShouldNotBeNull().Message.ShouldContain($"{Marker}thinking level minimal");
        step.Error.Fingerprint.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_step_of_the_hosts_own_code_that_a_rejected_call_ends_says_why_when_asked()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services => services.Configure<TraconOptions>(static options => options.Observability.RecordProviderErrorText = true));
        var steps = host.Services.GetRequiredService<ITraconStepRunner>();
        var rejected = ProviderInvocationException.UpstreamFailure(
            new InvalidOperationException("HTTP 400 (invalid_request_error: unsupported_value)\n\n" + Words),
            "openai",
            ProviderSecretMask.ForValue(Key),
            recordText: true);
        var runId = Guid.NewGuid();

        await Should.ThrowAsync<ProviderInvocationException>(async () => await steps.RunAsync(
            new TraconStepOptions { Name = "rejected-step", RunId = runId },
            _ => throw rejected,
            TestContext.Current.CancellationToken));

        var run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId, cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();

        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull().Message.ShouldContain($"{Marker}thinking level minimal");
        run.Error.Message.ShouldNotContain(Key);
        run.Error.Fingerprint.ShouldBe(RunErrorFingerprint.Compute(rejected.Message));
    }

    private static void AssertSentenceOnly(RunError? error, string provider = "openai")
    {
        var message = error.ShouldNotBeNull().Message;

        message.ShouldStartWith($"The model provider request failed. Provider: '{provider}'");
        message.ShouldEndWith("(HTTP 400).");
        message.ShouldNotContain("Provider said");
        message.ShouldNotContain("thinking level");
    }

    private static void AssertSentenceAndText(RunError? error, RunError? sentenceOnly)
    {
        var message = error.ShouldNotBeNull().Message;

        message.ShouldStartWith(sentenceOnly.ShouldNotBeNull().Message);

        var text = message[(sentenceOnly.Message.Length + Marker.Length)..];

        message[sentenceOnly.Message.Length..].ShouldStartWith(Marker);
        text.ShouldEndWith("\"");

        var provided = text[..^1];

        provided.ShouldStartWith("thinking level minimal is not supported for this model. Rejected for key [redacted] ");
        provided.Length.ShouldBeLessThanOrEqualTo(200);
        provided.Length.ShouldBeGreaterThan(150, "the text was cut at the limit, not before it");
        provided.ShouldNotContain(Key);
        message.ShouldNotContain(Key);
        message.ShouldAllBe(static character => !char.IsControl(character));
    }

    private static void AssertSameCluster(RunError? off, RunError? on)
    {
        on.ShouldNotBeNull().Class.ShouldBe(off.ShouldNotBeNull().Class);
        on.Fingerprint.ShouldNotBeNullOrWhiteSpace();
        on.Fingerprint.ShouldBe(off.Fingerprint, "the provider's words are not part of the fingerprint");
    }

    private static async Task<RunRecord> FailedRunAsync(bool recordText, bool streamed)
    {
        await using var server = await RejectingServerAsync();
        await using var host = await StartAsync(server, recordText);

        return await RunOnceAsync(host, streamed);
    }

    internal static async Task<RunRecord> RunOnceAsync(TraconTestHost host, bool streamed)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "hello", SessionId = Guid.NewGuid().ToString("N") }),
        };

        // Without an idempotency key the run streams; with one it answers in a single response.
        if (!streamed)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        }

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var store = host.Services.GetRequiredService<IRunStore>();
        var runs = await store.QueryRunsAsync(new RunQuery { Take = 10 }, TestContext.Current.CancellationToken);
        var run = runs.OrderByDescending(static candidate => candidate.StartedAt).First();

        run.Status.ShouldBe(RunStatus.Failed);

        return run;
    }

    private static async Task<RunRecord> GeminiRunAsync(FakeGeminiServer server, bool recordText)
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .UseGoogle("test-gemini-key", options => options.Endpoint = server.BaseAddress)
                .AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Answer briefly.",
                    Model = new ModelBinding { Provider = GoogleProviderNames.Google, Model = "gemini-test" },
                    Origin = AgentDefinitionOrigin.Code,
                }),
            configureServices: services => services.Configure<TraconOptions>(options => options.Observability.RecordProviderErrorText = recordText));

        return await RunOnceAsync(host, streamed: false);
    }

    internal static Task<TraconTestHost> StartAsync(FakeOpenAiCompatibleServer server, bool recordText)
        => StartAsync(server.BaseAddress, recordText);

    private static Task<TraconTestHost> StartAsync(Uri endpoint, bool recordText)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseOpenAI(Key, options =>
                {
                    options.Endpoint = endpoint;
                    options.MaxRetries = 0;
                });
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Reply briefly.",
                    Model = new ModelBinding { Provider = OpenAIProviderNames.ChatCompletions, Model = "fake-local-model" },
                    Origin = AgentDefinitionOrigin.Code,
                });
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: services => services.Configure<TraconOptions>(options => options.Observability.RecordProviderErrorText = recordText));

    /// <summary>A server that answers every call with the <c>400</c> an OpenAI-shaped service gives a setting it rejects.</summary>
    internal static async Task<FakeOpenAiCompatibleServer> RejectingServerAsync(int status = StatusCodes.Status400BadRequest, string? message = null)
    {
        var server = await FakeOpenAiCompatibleServer.StartAsync();

        server.ChatCompletionOverride = async (context, _) =>
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";

            await context.Response.WriteAsync(
                JsonSerializer.Serialize(new { error = new { message = message ?? Words, type = "invalid_request_error", param = (string?)null, code = "unsupported_value" } }),
                context.RequestAborted);
        };

        return server;
    }

    private static async Task<Guid> QueueAsync(TraconTestHost host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "start" }),
        };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        accepted.StatusCode.ShouldBe(System.Net.HttpStatusCode.Accepted);

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }
}
